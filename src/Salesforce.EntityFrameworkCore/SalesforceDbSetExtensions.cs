using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Salesforce.EntityFrameworkCore.Storage.Internal;

namespace Salesforce.EntityFrameworkCore;

public static class SalesforceDbSetExtensions
{
    /// <summary>
    /// Begins tracking the entity so that <c>SaveChanges</c> upserts it: the record whose external Id
    /// (configured with <c>IsSalesforceExternalId()</c>) matches is updated, or a new record is created.
    /// The entity gets the record's Salesforce Id either way.
    /// </summary>
    /// <remarks>
    /// Null properties aren't sent, so they leave existing values unchanged on update. Upserts aren't
    /// concurrency-checked.
    /// </remarks>
    public static EntityEntry<TEntity> Upsert<TEntity>(this DbSet<TEntity> set, TEntity entity)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(entity);

        var entityType = set.EntityType;
        if (entityType.FindSalesforceExternalIdProperty() == null)
        {
            throw new InvalidOperationException(
                $"Cannot upsert '{entityType.DisplayName()}': it has no external Id. Mark the property mapped to the "
                + "Salesforce External ID field with IsSalesforceExternalId().");
        }

        set.GetService<SalesforceUpsertTracker>().Mark(entity);
        return set.Add(entity);
    }

    /// <inheritdoc cref="Upsert{TEntity}(DbSet{TEntity}, TEntity)" />
    public static void UpsertRange<TEntity>(this DbSet<TEntity> set, IEnumerable<TEntity> entities)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(entities);

        foreach (var entity in entities)
        {
            set.Upsert(entity);
        }
    }
}
