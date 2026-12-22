using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;
using Sussman.EntityFrameworkCore.Salesforce.Diagnostics.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;
using Sussman.EntityFrameworkCore.Salesforce;
using Sussman.Salesforce;

namespace Microsoft.EntityFrameworkCore;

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

    /// <summary>
    /// Replaces the content of an existing record's binary field from a stream, sent as a multipart request (files up to
    /// 2 GB), e.g. <c>await context.Attachments.UpdateBinaryAsync(id, a =&gt; a.Body, file, "q3.pdf")</c>. The record is
    /// updated immediately (not by <c>SaveChanges</c>); if it's tracked, its store-generated values (e.g. a
    /// <c>LastModifiedDate</c> concurrency token) are read back, so saving it later doesn't see a conflict.
    /// </summary>
    /// <remarks>
    /// A ContentVersion's <c>VersionData</c> can't be replaced (Salesforce refuses it): a file's new content is a new
    /// ContentVersion with its ContentDocumentId, added with <see cref="AddWithBinaryAsync{TEntity}"/>. The stream is read
    /// once; a failed upload can't be retried with the same stream.
    /// </remarks>
    public static async Task UpdateBinaryAsync<TEntity>(
        this DbSet<TEntity> set,
        string id,
        Expression<Func<TEntity, byte[]?>> property,
        Stream content,
        string fileName,
        CancellationToken cancellationToken = default)
        where TEntity : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

        var entityType = set.EntityType;
        var binary = FindBinaryProperty(entityType, property);
        var objectName = entityType.GetSalesforceObjectName();
        if (string.Equals(objectName, "ContentVersion", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "A ContentVersion's content can't be replaced: add a new ContentVersion with the file's ContentDocumentId "
                + "(AddWithBinaryAsync), which becomes its latest version.");
        }

        // A tracked copy (by its 15- or 18-character Id): a change of its content not saved yet would overwrite the upload.
        var keyProperty = entityType.FindPrimaryKey()?.Properties is [var key] ? key : null;
        var tracked = keyProperty == null
            ? null
            : set.Local.FirstOrDefault(e => SameId(set.Entry(e).Property(keyProperty.Name).CurrentValue as string, id));
        if (tracked != null && set.Entry(tracked).Property(binary.Name).IsModified)
        {
            throw new InvalidOperationException(
                $"The tracked '{entityType.DisplayName()}' '{id}' has unsaved changes to '{binary.Name}', which saving it later would write "
                + "over the uploaded content. Save or discard them first.");
        }

        var client = set.GetService<ISalesforceClient>();
        await client.UpdateWithBlobAsync(objectName, id, new Dictionary<string, object?>(), binary.GetSalesforceFieldName(), content, fileName, cancellationToken)
            .ConfigureAwait(false);
        if (tracked == null)
        {
            return;
        }

        // The tracked copy's content is the old one: not kept (as after AddWithBinaryAsync, it's null).
        var entry = set.Entry(tracked);
        var binaryMember = entry.Property(binary.Name);
        binaryMember.CurrentValue = null;
        binaryMember.OriginalValue = null;
        binaryMember.IsModified = false;
        var generated = entityType.GetFlattenedProperties()
            .Where(p => p != keyProperty && p.DeclaringType is IEntityType && (p.ValueGenerated & ValueGenerated.OnUpdate) != 0 && !p.GetSalesforceFieldName().Contains('.'))
            .ToList();
        if (generated.Count == 0)
        {
            return;
        }

        // The upload is saved: a failed read-back mustn't make it look failed (and be sent again), so the values just stay.
        System.Text.Json.JsonElement record;
        try
        {
            record = (await client.RetrieveRecordsAsync(objectName, [id], generated.Select(p => p.GetSalesforceFieldName()).ToList(), cancellationToken)
                .ConfigureAwait(false)).FirstOrDefault();
        }
        catch (Exception e) when (e is not (OutOfMemoryException or OperationCanceledException))
        {
            return;
        }

        if (record.ValueKind != System.Text.Json.JsonValueKind.Object)
        {
            return;
        }

        foreach (var field in generated)
        {
            if (record.TryGetProperty(field.GetSalesforceFieldName(), out _))
            {
                var read = Sussman.EntityFrameworkCore.Salesforce.Storage.Internal.SalesforceValueReader.ReadField(record, Sussman.EntityFrameworkCore.Salesforce.Query.Expressions.Internal.SoqlExpression.CreateField(field));
                if (read != null && field.GetTypeMapping().Converter is { } converter)
                {
                    read = converter.ConvertFromProvider(read);
                }

                // The record's value now; a value changed in memory (not yet saved) stays as it is.
                var member = entry.Property(field.Name);
                var modified = member.IsModified;
                if (!modified)
                {
                    member.CurrentValue = read;
                }

                member.OriginalValue = read;
                member.IsModified = modified;
            }
        }
    }

    // Salesforce Ids: 15 case-sensitive characters, or 18 with a checksum of their case.
    private static bool SameId(string? a, string b)
        => a != null && (string.Equals(a, b, StringComparison.Ordinal)
                         || a.Length is 15 or 18 && b.Length is 15 or 18 && string.Equals(a[..15], b[..15], StringComparison.Ordinal));

    private static IProperty FindBinaryProperty<TEntity>(IEntityType entityType, Expression<Func<TEntity, byte[]?>> property)
        => property.Body is MemberExpression { Member: var member } && entityType.FindProperty(member) is { } binary
           && binary.ClrType == typeof(byte[])
            ? binary
            : throw new ArgumentException(
                $"The expression must select a binary (byte[]) property of '{entityType.DisplayName()}', e.g. v => v.VersionData.", nameof(property));

    /// <summary>
    /// Inserts many records with Bulk API 2.0 jobs: a few jobs instead of one API call per 200 records, for loading
    /// thousands to millions of records. Each inserted entity gets its new Id; the entities aren't tracked.
    /// </summary>
    /// <returns>The number of records inserted.</returns>
    /// <remarks>
    /// The records are created when this runs, not by <c>SaveChanges</c>. Jobs take seconds to minutes and aren't atomic:
    /// if some records fail, the others are still inserted (and get their Ids), and a <see cref="DbUpdateException"/>
    /// reports the failures. Parents must already be saved; store-generated fields aren't read back.
    /// </remarks>
    public static Task<int> BulkInsertAsync<TEntity>(
        this DbSet<TEntity> set,
        IEnumerable<TEntity> entities,
        SalesforceBulkOptions? options = null,
        CancellationToken cancellationToken = default)
        where TEntity : class
        => BulkSaveAsync(set, entities, upsert: false, options, cancellationToken);

    /// <summary>
    /// Upserts many records by their external Id (configured with <c>IsSalesforceExternalId()</c>) with Bulk API 2.0 jobs:
    /// the record whose external Id matches is updated, or a new one is created. Each entity gets its record's Id; the
    /// entities aren't tracked.
    /// </summary>
    /// <returns>The number of records upserted (created or updated).</returns>
    /// <remarks>
    /// As with <see cref="Upsert{TEntity}"/>, null properties aren't sent, so they leave existing values unchanged. The
    /// records are saved when this runs, not by <c>SaveChanges</c>; jobs aren't atomic (see <see cref="BulkInsertAsync{TEntity}"/>).
    /// </remarks>
    public static Task<int> BulkUpsertAsync<TEntity>(
        this DbSet<TEntity> set,
        IEnumerable<TEntity> entities,
        SalesforceBulkOptions? options = null,
        CancellationToken cancellationToken = default)
        where TEntity : class
        => BulkSaveAsync(set, entities, upsert: true, options, cancellationToken);

    private static async Task<int> BulkSaveAsync<TEntity>(
        DbSet<TEntity> set,
        IEnumerable<TEntity> entities,
        bool upsert,
        SalesforceBulkOptions? options,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(entities);
        var list = entities.ToList();
        if (list.Count == 0)
        {
            return 0;
        }

        var verb = upsert ? "upsert" : "insert";
        var externalId = upsert
            ? set.EntityType.FindSalesforceExternalIdProperty()
              ?? throw new InvalidOperationException(
                  $"Cannot bulk upsert '{set.EntityType.DisplayName()}': it has no external Id. Mark the property mapped to the "
                  + "Salesforce External ID field with IsSalesforceExternalId().")
            : null;

        var bulk = set.GetService<SalesforceBulkClientAccessor>().Client;

        var context = set.GetService<ICurrentDbContext>().Context;
        var resolver = set.GetService<SalesforceRecordTypeResolver>();
        var records = new List<(TEntity Entity, IProperty Key, Dictionary<string, object?> Fields)>(list.Count);
        foreach (var entity in list)
        {
            var entityType = context.Model.FindRuntimeEntityType(entity.GetType()) ?? set.EntityType;
            var key = entityType.FindPrimaryKey()?.Properties is [var keyProperty] && !keyProperty.IsShadowProperty()
                ? keyProperty
                : throw new InvalidOperationException($"'{entityType.DisplayName()}' needs a single Id property to be bulk {verb}ed.");
            if (!upsert && ToProvider(key, key.GetGetter().GetClrValueUsingContainingEntity(entity)) is string { Length: > 0 })
            {
                throw new InvalidOperationException($"A '{entityType.DisplayName()}' to bulk insert already has an Id.");
            }

            var fields = InsertFields(entityType, key, entity);
            if (externalId != null)
            {
                // Read directly: the external Id is sent whatever its save behavior (as Upsert does).
                var externalIdValue = externalId.GetGetter().GetClrValueUsingContainingEntity(entity);
                if (externalIdValue is null or "")
                {
                    throw new InvalidOperationException(
                        $"A '{entityType.DisplayName()}' to bulk upsert has no '{externalId.Name}': its external Id must be set.");
                }

                fields.Remove(externalId.GetSalesforceFieldName());
                fields[externalId.GetSalesforceFieldName()] = SalesforceDatabase.ToSalesforceValue(externalId, externalIdValue);
            }

            try
            {
                if (!fields.Keys.Any(f => string.Equals(f, "RecordTypeId", StringComparison.OrdinalIgnoreCase))
                    && await resolver.FindIdAsync(entityType, async: true, cancellationToken).ConfigureAwait(false) is { } recordTypeId)
                {
                    fields["RecordTypeId"] = recordTypeId;
                }
            }
            catch (Exception e) when (Sussman.EntityFrameworkCore.Salesforce.Storage.Internal.SalesforceRequestFailure.Is(e))
            {
                throw new DbUpdateException(
                    $"Bulk {verb}ing records failed while reading the record type of '{entityType.DisplayName()}': {SalesforceMessages.Sentence(e.Message)} No records were {verb}ed.", e);
            }

            records.Add((entity, key, fields));
        }

        // Results come back in any order, with the fields as submitted: match them to the entities by those fields
        // (records with identical fields are interchangeable), or by external Id for an upsert.
        var signatures = new SalesforceBulkSignature(externalId != null
            ? records.Select(r => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?> { [externalId.GetSalesforceFieldName()] = r.Fields[externalId.GetSalesforceFieldName()] })
            : records.Select(r => (IReadOnlyDictionary<string, object?>)r.Fields),
            list.Select(e => context.Model.FindRuntimeEntityType(e.GetType()) ?? set.EntityType));
        var pending = new Dictionary<string, Queue<(TEntity Entity, IProperty Key)>>(StringComparer.Ordinal);
        foreach (var (entity, key, fields) in records)
        {
            var signature = signatures.Of(fields);
            if (!pending.TryGetValue(signature, out var queue))
            {
                pending[signature] = queue = new Queue<(TEntity, IProperty)>();
            }

            queue.Enqueue((entity, key));
        }

        // Results are matched by external Id: two entities with the same one would be the same record.
        if (externalId != null && pending.FirstOrDefault(p => p.Value.Count > 1) is { Value: not null } duplicate)
        {
            throw new InvalidOperationException(
                $"Several '{set.EntityType.DisplayName()}' entities to bulk upsert have the same '{externalId.Name}' ({duplicate.Key}): "
                + "each external Id can be upserted once per call.");
        }

        var objectName = set.EntityType.GetSalesforceObjectName();
        options ??= set.GetService<IDbContextOptions>().FindExtension<Sussman.EntityFrameworkCore.Salesforce.Infrastructure.Internal.SalesforceOptionsExtension>()?.BulkOptions;
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        SalesforceBulkResult result;
        try
        {
            result = await bulk.RunBulkJobAsync(
                upsert
                    ? new SalesforceBulkJob(objectName, SalesforceBulkOperation.Upsert, externalId!.GetSalesforceFieldName())
                    : new SalesforceBulkJob(objectName, SalesforceBulkOperation.Insert),
                records.Select(r => (IReadOnlyDictionary<string, object?>)r.Fields).ToList(),
                options,
                cancellationToken).ConfigureAwait(false);
        }
        catch (SalesforceBulkException e)
        {
            // Earlier jobs were applied: give their entities their Ids before reporting the failure.
            var unmatchedEarlier = AssignIds(e.PartialResult);
            throw new DbUpdateException(
                $"Bulk {verb}ing {objectName} records failed: {SalesforceMessages.Sentence(e.Message)} The {e.PartialResult.Successful.Count} records already {verb}ed have their Ids"
                + Unmatched(unmatchedEarlier) + ".", e);
        }
        catch (Exception e) when (Sussman.EntityFrameworkCore.Salesforce.Storage.Internal.SalesforceRequestFailure.Is(e))
        {
            // The first job couldn't be created.
            throw new DbUpdateException($"Bulk {verb}ing {objectName} records failed: {SalesforceMessages.Sentence(e.Message)} No records were {verb}ed.", e);
        }

        set.GetService<Microsoft.EntityFrameworkCore.Diagnostics.IDiagnosticsLogger<DbLoggerCategory.Database.Command>>()
            .ExecutedSave([$"{verb.ToUpperInvariant()} {objectName} ({records.Count} records, Bulk API job {string.Join(", ", result.JobIds)})"], stopwatch.Elapsed);

        var unmatched = AssignIds(result);

        if (result.Failed.Count > 0 || result.Unprocessed > 0)
        {
            var errors = result.Failed.Select(f => f.Error).Where(e => e != null).Distinct().Take(3);
            throw new DbUpdateException(
                $"Bulk {verb}ing {objectName} records failed for {result.Failed.Count + result.Unprocessed} of {records.Count} records: "
                + $"{SalesforceMessages.Sentence(string.Join("; ", errors))} The other {result.Successful.Count} were {verb}ed and have their Ids{Unmatched(unmatched)}: Bulk API jobs aren't atomic. "
                + $"See job {string.Join(", ", result.JobIds)} in Setup > Bulk Data Load Jobs.");
        }

        if (unmatched > 0)
        {
            throw new DbUpdateException(
                $"Bulk {verb}ing {objectName} records: all {result.Successful.Count} were {verb}ed, but {unmatched} of the results couldn't be matched to "
                + "their entities by the fields Salesforce echoed, so those entities have no Id. Read the records back by a field that identifies "
                + $"them (e.g. a name or an external Id). Job(s): {string.Join(", ", result.JobIds)}.");
        }

        return result.Successful.Count;

        string Unmatched(int count)
            => count == 0
                ? ""
                : $", except {count} whose results couldn't be matched to their entities by the fields Salesforce echoed (those entities have no Id: "
                  + "read the records back by a field that identifies them)";

        // Gives the entities their records' Ids; returns how many successes matched no entity.
        int AssignIds(SalesforceBulkResult bulkResult)
        {
            var unmatchedResults = 0;
            foreach (var inserted in bulkResult.Successful)
            {
                var signature = signatures.Of(inserted.Fields);
                if (inserted.Id != null && pending.TryGetValue(signature, out var queue) && queue.TryDequeue(out var match))
                {
                    // Through EF Core's setter: fields, getter-only properties and value converters (e.g. a typed Id).
                    var converter = match.Key.GetTypeMapping().Converter;
                    SetValue(match.Key, match.Entity, converter == null ? inserted.Id : converter.ConvertFromProvider(inserted.Id));
                    SetForeignKeys(context.Model.FindRuntimeEntityType(match.Entity.GetType()) ?? set.EntityType, match.Entity);
                }
                else
                {
                    unmatchedResults++;
                }
            }

            return unmatchedResults;
        }
    }

    private static object? ToProvider(IProperty property, object? value)
        => value != null && property.GetTypeMapping().Converter is { } converter ? converter.ConvertToProvider(value) : value;

    private static void SetValue(IProperty property, object entity, object? value)
    {
#pragma warning disable EF1001 // Internal EF Core API: EF Core's own setter for the property.
        ((Microsoft.EntityFrameworkCore.Metadata.Internal.IRuntimePropertyBase)property).GetSetter().SetClrValueUsingContainingEntity(entity, value);
#pragma warning restore EF1001
    }

    /// <summary>
    /// The foreign keys of a saved entity's parents set through navigations: the entity isn't tracked, so EF Core doesn't set them.
    /// Only once it's saved: a set foreign key goes before the navigation, so a failed record would be sent again with its old parent.
    /// </summary>
    private static void SetForeignKeys(IEntityType entityType, object entity)
    {
        foreach (var reference in entityType.GetNavigations().Where(n => n is { IsCollection: false, IsOnDependent: true }))
        {
            var foreignKey = reference.ForeignKey.Properties[0];
            if (!foreignKey.IsShadowProperty() && foreignKey.GetGetter().GetClrValueUsingContainingEntity(entity) == null
                && reference.GetGetter().GetClrValueUsingContainingEntity(entity) is { } parent)
            {
                SetValue(foreignKey, entity, reference.ForeignKey.PrincipalKey.Properties[0].GetGetter().GetClrValueUsingContainingEntity(parent));
            }
        }
    }

    /// <summary>The fields an insert of an untracked entity sends: writable, set, with foreign keys from saved parents.</summary>
    internal static Dictionary<string, object?> InsertFields(IEntityType entityType, IProperty key, object entity)
    {
        var fields = new Dictionary<string, object?>();
        foreach (var field in entityType.GetFlattenedProperties())
        {
            if (field == key || field.IsShadowProperty() || field.GetSalesforceFieldName().Contains('.')
                || field.GetBeforeSaveBehavior() != PropertySaveBehavior.Save
                || field.GetGetter().GetClrValueUsingContainingEntity(entity) is not { } value)
            {
                continue;
            }

            fields[field.GetSalesforceFieldName()] = SalesforceDatabase.ToSalesforceValue(field, value);
        }

        // A parent set through a navigation: its Id, which it must already have.
        foreach (var reference in entityType.GetNavigations().Where(n => n is { IsCollection: false, IsOnDependent: true }))
        {
            var foreignKey = reference.ForeignKey.Properties[0];
            var fieldName = foreignKey.GetSalesforceFieldName();
            if (fields.ContainsKey(fieldName) || reference.GetGetter().GetClrValueUsingContainingEntity(entity) is not { } parent)
            {
                continue;
            }

            var parentId = reference.ForeignKey.PrincipalKey.Properties[0].GetGetter().GetClrValueUsingContainingEntity(parent) as string
                           ?? throw new InvalidOperationException(
                               $"'{entityType.DisplayName()}.{reference.Name}' is a parent that isn't saved yet. Save parents before bulk inserting.");
            fields[fieldName] = parentId;
        }

        return fields;
    }
}
