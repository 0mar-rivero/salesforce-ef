using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Salesforce.EntityFrameworkCore.Storage.Internal;
using Salesforce.PubSub;

namespace Salesforce.EntityFrameworkCore;

/// <summary>A Platform Event received as its entity.</summary>
/// <param name="Event">The event's values, mapped through the model. Not tracked.</param>
/// <param name="Raw">The underlying event: its fields, schema and replay id.</param>
public sealed record SalesforceEventMessage<TEntity>(TEntity Event, SalesforceEvent Raw)
    where TEntity : class
{
    /// <summary>Store it to resume after this event (<see cref="SalesforceSubscribeOptions.ReplayAfter"/>).</summary>
    public string ReplayId => Raw.ReplayId;
}

/// <summary>Platform Events (<c>__e</c> objects) through the Pub/Sub API, as entities.</summary>
public static class SalesforcePlatformEventExtensions
{
    /// <summary>
    /// Subscribes to a Platform Event mapped as an entity (<c>Order_Shipped__e</c>, topic <c>/event/Order_Shipped__e</c>)
    /// and yields its events as they're published. Needs the Pub/Sub client
    /// (<c>services.AddSalesforce().AddPubSubClient()</c>) and the context registered with <c>AddDbContext</c>.
    /// </summary>
    public static async IAsyncEnumerable<SalesforceEventMessage<TEntity>> SubscribeAsync<TEntity>(
        this DbSet<TEntity> set,
        SalesforceSubscribeOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
        where TEntity : class
    {
        var entityType = set.EntityType;
        var topic = EventTopic(entityType);
        SalesforceChangeDataCaptureExtensions.ReadEntity<TEntity>(entityType, new Dictionary<string, object?>()); // fails early if it can't be created

        await using var scope = SalesforceChangeDataCaptureExtensions.PubSubScope(set);
        var pubSub = scope.ServiceProvider.GetRequiredService<ISalesforcePubSubClient>();
        await foreach (var e in pubSub.SubscribeAsync(topic, options, cancellationToken).ConfigureAwait(false))
        {
            yield return new SalesforceEventMessage<TEntity>(SalesforceChangeDataCaptureExtensions.ReadEntity<TEntity>(entityType, e.Fields), e);
        }
    }

    /// <summary>
    /// Publishes Platform Events through the Pub/Sub API: their mapped values (unset and store-generated properties
    /// aren't sent). Faster than saving them through <c>SaveChanges</c> for many events; the entities aren't tracked.
    /// </summary>
    /// <returns>One result per event, in order, with its replay id; failed events don't throw.</returns>
    public static async Task<IReadOnlyList<SalesforcePublishResult>> PublishAsync<TEntity>(
        this DbSet<TEntity> set, IEnumerable<TEntity> events, CancellationToken cancellationToken = default)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(events);
        var entityType = set.EntityType;
        var topic = EventTopic(entityType);
        var payloads = events.Select(e => Fields(entityType, e)).ToList();
        if (payloads.Count == 0)
        {
            return [];
        }

        await using var scope = SalesforceChangeDataCaptureExtensions.PubSubScope(set);
        return await scope.ServiceProvider.GetRequiredService<ISalesforcePubSubClient>()
            .PublishAsync(topic, payloads, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A Platform Event's topic: <c>/event/Order_Shipped__e</c>.</summary>
    public static string EventTopic(IReadOnlyEntityType entityType)
    {
        ArgumentNullException.ThrowIfNull(entityType);
        var objectName = entityType.GetSalesforceObjectName();
        return objectName.EndsWith("__e", StringComparison.OrdinalIgnoreCase)
            ? "/event/" + objectName
            : throw new InvalidOperationException(
                $"'{entityType.DisplayName()}' maps to '{objectName}', which isn't a Platform Event (__e): subscribe to an object's "
                + "changes with SubscribeChangesAsync instead.");
    }

    /// <summary>An event's values to publish, as the provider writes them.</summary>
    private static IReadOnlyDictionary<string, object?> Fields(IEntityType entityType, object entity)
    {
        var fields = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in entityType.GetProperties())
        {
            var field = property.GetSalesforceFieldName();
            if (property.IsShadowProperty() || field.Contains('.') || property.GetBeforeSaveBehavior() != PropertySaveBehavior.Save
                || property.GetGetter().GetClrValueUsingContainingEntity(entity) is not { } value)
            {
                continue;
            }

            fields[field] = SalesforceDatabase.ToSalesforceValue(property, value);
        }

        return fields;
    }
}
