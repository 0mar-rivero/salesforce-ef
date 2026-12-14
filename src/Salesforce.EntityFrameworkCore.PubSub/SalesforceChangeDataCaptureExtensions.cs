using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Salesforce.EntityFrameworkCore.Storage.Internal;
using Salesforce.PubSub;

namespace Salesforce.EntityFrameworkCore;

/// <summary>The kind of a record change.</summary>
public enum SalesforceChangeType
{
    Create,
    Update,
    Delete,
    Undelete,

    /// <summary>
    /// Salesforce couldn't send the change's details (a <c>GAP_</c> event, e.g. after a bulk change outside the
    /// application server): re-read the records.
    /// </summary>
    Gap
}

/// <summary>A change to records of an entity's object, from Change Data Capture.</summary>
/// <param name="ChangeType">What happened.</param>
/// <param name="RecordIds">The changed records (several when changes are made together).</param>
/// <param name="Entity">
/// The new values: for a create, every field set; for an update, the changed fields (others keep their defaults); for a
/// delete or a gap, only the Id. Not tracked.
/// </param>
/// <param name="ChangedProperties">The entity properties the change set (for a create, every non-null one).</param>
/// <param name="Event">The underlying event, with its replay id (store it to resume after this change).</param>
/// <param name="StaleProperties">
/// Properties that changed but whose new value the event doesn't carry (long text fields Salesforce sends as a diff):
/// not set on <paramref name="Entity"/>; re-read them.
/// </param>
public sealed record SalesforceEntityChange<TEntity>(
    SalesforceChangeType ChangeType,
    IReadOnlyList<string> RecordIds,
    TEntity Entity,
    IReadOnlyList<string> ChangedProperties,
    SalesforceEvent Event,
    IReadOnlyList<string> StaleProperties)
    where TEntity : class;

/// <summary>Change Data Capture for entities.</summary>
public static class SalesforceChangeDataCaptureExtensions
{
    /// <summary>
    /// Subscribes to the changes of the entity's object (its Change Data Capture topic, e.g.
    /// <c>/data/AccountChangeEvent</c>) and yields them as typed changes. Change Data Capture must be enabled for the
    /// object in Setup, and the application must register the Pub/Sub client
    /// (<c>services.AddSalesforce().AddPubSubClient()</c>).
    /// </summary>
    public static IAsyncEnumerable<SalesforceEntityChange<TEntity>> SubscribeChangesAsync<TEntity>(
        this DbSet<TEntity> set,
        SalesforceSubscribeOptions? options = null,
        CancellationToken cancellationToken = default)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(set);
        CheckConstructible(set.EntityType);
        var topic = ChangeTopic(set.EntityType);
        return SubscribeChanges(set, (pubSub, ct) => pubSub.SubscribeAsync(topic, options, ct), cancellationToken);
    }

    /// <summary>
    /// Subscribes to the entity's changes through a managed subscription (a <c>ManagedEventSubscription</c> on its change
    /// topic, by developer name or Id): Salesforce stores how far it got, so a restarted app resumes there. A change counts
    /// as processed once the next batch is asked for (at-least-once delivery).
    /// </summary>
    public static IAsyncEnumerable<SalesforceEntityChange<TEntity>> SubscribeManagedChangesAsync<TEntity>(
        this DbSet<TEntity> set,
        string managedSubscription,
        SalesforceManagedSubscribeOptions? options = null,
        CancellationToken cancellationToken = default)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(set);
        ArgumentException.ThrowIfNullOrWhiteSpace(managedSubscription);
        CheckConstructible(set.EntityType);
        var eventName = ChangeTopic(set.EntityType)["/data/".Length..];
        return SubscribeChanges(set, (pubSub, ct) => OfEvent(
            pubSub.SubscribeManagedAsync(managedSubscription, options, ct), managedSubscription, eventName, set.EntityType), cancellationToken);
    }

    /// <summary>
    /// A managed subscription's events, checked to be of the entity's event type: a subscription on another topic would
    /// otherwise map unrelated fields onto the entity.
    /// </summary>
    internal static async IAsyncEnumerable<SalesforceEvent> OfEvent(
        IAsyncEnumerable<SalesforceEvent> events, string subscription, string eventName, IEntityType entityType)
    {
        await foreach (var e in events.ConfigureAwait(false))
        {
            if (e.EventName != null && !string.Equals(e.EventName, eventName, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Managed subscription '{subscription}' delivers {e.EventName} events, not the {eventName} events of '{entityType.DisplayName()}': "
                    + "subscribe with the entity whose events it's on.");
            }

            yield return e;
        }
    }

    private static async IAsyncEnumerable<SalesforceEntityChange<TEntity>> SubscribeChanges<TEntity>(
        DbSet<TEntity> set,
        Func<ISalesforcePubSubClient, CancellationToken, IAsyncEnumerable<SalesforceEvent>> subscribe,
        [EnumeratorCancellation] CancellationToken cancellationToken)
        where TEntity : class
    {
        var entityType = set.EntityType;
        await using var scope = PubSubScope(set);
        var pubSub = PubSubClient(set, scope);
        await foreach (var e in subscribe(pubSub, cancellationToken).ConfigureAwait(false))
        {
            if (e.ChangeEventHeader is { } header)
            {
                yield return ToChange<TEntity>(entityType, e, header);
            }
        }
    }

    /// <summary>
    /// A scope of the application's services with the Pub/Sub client. Its own scope: a pooled context's application
    /// provider is the root one. The signed-in user still applies, since ISalesforceUserContext is a singleton.
    /// </summary>
    internal static AsyncServiceScope PubSubScope<TEntity>(DbSet<TEntity> set)
        where TEntity : class
    {
        var options = set.GetService<IDbContextOptions>();
        var applicationServices = options.FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider;
        var key = options.FindExtension<Salesforce.EntityFrameworkCore.Infrastructure.Internal.SalesforceOptionsExtension>()?.ConnectionKey;
        if (applicationServices?.GetService<IServiceScopeFactory>() is not { } scopes)
        {
            throw MissingClient(key);
        }

        var scope = scopes.CreateAsyncScope();
        if (PubSubClient(scope.ServiceProvider, key) == null)
        {
            scope.Dispose();
            throw MissingClient(key);
        }

        return scope;

        static InvalidOperationException MissingClient(object? key) => new(key != null
            ? $"The Pub/Sub API needs the connection's client: register it with services.AddKeyedSalesforce(\"{key}\", ...).AddPubSubClient(), and the context with AddDbContext."
            : "The Pub/Sub API needs its client: register it with services.AddSalesforce().AddPubSubClient(), and the context with AddDbContext.");
    }

    /// <summary>The Pub/Sub client of the context's connection (<c>UseConnection(key)</c>), or the default one.</summary>
    internal static ISalesforcePubSubClient? PubSubClient(IServiceProvider services, object? key)
        => key != null ? services.GetKeyedService<ISalesforcePubSubClient>(key) : services.GetService<ISalesforcePubSubClient>();

    /// <summary>The Pub/Sub client of the context's connection, from a scope of <see cref="PubSubScope{TEntity}"/>.</summary>
    internal static ISalesforcePubSubClient PubSubClient<TEntity>(DbSet<TEntity> set, AsyncServiceScope scope)
        where TEntity : class
        => PubSubClient(scope.ServiceProvider,
               set.GetService<IDbContextOptions>().FindExtension<Salesforce.EntityFrameworkCore.Infrastructure.Internal.SalesforceOptionsExtension>()?.ConnectionKey)!;

    /// <summary>
    /// A new entity with the given fields' values (by field name, as Pub/Sub delivers them: dates as days, date/times as
    /// milliseconds since 1970). Fields the entity doesn't map, and nulls, are skipped.
    /// </summary>
    internal static TEntity ReadEntity<TEntity>(IEntityType entityType, IReadOnlyDictionary<string, object?> fields)
        where TEntity : class
    {
        CheckConstructible(entityType);
        var entity = (TEntity)Activator.CreateInstance(entityType.ClrType, nonPublic: true)!;
        var values = Flatten(fields);
        foreach (var property in entityType.GetProperties())
        {
            var field = property.GetSalesforceFieldName();
            if (!property.IsShadowProperty() && !field.Contains('.') && values.TryGetValue(field, out var value) && value != null)
            {
                Set(property, entity, value);
            }
        }

        return entity;
    }

    /// <summary>The Change Data Capture topic of an entity's object: <c>/data/AccountChangeEvent</c>, <c>/data/Invoice__ChangeEvent</c>.</summary>
    public static string ChangeTopic(IReadOnlyEntityType entityType)
    {
        var objectName = entityType.GetSalesforceObjectName();
        return "/data/" + (objectName.EndsWith("__c", StringComparison.OrdinalIgnoreCase) ? objectName[..^1] : objectName) + "ChangeEvent";
    }

    internal static void CheckConstructible(IEntityType entityType)
    {
        if (entityType.ClrType.GetConstructor(
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic,
                Type.EmptyTypes) == null)
        {
            throw new InvalidOperationException(
                $"Events are mapped to new '{entityType.DisplayName()}' instances, which needs a parameterless constructor "
                + "(it can be private).");
        }
    }

    internal static SalesforceEntityChange<TEntity> ToChange<TEntity>(IEntityType entityType, SalesforceEvent e, SalesforceChangeEventHeader header)
        where TEntity : class
    {
        var changeType = header.ChangeType switch
        {
            "CREATE" => SalesforceChangeType.Create,
            "UPDATE" => SalesforceChangeType.Update,
            "DELETE" => SalesforceChangeType.Delete,
            "UNDELETE" => SalesforceChangeType.Undelete,
            _ => SalesforceChangeType.Gap
        };

        CheckConstructible(entityType);
        var entity = (TEntity)Activator.CreateInstance(entityType.ClrType, nonPublic: true)!;
        var key = entityType.FindPrimaryKey()?.Properties.FirstOrDefault();
        if (key != null && header.RecordIds.Count > 0)
        {
            Set(key, entity, header.RecordIds[0]);
        }

        var changed = new List<string>();
        var stale = new List<string>();
        if (changeType is SalesforceChangeType.Create or SalesforceChangeType.Update or SalesforceChangeType.Undelete)
        {
            var values = Flatten(e.Fields);

            // A create carries every field set; an update, the changed (and nulled) ones.
            var setFields = changeType == SalesforceChangeType.Update
                ? new HashSet<string>(header.ChangedFields.Concat(header.NulledFields).SelectMany(FlatNames), StringComparer.OrdinalIgnoreCase)
                : null;

            // Long text fields can arrive as a diff of their old value, not the new value.
            var diffFields = new HashSet<string>(header.DiffFields.SelectMany(FlatNames), StringComparer.OrdinalIgnoreCase);

            foreach (var property in entityType.GetProperties())
            {
                var field = property.GetSalesforceFieldName();
                if (property != key && diffFields.Contains(field))
                {
                    stale.Add(property.Name);
                    continue;
                }

                if (property == key || field.Contains('.') || !values.TryGetValue(field, out var value)
                    || (setFields != null ? !setFields.Contains(field) : value == null))
                {
                    continue;
                }

                Set(property, entity, value);
                changed.Add(property.Name);
            }
        }

        return new SalesforceEntityChange<TEntity>(changeType, header.RecordIds, entity, changed, e, stale);
    }

    /// <summary>
    /// Change events nest compound fields (<c>BillingAddress.City</c>, <c>Name.LastName</c>), which entities map flat
    /// (<c>BillingCity</c>, <c>LastName</c>): both names are given.
    /// </summary>
    private static Dictionary<string, object?> Flatten(IReadOnlyDictionary<string, object?> fields)
    {
        var flat = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in fields)
        {
            if (value is IReadOnlyDictionary<string, object?> compound && name != "ChangeEventHeader")
            {
                foreach (var (component, componentValue) in compound)
                {
                    foreach (var flatName in FlatNames(name + "." + component))
                    {
                        flat.TryAdd(flatName, componentValue);
                    }
                }
            }
            else
            {
                flat[name] = value;
            }
        }

        return flat;
    }

    private static IEnumerable<string> FlatNames(string field)
    {
        var dot = field.IndexOf('.');
        if (dot < 0)
        {
            yield return field;
            yield break;
        }

        var compound = field[..dot];
        var component = field[(dot + 1)..];
        yield return component;
        yield return (compound.EndsWith("Address", StringComparison.Ordinal) ? compound[..^"Address".Length] : compound) + component;
    }

    private static void Set(IProperty property, object entity, object? value)
    {
        var converted = Convert(property, value);
        if (property.PropertyInfo is { CanWrite: true } info)
        {
            info.SetValue(entity, converted);
        }
        else if (property.FieldInfo is { } field)
        {
            field.SetValue(entity, converted);
        }
    }

    private static object? Convert(IProperty property, object? value)
    {
        var converter = property.GetTypeMapping().Converter;
        var type = converter?.ProviderClrType ?? property.ClrType;
        var underlying = Nullable.GetUnderlyingType(type) ?? type;

        // Change events carry dates as days (int) and date/times as milliseconds (long) since 1970.
        object? provider = (value, underlying) switch
        {
            (null, _) => SalesforceValueReader.ReadValue(default, type),
            (long ms, var t) when t == typeof(DateTime) => DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime,
            (long ms, var t) when t == typeof(DateTimeOffset) => DateTimeOffset.FromUnixTimeMilliseconds(ms),
            (long ms, var t) when t == typeof(DateOnly) => DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime),
            (int days, var t) when t == typeof(DateOnly) => DateOnly.FromDayNumber(DateOnly.FromDateTime(DateTime.UnixEpoch).DayNumber + days),
            (int days, var t) when t == typeof(DateTime) => DateTime.UnixEpoch.AddDays(days),
            (long ms, var t) when t == typeof(TimeOnly) => TimeOnly.FromTimeSpan(TimeSpan.FromMilliseconds(ms)),
            (int ms, var t) when t == typeof(TimeOnly) => TimeOnly.FromTimeSpan(TimeSpan.FromMilliseconds(ms)),
            _ => SalesforceValueReader.ReadValue(JsonSerializer.SerializeToElement(value), type)
        };

        return converter != null && provider != null ? converter.ConvertFromProvider(provider) : provider;
    }
}
