using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;
using Sussman.EntityFrameworkCore.Salesforce;
using Sussman.Salesforce.PubSub;
using System.Runtime.CompilerServices;

namespace Microsoft.EntityFrameworkCore;

/// <summary>Platform Events (<c>__e</c> objects) through the Pub/Sub API, as entities.</summary>
public static class SalesforcePlatformEventExtensions
{
    /// <summary>
    /// Subscribes to a Platform Event mapped as an entity (<c>Order_Shipped__e</c>, topic <c>/event/Order_Shipped__e</c>)
    /// and yields its events as they're published. Needs the Pub/Sub client
    /// (<c>services.AddSalesforce().AddPubSubClient()</c>) and the context registered with <c>AddDbContext</c>.
    /// </summary>
    public static IAsyncEnumerable<SalesforceEventMessage<TEntity>> SubscribeAsync<TEntity>(
        this DbSet<TEntity> set,
        SalesforceSubscribeOptions? options = null,
        CancellationToken cancellationToken = default)
        where TEntity : class
    {
        // Checked when called, not at the first MoveNextAsync.
        ArgumentNullException.ThrowIfNull(set);
        var topic = EventTopic(set.EntityType);
        SalesforceChangeDataCaptureExtensions.CheckConstructible(set.EntityType);
        return Subscribe(set, topic, options, cancellationToken);
    }

    /// <summary>
    /// Subscribes to the Platform Event through a managed subscription (a <c>ManagedEventSubscription</c> on its topic, by
    /// developer name or Id): Salesforce stores how far it got, so a restarted app resumes there, without storing replay
    /// ids. An event counts as processed once the next batch is asked for (at-least-once delivery).
    /// </summary>
    [Experimental("SFEXP001", UrlFormat = "https://github.com/0mar-rivero/salesforce-ef/blob/master/docs/experimental.md#{0}")]
    public static IAsyncEnumerable<SalesforceEventMessage<TEntity>> SubscribeManagedAsync<TEntity>(
        this DbSet<TEntity> set,
        string subscription,
        SalesforceManagedSubscribeOptions? options = null,
        CancellationToken cancellationToken = default)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(set);
        ArgumentException.ThrowIfNullOrWhiteSpace(subscription);
        var objectName = EventTopic(set.EntityType)["/event/".Length..];
        SalesforceChangeDataCaptureExtensions.CheckConstructible(set.EntityType);
        return Subscribe(set, (pubSub, ct) => SalesforceChangeDataCaptureExtensions.OfEvent(
            pubSub.SubscribeManagedAsync(subscription, options, ct), subscription, objectName, set.EntityType), cancellationToken);
    }

    private static IAsyncEnumerable<SalesforceEventMessage<TEntity>> Subscribe<TEntity>(
        DbSet<TEntity> set, string topic, SalesforceSubscribeOptions? options, CancellationToken cancellationToken)
        where TEntity : class
        => Subscribe(set, (pubSub, ct) => pubSub.SubscribeAsync(topic, options, ct), cancellationToken);

    private static async IAsyncEnumerable<SalesforceEventMessage<TEntity>> Subscribe<TEntity>(
        DbSet<TEntity> set,
        Func<ISalesforcePubSubClient, CancellationToken, IAsyncEnumerable<SalesforceEvent>> subscribe,
        [EnumeratorCancellation] CancellationToken cancellationToken)
        where TEntity : class
    {
        var entityType = set.EntityType;
        await using var scope = SalesforceChangeDataCaptureExtensions.PubSubScope(set);
        var pubSub = SalesforceChangeDataCaptureExtensions.PubSubClient(set, scope);
        await foreach (var e in subscribe(pubSub, cancellationToken).ConfigureAwait(false))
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
        var topic = EventTopic(set.EntityType);
        var model = set.GetService<ICurrentDbContext>().Context.Model;

        // Each event as its own entity type (a derived type's properties too).
        var payloads = events.Select(e => e == null
                ? throw new ArgumentException("The events can't contain null.", nameof(events))
                : Fields(model.FindRuntimeEntityType(e.GetType()) ?? set.EntityType, e))
            .ToList();
        if (payloads.Count == 0)
        {
            return [];
        }

        await using var scope = SalesforceChangeDataCaptureExtensions.PubSubScope(set);
        return await SalesforceChangeDataCaptureExtensions.PubSubClient(set, scope)
            .PublishAsync(topic, payloads, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A Platform Event's topic: <c>/event/Order_Shipped__e</c>.</summary>
    internal static string EventTopic(IReadOnlyEntityType entityType)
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
