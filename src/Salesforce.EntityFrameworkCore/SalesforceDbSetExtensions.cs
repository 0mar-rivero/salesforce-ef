using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Salesforce.Client;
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

        var entry = set.Add(entity);

        // The mark is on the tracking entry, not the entity: detaching, ChangeTracker.Clear() or context pooling start
        // a new entry, so a later Add of the same instance is an ordinary insert.
#pragma warning disable EF1001 // Internal EF Core API
        set.GetService<SalesforceUpsertTracker>().Mark(entry.GetInfrastructure());
#pragma warning restore EF1001

        return entry;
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

    /// <summary>
    /// Opens the content of a record's binary field as a stream, without loading it into memory, e.g.
    /// <c>await using var file = await context.ContentVersions.OpenBinaryAsync(id, v =&gt; v.VersionData)</c>. Query the
    /// record's other fields without the binary property to avoid downloading it with them.
    /// </summary>
    public static Task<Stream> OpenBinaryAsync<TEntity>(
        this DbSet<TEntity> set, string id, Expression<Func<TEntity, byte[]?>> property, CancellationToken cancellationToken = default)
        where TEntity : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var binary = FindBinaryProperty(set.EntityType, property);
        return set.GetService<ISalesforceClient>()
            .OpenBlobAsync(set.EntityType.GetSalesforceObjectName(), id, binary.GetSalesforceFieldName(), cancellationToken);
    }

    /// <summary>
    /// Inserts a record whose binary field's content comes from a stream, sent as a multipart request (files up to 2 GB,
    /// rather than what fits in a JSON request), e.g.
    /// <c>await context.ContentVersions.AddWithBinaryAsync(new() { Title = "Q3", PathOnClient = "q3.pdf" }, v =&gt; v.VersionData, file, "q3.pdf")</c>.
    /// The record is created immediately (not by <c>SaveChanges</c>), and the entity is then tracked as unchanged with
    /// its new Id.
    /// </summary>
    /// <remarks>
    /// The binary property stays null on the entity, and store-generated fields (e.g. ContentDocumentId) aren't read
    /// back: query them if needed. The stream is read once; a failed upload can't be retried with the same stream.
    /// </remarks>
    public static async Task<EntityEntry<TEntity>> AddWithBinaryAsync<TEntity>(
        this DbSet<TEntity> set,
        TEntity entity,
        Expression<Func<TEntity, byte[]?>> property,
        Stream content,
        string fileName,
        CancellationToken cancellationToken = default)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

        var entityType = set.EntityType.Model.FindRuntimeEntityType(entity.GetType()) ?? set.EntityType;
        var binary = FindBinaryProperty(entityType, property);
        var keyProperty = entityType.FindPrimaryKey()?.Properties is [var key]
            ? key
            : throw new InvalidOperationException($"'{entityType.DisplayName()}' needs a single Id property to be inserted with binary content.");

        // Checked before anything is created, so a failure can't leave a record behind.
        var entry = set.Entry(entity);
        if (entry.State != EntityState.Detached)
        {
            throw new InvalidOperationException(
                $"The '{entityType.DisplayName()}' passed to AddWithBinaryAsync is already tracked ({entry.State}). Pass a new, untracked entity.");
        }

        if (entry.Property(keyProperty.Name).CurrentValue is string { Length: > 0 })
        {
            throw new InvalidOperationException(
                $"The '{entityType.DisplayName()}' passed to AddWithBinaryAsync already has an Id. Pass a new entity.");
        }

        // Tracked as added (this entity only), so foreign keys of tracked parents are fixed up from navigations.
        entry.State = EntityState.Added;
        try
        {
            foreach (var reference in entityType.GetNavigations().Where(n => !n.IsCollection && n.IsOnDependent))
            {
                if (entry.Reference(reference.Name).CurrentValue != null
                    && reference.ForeignKey.Properties.Any(p => entry.Property(p.Name).CurrentValue == null || entry.Property(p.Name).IsTemporary))
                {
                    throw new InvalidOperationException(
                        $"'{entityType.DisplayName()}.{reference.Name}' is a parent that isn't saved yet. Save it first: AddWithBinaryAsync "
                        + "creates the record right away, outside SaveChanges.");
                }
            }

            // The fields an insert would send: writable, set, and not the binary content itself.
            var fields = new Dictionary<string, object?>();
            foreach (var field in entityType.GetFlattenedProperties())
            {
                if (field == keyProperty || field == binary
                    || field.GetSalesforceFieldName().Contains('.')
                    || field.GetBeforeSaveBehavior() != PropertySaveBehavior.Save)
                {
                    continue;
                }

                // Members of complex types are read from the entity; the entity's own properties (shadow foreign keys
                // included) from the entry.
                var value = field.DeclaringType is IEntityType
                    ? entry.Property(field.Name).CurrentValue
                    : field.GetGetter().GetClrValueUsingContainingEntity(entity);
                if (value != null)
                {
                    fields[field.GetSalesforceFieldName()] = SalesforceDatabase.ToSalesforceValue(field, value);
                }
            }

            if (!fields.Keys.Any(f => string.Equals(f, "RecordTypeId", StringComparison.OrdinalIgnoreCase))
                && await set.GetService<SalesforceRecordTypeResolver>().FindIdAsync(entityType, async: true, cancellationToken).ConfigureAwait(false)
                    is { } recordTypeId)
            {
                fields["RecordTypeId"] = recordTypeId;
            }

            var id = await set.GetService<ISalesforceClient>().CreateWithBlobAsync(
                entityType.GetSalesforceObjectName(), fields, binary.GetSalesforceFieldName(), content, fileName, cancellationToken).ConfigureAwait(false);

            entry.Property(keyProperty.Name).CurrentValue = id;
            entry.State = EntityState.Unchanged;
            return entry;
        }
        catch
        {
            if (entry.State == EntityState.Added)
            {
                entry.State = EntityState.Detached;
            }

            throw;
        }
    }

    private static IProperty FindBinaryProperty<TEntity>(IEntityType entityType, Expression<Func<TEntity, byte[]?>> property)
        => property.Body is MemberExpression { Member: var member } && entityType.FindProperty(member) is { } binary
           && binary.ClrType == typeof(byte[])
            ? binary
            : throw new ArgumentException(
                $"The expression must select a binary (byte[]) property of '{entityType.DisplayName()}', e.g. v => v.VersionData.", nameof(property));
}
