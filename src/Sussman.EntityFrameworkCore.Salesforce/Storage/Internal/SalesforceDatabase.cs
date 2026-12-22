using System.Diagnostics;
using System.Globalization;
using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Update;
using Microsoft.Extensions.DependencyInjection;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;
using Sussman.EntityFrameworkCore.Salesforce.Diagnostics.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Query.Expressions.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Query.Internal;
using Sussman.Salesforce;

namespace Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;

/// <summary>
/// Persists changes through the Salesforce Composite API with <c>allOrNone</c>, so a <c>SaveChanges</c> call either
/// fully succeeds or leaves Salesforce unchanged.
/// </summary>
/// <remarks>
/// <para>
/// The Composite API accepts 25 operations per request. Larger saves are split into several requests; each is
/// atomic, but earlier requests are not rolled back if a later one fails (a warning is logged when this happens).
/// </para>
/// <para>
/// A concurrency token (a <c>LastModifiedDate</c> or <c>SystemModstamp</c> property configured with
/// <c>IsConcurrencyToken()</c>) is sent as <c>If-Unmodified-Since</c>; a record changed since it was loaded fails
/// with <see cref="DbUpdateConcurrencyException"/>. The header has one-second precision.
/// </para>
/// <para>
/// Store-generated properties (e.g. <c>LastModifiedDate</c>) are re-read within the same request, so tracked
/// entities stay current.
/// </para>
/// </remarks>
public class SalesforceDatabase(
    DatabaseDependencies dependencies,
    ISalesforceClient salesforceClient,
    IDiagnosticsLogger<DbLoggerCategory.Database.Command> commandLogger,
    IDiagnosticsLogger<DbLoggerCategory.Update> updateLogger,
    SalesforceUpsertTracker upsertTracker,
    SalesforceRecordTypeResolver recordTypes,
    ICurrentDbContext currentContext,
    IDbContextOptions contextOptions,
    SalesforceSaveOutcomeTracker outcomeTracker)
    : Database(dependencies)
{
    // Checked once per context, at its first save (see SalesforceOptionsExtension.ValidateBulkClient).
    private readonly bool _bulkClientChecked = CheckBulkClient(contextOptions);

    private static bool CheckBulkClient(IDbContextOptions options)
    {
        options.FindExtension<Infrastructure.Internal.SalesforceOptionsExtension>()?.ValidateBulkClient(options);
        return true;
    }

    public override int SaveChanges(IList<IUpdateEntry> entries)
        => SaveChangesAsync(entries, async: false, CancellationToken.None).GetAwaiter().GetResult();

    public override Task<int> SaveChangesAsync(IList<IUpdateEntry> entries, CancellationToken cancellationToken = default)
        => SaveChangesAsync(entries, async: true, cancellationToken);

    private async Task<int> SaveChangesAsync(IList<IUpdateEntry> entries, bool async, CancellationToken cancellationToken)
    {
        // SaveChangesPartialAsync: each record succeeds or fails on its own; refused ones are recorded, not thrown.
        var partial = SalesforcePartialSave.For(currentContext.Context);

        // Partial: the refused entries, and the temporary keys of refused inserts (their new children aren't sent).
        var failedEntries = new HashSet<IUpdateEntry>();
        var failedKeys = new HashSet<string>(StringComparer.Ordinal);
        var toSave = entries.Where(IsSaved).ToList();

        // Children whose parent is deleted in this save through a cascading relationship: Salesforce deletes them with
        // the parent, and deleting them explicitly in the same transaction fails (ENTITY_IS_DELETED).
        var cascaded = FindCascadedDeletes(toSave);
        var ordered = Order(toSave.Where(e => !cascaded.ContainsKey(e)).ToList());
        if (ordered.Count == 0)
        {
            return 0;
        }

        CheckUpserts(ordered);

        // Checked for concurrency without a version (attached without being loaded): refused before anything is sent, or,
        // in a partial save, reported with what it would delete, and the rest saved.
        foreach (var entry in ordered.Concat(cascaded.Keys).ToList())
        {
            if (UnsetConcurrencyToken(entry, cascaded.ContainsKey(entry)) is not { } problem)
            {
                continue;
            }

            if (partial == null)
            {
                throw new InvalidOperationException("Nothing was saved: " + problem);
            }

            RecordFailure(entry, [new SalesforceError("CONCURRENCY_TOKEN_UNSET", problem)], conflict: false);
            var root = entry;
            while (cascaded.TryGetValue(root, out var parent))
            {
                root = parent;
            }

            if (root != entry && !IsFailed(root))
            {
                RecordFailure(root, [new SalesforceError("CHILD_NOT_DELETED",
                    $"A record that deleting it would delete ('{entry.EntityType.DisplayName()}') couldn't be checked: CONCURRENCY_TOKEN_UNSET: {problem}")], conflict: false);
            }
        }

        ordered.RemoveAll(IsFailed);

        // A Bulk API job that timed out or was canceled may still apply these: sending them again could duplicate them.
        if (ordered.FirstOrDefault(e => outcomeTracker.IsUnknown(e, out _)) is { } uncertain)
        {
            outcomeTracker.IsUnknown(uncertain, out var jobs);
            throw new InvalidOperationException(
                $"A '{uncertain.EntityType.DisplayName()}' being saved was sent in Bulk API job {jobs}, whose outcome is unknown (it timed out or "
                + "was canceled, and may still apply it). Check the job in Setup > Bulk Data Load Jobs, then reload the entity (or detach it) "
                + "before saving it again.");
        }

        // Inserts (and upserts) into entities mapped to a record type set its Id, looked up once per object and context,
        // unless every one of them sets RecordTypeId itself.
        var recordTypeIds = new Dictionary<IEntityType, string>();
        foreach (var entityType in ordered.Where(e => e.EntityState == EntityState.Added && FindRecordTypeId(e) == null)
                     .Select(e => e.EntityType).Distinct())
        {
            try
            {
                if (await recordTypes.FindIdAsync(entityType, async, cancellationToken).ConfigureAwait(false) is { } recordTypeId)
                {
                    recordTypeIds[entityType] = recordTypeId;
                }
            }
            catch (Exception e) when (SalesforceRequestFailure.Is(e))
            {
                throw new DbUpdateException(
                    $"Nothing was saved: reading the record type of '{entityType.DisplayName()}' failed: {e.Message}", e,
                    ordered.Where(o => o.EntityType == entityType).ToList());
            }
        }

        // Other deleted children of deleted parents: Salesforce may still cascade, so they go in an earlier request.
        var deleteParents = FindDeletedParents(toSave, cascaded);

        // Partial: a child moved off a parent deleted in this save. If its update is refused, deleting the parent would
        // delete it too (a cascade), so the parent's delete waits for the child's update, in a later request.
        var movedOff = partial != null ? FindMovedChildren(toSave) : [];
        bool StartsNewRequest(IUpdateEntry entry, List<IUpdateEntry> current)
            => entry.EntityState == EntityState.Deleted
               && current.Any(c => deleteParents.GetValueOrDefault(c)?.Contains(entry) == true
                                   || movedOff.GetValueOrDefault(entry)?.Contains(c) == true);

        var batches = Batch(ordered, SalesforceClient.MaxCompositeSubrequests, countRefreshes: true, StartsNewRequest);
        var options = contextOptions.FindExtension<Infrastructure.Internal.SalesforceOptionsExtension>();
        var graphUsage = options?.CompositeGraphUsage ?? SalesforceCompositeGraphUsage.WhenSaveFits;

        // Large: doesn't fit one composite request by size (not just split to order deletes).
        var isLarge = batches.Count > 1
                      && Batch(ordered, SalesforceClient.MaxCompositeSubrequests, countRefreshes: true, static (_, _) => false).Count > 1;

        // Concurrency checks are conditional requests, which Salesforce doesn't take in a graph ("HttpHeaders are not
        // supported in Graph API", verified against an org).
        static bool IsChecked(IUpdateEntry e)
            => e.EntityState is EntityState.Modified or EntityState.Deleted && GetConcurrencyHeaders(e) != null
               || e.SharedIdentityEntry != null && GetConcurrencyHeaders(e.SharedIdentityEntry) != null;

        var conditional = isLarge && ordered.Any(IsChecked);
        if (conditional && graphUsage == SalesforceCompositeGraphUsage.Always && partial == null)
        {
            var checkedEntry = ordered.First(IsChecked);
            var change = checkedEntry.SharedIdentityEntry != null ? "replaced" : checkedEntry.EntityState.ToString().ToLowerInvariant();
            throw new InvalidOperationException(
                $"Nothing was saved: UseCompositeGraphs(SalesforceCompositeGraphUsage.Always) can't save changes checked for concurrency (e.g. the "
                + $"'{checkedEntry.EntityType.DisplayName()}' being {change}), since Salesforce's Composite Graph API doesn't take the "
                + "conditional requests that check them. Save those changes separately, or turn graphs off for this context "
                + "(UseCompositeGraphs(SalesforceCompositeGraphUsage.Never)).");
        }

        // A graph holds chains of up to 15 records referencing the one before (a parent inserted with its children, ...):
        // 16 fail, verified against an org.
        var tooDeep = isLarge && GraphDepth(ordered) > SalesforceClient.MaxGraphDepth;
        if (tooDeep && graphUsage == SalesforceCompositeGraphUsage.Always && partial == null)
        {
            throw new InvalidOperationException(
                $"Nothing was saved: UseCompositeGraphs(SalesforceCompositeGraphUsage.Always) can't save records that reference each other more than "
                + $"{SalesforceClient.MaxGraphDepth} deep (a hierarchy of new parents and children, ...): Salesforce's Composite Graph API "
                + "doesn't take deeper chains. Save the hierarchy in parts, or turn graphs off for this context (UseCompositeGraphs(SalesforceCompositeGraphUsage.Never)).");
        }

        // A large save goes out as all-or-nothing composite graphs: always with UseCompositeGraphs(SalesforceCompositeGraphUsage.Always), and by
        // default when it fits one graph (500 operations), so that it's atomic in one request. Not by default for binary
        // content (kept on composite requests, whose size limit is documented for it), or before API version 50.0.
        var graphs = isLarge && !conditional && !tooDeep
                     && (graphUsage == SalesforceCompositeGraphUsage.Always
                         || graphUsage == SalesforceCompositeGraphUsage.WhenSaveFits && !HasBinaryContent(ordered) && SupportsGraphs(options))
            ? Batch(ordered, SalesforceClient.MaxGraphNodes, countRefreshes: false, StartsNewRequest)
            : null;
        List<SaveGroup> groups;
        if (partial != null)
        {
            // Partial: requests that report each record (Composite, sObject Collections), not all-or-nothing graphs
            // or Bulk API jobs.
            groups = isLarge && options?.UseSObjectCollections != false
                ? PlanCollections(ordered, StartsNewRequest)
                : batches.Select(b => new SaveGroup(SaveKind.Composite, b)).ToList();
        }
        else if (graphs != null && graphUsage == SalesforceCompositeGraphUsage.Always)
        {
            groups = graphs.Select(b => new SaveGroup(SaveKind.Graph, b)).ToList();
        }
        else if (options?.BulkApiThreshold is { } threshold
                 && ordered.GroupBy(e => (e.EntityType.GetSalesforceObjectName(), e.EntityState)).Any(g => g.Count() >= threshold)
                 && PlanBulk(PlanCollections(ordered, StartsNewRequest), threshold, StartsNewRequest) is var bulkPlan
                 && bulkPlan.Any(g => g.Kind is SaveKind.BulkCreate or SaveKind.BulkUpdate or SaveKind.BulkDelete))
        {
            // UseBulkApi(n): at least n records of one object and operation go through Bulk API jobs (planned like
            // collections: by dependency level for inserts), the rest as usual. Only when a job runs: otherwise the save
            // is planned as usual (one atomic composite request when it fits).
            groups = bulkPlan;
            if (options.UseSObjectCollections == false || !isLarge)
            {
                groups = groups.SelectMany(g => g.Kind is SaveKind.CollectionCreate or SaveKind.CollectionUpdate or SaveKind.CollectionDelete
                        ? Batch(g.Entries, SalesforceClient.MaxCompositeSubrequests, countRefreshes: true, StartsNewRequest).Select(b => new SaveGroup(SaveKind.Composite, b))
                        : [g])
                    .ToList();
            }
        }
        else if (graphs is [var graph])
        {
            groups = [new SaveGroup(SaveKind.Graph, graph)];
        }
        else if (isLarge && options?.UseSObjectCollections != false)
        {
            // Otherwise, a large save sends what it can through sObject Collections: 200 records per request.
            groups = PlanCollections(ordered, StartsNewRequest);
        }
        else
        {
            groups = batches.Select(b => new SaveGroup(SaveKind.Composite, b)).ToList();
        }

        // UseMultipartUploadsForBinaryContent(n): large binary content goes in multipart requests of its own, where the
        // plan has it (the requests around it split, in order).
        if (options?.MultipartBinaryThreshold is { } minimumBytes)
        {
            groups = groups.SelectMany(g => g.Kind is SaveKind.Composite or SaveKind.Graph ? SplitMultipart(g, minimumBytes) : [g]).ToList();
        }

        IEnumerable<SaveGroup> SplitMultipart(SaveGroup group, int minimumBytes)
        {
            var rest = new List<IUpdateEntry>();
            foreach (var entry in group.Entries)
            {
                if (MultipartBinary(entry, minimumBytes) == null)
                {
                    rest.Add(entry);
                    continue;
                }

                if (rest.Count > 0)
                {
                    yield return group with { Entries = rest };
                    rest = [];
                }

                yield return new SaveGroup(SaveKind.Multipart, [entry]);
            }

            if (rest.Count > 0)
            {
                yield return group with { Entries = rest };
            }
        }

        if (groups.Count > 1)
        {
            updateLogger.SaveSpansMultipleRequests(ordered.Count, groups.Count);
        }

        // Concurrency checks that can't run in the same transaction as their delete: cascaded children (never sent) and
        // deletes after the first request that deletes anything (an earlier request may already have deleted children).
        // They run first, so a conflict stops the save before anything is committed.
        // In a partial save, every checked delete is checked first: its guard and delete aren't one transaction there.
        IEnumerable<IUpdateEntry> firstDeletes = partial != null ? [] : groups.FirstOrDefault(g => g.Entries.Any(e => e.EntityState == EntityState.Deleted))?.Entries ?? [];
        var preGuards = cascaded.Keys.Where(e => !IsFailed(e))
            .Concat(ordered.Where(e => e.EntityState == EntityState.Deleted && !firstDeletes.Contains(e)))
            .Select(e => (Entry: e, Headers: GetConcurrencyHeaders(e)))
            .Where(g => g.Headers != null)
            .ToList();
        if (preGuards.Count > 0)
        {
            var conflicts = await CheckBeforeDeletingAsync(preGuards!).ConfigureAwait(false);
            if (conflicts.Count > 0)
            {
                // A cascaded child changed since it was loaded: its (root) parent isn't deleted either, or Salesforce
                // would delete the child with it.
                foreach (var child in conflicts.Where(cascaded.ContainsKey).ToList())
                {
                    var root = child;
                    while (cascaded.TryGetValue(root, out var parent))
                    {
                        root = parent;
                    }

                    if (conflicts.Add(root))
                    {
                        // As the child's check failed: a conflict, or another refusal (e.g. no access).
                        var (_, childErrors, childConflict) = partial!.Last(f => f.Entry == child);
                        RecordFailure(root, [new SalesforceError("CHILD_NOT_DELETED",
                            $"A record that deleting it would delete ('{child.EntityType.DisplayName()}') couldn't be checked: "
                            + string.Join("; ", childErrors.Select(e => $"{e.ErrorCode}: {e.Message}")))], childConflict);
                    }
                }

                groups = groups.Select(g => g with { Entries = g.Entries.Where(e => !conflicts.Contains(e)).ToList() })
                    .Where(g => g.Entries.Count > 0)
                    .ToList();
            }
        }

        // Checked already: deleting their children first may change them legitimately (e.g. roll-up summaries).
        var checkedEarlier = preGuards.Select(g => g.Entry).ToHashSet();

        // The bulk client, resolved before anything is saved: a missing one fails the save up front, not halfway.
        ISalesforceBulkClient? bulkClient = null;
        if (groups.Any(g => g.Kind is SaveKind.BulkCreate or SaveKind.BulkUpdate or SaveKind.BulkDelete))
        {
            try
            {
                bulkClient = ((IInfrastructure<IServiceProvider>)currentContext.Context).Instance.GetRequiredService<SalesforceBulkClientAccessor>().Client;
            }
            catch (NotSupportedException e)
            {
                throw new DbUpdateException($"Nothing was saved: {e.Message}", e, ordered);
            }
        }

        // Temporary keys of records inserted by earlier requests, mapped to their Salesforce Ids.
        var insertedIds = new Dictionary<string, string>();
        var savedEntries = new List<IUpdateEntry>();
        var operationIndex = 0;

        try
        {
            foreach (var planned in groups)
            {
                var group = planned;
                if (partial != null)
                {
                    // Deletes of parents whose moved child's update was refused: kept, or the cascade would delete the child.
                    var kept = group.Entries.Where(e => e.EntityState == EntityState.Deleted
                                                        && movedOff.GetValueOrDefault(e)?.FirstOrDefault(IsFailed) is { } child
                                                        && Block(e, child)).ToList();
                    if (kept.Count > 0)
                    {
                        group = group with { Entries = group.Entries.Except(kept).ToList() };
                        if (group.Entries.Count == 0)
                        {
                            continue;
                        }
                    }

                    bool Block(IUpdateEntry parent, IUpdateEntry child)
                    {
                        RecordFailure(parent, [new SalesforceError("CHILD_NOT_MOVED",
                            $"A '{child.EntityType.DisplayName()}' moved off it wasn't saved (see its failure): deleting it would delete that record too.")], conflict: false);
                        return true;
                    }
                }

                await (group.Kind switch
                {
                    SaveKind.Composite or SaveKind.Graph => SaveBatchAsync(group.Entries, group.Kind == SaveKind.Graph),
                    SaveKind.BulkCreate or SaveKind.BulkUpdate or SaveKind.BulkDelete => SaveBulkAsync(group),
                    SaveKind.Multipart => SaveMultipartAsync(group.Entries.Single()),
                    _ => SaveCollectionAsync(group)
                }).ConfigureAwait(false);
            }
        }
        catch when (savedEntries.Count > 0)
        {
            // Earlier requests were committed and can't be rolled back. Mark their entries as saved, so that calling
            // SaveChanges again (after fixing the problem) only retries the rest instead of inserting duplicates.
            AddCascaded();
            AcceptChanges(savedEntries);
            throw;
        }

        AddCascaded();
        if (partial != null)
        {
            // Records Salesforce would have deleted with a parent whose delete was refused: reported with it.
            var saved = savedEntries.ToHashSet();
            foreach (var (child, parent) in cascaded)
            {
                if (!saved.Contains(child) && !IsFailed(child))
                {
                    RecordFailure(child, [new SalesforceError("PARENT_NOT_DELETED",
                        $"It's deleted with its '{parent.EntityType.DisplayName()}', which wasn't deleted (see its failure).")], conflict: false);
                }
            }

            // EF Core doesn't accept a partial save's entries: all but the refused ones are accepted here (including
            // those that had nothing to send), the refused ones stay as they were.
            AcceptChanges(entries
                .Where(e => !IsFailed(e) && (e.SharedIdentityEntry == null || !IsFailed(e.SharedIdentityEntry)))
                .OrderBy(e => e.EntityState == EntityState.Deleted ? 0 : 1)
                .ToList());
        }

        return savedEntries.Count;

        bool IsFailed(IUpdateEntry entry) => failedEntries.Contains(entry);

        void RecordFailure(IUpdateEntry entry, IReadOnlyList<SalesforceError> errors, bool conflict)
        {
            partial!.Add((entry, errors, conflict));
            failedEntries.Add(entry);
            if (entry.EntityState == EntityState.Added && TemporaryKey(entry) is { } temporaryKey)
            {
                failedKeys.Add(temporaryKey);
            }
        }

        // The foreign key of the entry that references a new parent a partial save refused, if any.
        IProperty? FailedParentReference(IUpdateEntry entry)
            => failedKeys.Count == 0
                ? null
                : entry.EntityType.GetFlattenedProperties().FirstOrDefault(p => p.IsForeignKey() && entry.GetCurrentValue(p) is string key && failedKeys.Contains(key));

        static SalesforceError ParentNotSaved(IProperty reference)
            => new("PARENT_NOT_SAVED", $"The new record its '{reference.Name}' references wasn't saved (see its failure).");

        // A partial save's results: the refused records recorded, the others returned to be completed.
        List<SaveOperation> KeepSucceeded(List<SaveOperation> batch, Dictionary<string, SalesforceCompositeSubresponse> resultsById)
        {
            var succeeded = new List<SaveOperation>();
            foreach (var operation in batch)
            {
                var result = resultsById.GetValueOrDefault(operation.Write.ReferenceId);
                if (result is { IsSuccess: true })
                {
                    succeeded.Add(operation);
                    continue;
                }

                if (FailedParentReference(operation.Entry) is { } parentReference)
                {
                    // It referenced a new parent refused earlier in the request: Salesforce halts it (PROCESSING_HALTED), and
                    // the reason is the parent's failure, as when the parent is refused in an earlier request.
                    RecordFailure(operation.Entry, [ParentNotSaved(parentReference)], conflict: false);
                    continue;
                }

                var conflict = result != null && operation.State is EntityState.Modified or EntityState.Deleted && IsConcurrencyFailure(result);
                IReadOnlyList<SalesforceError> errors = result?.Errors is { Count: > 0 } reported
                    ? reported
                    : [new SalesforceError(conflict ? "CONCURRENCY_CONFLICT" : "UNKNOWN_FAILURE",
                        conflict ? "The record was changed or deleted in Salesforce after it was loaded." : "Salesforce reported no result for the record.")];
                RecordFailure(operation.Entry, errors, conflict);
            }

            return succeeded;
        }

        async Task<HashSet<IUpdateEntry>> CheckBeforeDeletingAsync(List<(IUpdateEntry Entry, Dictionary<string, string> Headers)> guards)
        {
            var conflicts = new HashSet<IUpdateEntry>();
            foreach (var chunk in guards.Chunk(SalesforceClient.MaxCompositeSubrequests))
            {
                var subrequests = chunk.Select((g, i) => new SalesforceCompositeSubrequest(
                    "PATCH",
                    $"sobjects/{Uri.EscapeDataString(g.Entry.EntityType.GetSalesforceObjectName())}/{Uri.EscapeDataString(GetId(g.Entry, GetIdProperty(g.Entry.EntityType)))}",
                    "pre" + i.ToString(CultureInfo.InvariantCulture),
                    new Dictionary<string, object?>(),
                    g.Headers)).ToList();

                IReadOnlyList<SalesforceCompositeSubresponse> results;
                try
                {
                    results = await RunAsync(
                        ct => salesforceClient.ExecuteCompositeAsync(subrequests, allOrNone: partial == null, ct),
                        (c, ct) => c.ExecuteComposite(subrequests, allOrNone: partial == null, ct)).ConfigureAwait(false);
                }
                catch (Exception e) when (SalesforceRequestFailure.Is(e))
                {
                    // The checks change nothing: no doubt about their outcome.
                    throw new DbUpdateException($"Saving changes to Salesforce failed: {Diagnostics.Internal.SalesforceModelMismatch.WithHint(e).Message}", e, chunk.Select(g => g.Entry).ToList());
                }

                var failed = chunk.Zip(results).Where(p => !p.Second.IsSuccess).ToList();
                if (partial != null)
                {
                    // Each checked on its own: a conflict leaves that record (not the save) unsaved.
                    foreach (var ((refused, _), refusal) in failed)
                    {
                        conflicts.Add(refused);
                        RecordFailure(refused, refusal.Errors is { Count: > 0 } reported ? reported
                            : [new SalesforceError("CONCURRENCY_CONFLICT", "The record was changed or deleted in Salesforce after it was loaded.")],
                            IsConcurrencyFailure(refusal));
                    }

                    continue;
                }

                if ((failed.FirstOrDefault(p => !p.Second.WasRolledBack) is { First.Entry: not null } cause ? cause : failed.FirstOrDefault())
                    is { First.Entry: { } entry, Second: { } result })
                {
                    var objectName = entry.EntityType.GetSalesforceObjectName();
                    if (IsConcurrencyFailure(result))
                    {
                        throw new DbUpdateConcurrencyException(
                            $"The {objectName} record '{GetId(entry, GetIdProperty(entry.EntityType))}' "
                            + (result.HttpStatusCode == (int)HttpStatusCode.PreconditionFailed ? "was modified in Salesforce after it was loaded." : "no longer exists in Salesforce.")
                            + " Nothing was saved. Reload the entity and retry.",
                            [entry]);
                    }

                    var apiException = new SalesforceApiException((HttpStatusCode)result.HttpStatusCode, result.Errors, null);
                    throw new DbUpdateException(
                        $"Checking '{entry.EntityType.DisplayName()}' before deleting it failed: {SalesforceMessages.Sentence(apiException.Message)} Nothing was saved.",
                        apiException,
                        [entry]);
                }
            }

            return conflicts;
        }

        // Records deleted by Salesforce's cascade count as saved once their (root) parent's delete is.
        void AddCascaded()
        {
            var saved = savedEntries.ToHashSet();
            foreach (var (child, _) in cascaded)
            {
                var root = child;
                while (cascaded.TryGetValue(root, out var parent))
                {
                    root = parent;
                }

                if (saved.Contains(root))
                {
                    savedEntries.Add(child);
                }
            }
        }

        List<SaveOperation> CreateOperations(List<IUpdateEntry> batchEntries, bool referenceEarlierInserts)
        {
            var keys = new KeyResolver(insertedIds);
            var batch = new List<SaveOperation>();
            foreach (var entry in batchEntries)
            {
                if (partial != null && FailedParentReference(entry) is { } reference)
                {
                    // A new parent it references was refused: it isn't sent.
                    RecordFailure(entry, [ParentNotSaved(reference)], conflict: false);
                    continue;
                }

                if (CreateOperation(entry, operationIndex++, keys, recordTypeIds) is { } operation)
                {
                    if (checkedEarlier.Contains(entry))
                    {
                        operation.Guard = null;
                    }

                    batch.Add(operation);
                    if (operation.TemporaryKey != null && referenceEarlierInserts)
                    {
                        // Later operations in the same request reference the new record as @{opN.id}.
                        keys.AddPending(operation.TemporaryKey, operation.Write.ReferenceId);
                    }
                }
            }

            return batch;
        }

        // Records the results of a committed request: new Ids, store-generated values, and the entries as saved.
        void Complete(List<SaveOperation> batch, Dictionary<string, SalesforceCompositeSubresponse> resultsById)
        {
            foreach (var operation in batch)
            {
                if (operation.ApplyResults(resultsById) is { } id && operation.TemporaryKey != null)
                {
                    insertedIds[operation.TemporaryKey] = id;
                }
            }

            savedEntries.AddRange(batch.Select(o => o.Entry));

            foreach (var operation in batch.Where(o => o.IsUpsert))
            {
                upsertTracker.Unmark(operation.Entry);
            }
        }

        // One record whose binary content is sent as a file, in a multipart request (an insert, or an update of the content).
        async Task SaveMultipartAsync(IUpdateEntry entry)
        {
            var saved = savedEntries.Count;
            var binary = MultipartBinary(entry, 0)!;
            var batch = CreateOperations([entry], referenceEarlierInserts: false);
            if (batch is not [var operation])
            {
                return;
            }

            var fieldName = binary.GetSalesforceFieldName();
            var fields = operation.Fields.Where(f => f.Key != fieldName).ToDictionary(f => f.Key, f => f.Value);
            var content = (byte[])entry.GetCurrentValue(binary)!;

            // The file's name: a ContentVersion's PathOnClient, a record's Name, or the field's.
            var fileName = (entry.EntityType.GetFlattenedProperties()
                               .Where(p => p.GetSalesforceFieldName() is "PathOnClient" or "Name")
                               .OrderBy(p => p.GetSalesforceFieldName() == "PathOnClient" ? 0 : 1)
                               .Select(p => entry.GetCurrentValue(p) as string)
                               .FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)))
                           ?? fieldName;

            string? id;
            var stopwatch = Stopwatch.StartNew();
            try
            {
                using var stream = new MemoryStream(content, writable: false);
                id = operation.State == EntityState.Added
                    ? await RunAsync(ct => salesforceClient.CreateWithBlobAsync(operation.ObjectName, fields, fieldName, stream, fileName, ct), null)
                        .ConfigureAwait(false)
                    : await RunAsync(async ct =>
                        {
                            await salesforceClient.UpdateWithBlobAsync(operation.ObjectName, operation.Id!, fields, fieldName, stream, fileName, ct).ConfigureAwait(false);
                            return operation.Id;
                        }, null)
                        .ConfigureAwait(false);
            }
            catch (SalesforceApiException e) when (partial != null && IsRecordRefusal(e))
            {
                // Refused (not a failure of the request itself): recorded.
                RecordFailure(entry, e.Errors, conflict: false);
                return;
            }
            catch (Exception e) when (SalesforceRequestFailure.Is(e))
            {
                throw new DbUpdateException($"Saving changes to Salesforce failed: {SalesforceMessages.Sentence(Diagnostics.Internal.SalesforceModelMismatch.WithHint(e).Message)}{SalesforceRequestFailure.OutcomeNote(e)}{EarlierChangesNote(saved)}", e, [entry]);
            }

            commandLogger.ExecutedSave(batch.Select(o => o.Describe(commandLogger.ShouldLogSensitiveData())).ToList(), stopwatch.Elapsed);

            var resultsById = new Dictionary<string, SalesforceCompositeSubresponse>
            {
                [operation.Write.ReferenceId] = ToSubresponse(operation, new SalesforceRecordResult(id, true, []))
            };
            await RefreshAsync(batch, resultsById).ConfigureAwait(false);
            Complete(batch, resultsById);
        }

        async Task SaveCollectionAsync(SaveGroup group)
        {
            var saved = savedEntries.Count;

            // Records in one collection never reference each other: parents are in earlier groups.
            var batch = CreateOperations(group.Entries, referenceEarlierInserts: false);
            if (batch.Count == 0)
            {
                return;
            }

            IReadOnlyList<SalesforceRecordResult> results;
            var stopwatch = Stopwatch.StartNew();
            try
            {
                results = group.Kind switch
                {
                    SaveKind.CollectionCreate => await CreateRecords(batch.Select(o => new SalesforceNewRecord(o.ObjectName, o.Fields)).ToList()).ConfigureAwait(false),
                    SaveKind.CollectionUpdate => await UpdateRecords(batch.Select(o => new SalesforceRecord(o.ObjectName, o.Id!, o.Fields)).ToList()).ConfigureAwait(false),
                    _ => await DeleteRecords(batch.Select(o => o.Id!).ToList()).ConfigureAwait(false)
                };
            }
            catch (Exception e) when (SalesforceRequestFailure.Is(e))
            {
                throw new DbUpdateException(
                    $"Saving changes to Salesforce failed: {SalesforceMessages.Sentence(Diagnostics.Internal.SalesforceModelMismatch.WithHint(e).Message)}{SalesforceRequestFailure.OutcomeNote(e)}{EarlierChangesNote(saved)}",
                    e,
                    batch.Select(o => o.Entry).ToList());
            }

            commandLogger.ExecutedSave(batch.Select(o => o.Describe(commandLogger.ShouldLogSensitiveData())).ToList(), stopwatch.Elapsed);

            if (results.Count != batch.Count)
            {
                throw new DbUpdateException(
                    $"Salesforce returned {results.Count} results for {batch.Count} records; the outcome of this request is unknown."
                    + EarlierChangesNote(saved),
                    batch.Select(o => o.Entry).ToList());
            }

            var resultsById = batch.Zip(results).ToDictionary(p => p.First.Write.ReferenceId, p => ToSubresponse(p.First, p.Second));
            if (partial != null)
            {
                batch = KeepSucceeded(batch, resultsById);
            }
            else
            {
                // The records' errors come inside a successful response.
                ThrowIfFailed(batch, resultsById, saved, hasStatuses: false);
            }

            await RefreshAsync(batch, resultsById).ConfigureAwait(false);
            Complete(batch, resultsById);
        }

        async Task SaveBulkAsync(SaveGroup group)
        {
            var savedBefore = savedEntries.Count;

            // Records in one job never reference each other: parents are in earlier groups.
            var batch = CreateOperations(group.Entries, referenceEarlierInserts: false);
            if (batch.Count == 0)
            {
                return;
            }

            var objectName = batch[0].ObjectName;
            var operation = group.Kind switch
            {
                SaveKind.BulkCreate => SalesforceBulkOperation.Insert,
                SaveKind.BulkUpdate => SalesforceBulkOperation.Update,
                _ => SalesforceBulkOperation.Delete
            };
            var records = batch.Select(o => (IReadOnlyDictionary<string, object?>)(operation switch
            {
                SalesforceBulkOperation.Insert => new Dictionary<string, object?>(o.Fields),
                SalesforceBulkOperation.Update => new Dictionary<string, object?>(o.Fields) { ["Id"] = o.Id },
                _ => new Dictionary<string, object?> { ["Id"] = o.Id }
            })).ToList();

            var options = contextOptions.FindExtension<Infrastructure.Internal.SalesforceOptionsExtension>()?.BulkOptions;
            var stopwatch = Stopwatch.StartNew();
            SalesforceBulkResult result;
            SalesforceBulkException? jobFailure = null;
            try
            {
                var job = new SalesforceBulkJob(objectName, operation);
                result = async
                    ? await bulkClient!.RunBulkJobAsync(job, records, options, cancellationToken).ConfigureAwait(false)
                    : Task.Run(() => bulkClient!.RunBulkJobAsync(job, records, options, cancellationToken), cancellationToken).GetAwaiter().GetResult();
            }
            catch (SalesforceBulkException e)
            {
                // Earlier jobs were applied: their records are saved. The others' outcome may be unknown (below).
                result = e.PartialResult;
                jobFailure = e;
            }
            catch (OperationCanceledException e)
            {
                // A job may have started: its records may still be written.
                MarkUnknown(batch.Select(o => o.Entry), "(canceled)");
                throw new DbUpdateException(
                    $"Saving {batch.Count} {objectName} records through a Bulk API job was canceled. A job that started keeps running and may "
                    + "still apply them: these entries aren't sent again by SaveChanges; reload them (or detach them) after checking "
                    + "Setup > Bulk Data Load Jobs." + EarlierChangesNote(savedBefore), e, batch.Select(o => o.Entry).ToList());
            }
            catch (Exception e) when (SalesforceRequestFailure.Is(e) || e is InvalidOperationException)
            {
                throw new DbUpdateException(
                    $"Saving {batch.Count} {objectName} records through the Bulk API failed: {SalesforceMessages.Sentence(Diagnostics.Internal.SalesforceModelMismatch.WithHint(e).Message)}" + EarlierChangesNote(savedBefore),
                    e, batch.Select(o => o.Entry).ToList());
            }

            commandLogger.ExecutedSave(
                [$"{operation.ToString().ToUpperInvariant()} {objectName} ({batch.Count} records, Bulk API job {string.Join(", ", result.JobIds)})"],
                stopwatch.Elapsed);

            // Results come back in any order: updates and deletes by Id (15 or 18 characters), inserts by their fields as
            // submitted (records with identical fields are interchangeable).
            var outcomes = new Dictionary<SaveOperation, SalesforceRecordResult>();
            var unmatchedSuccesses = 0;
            var unmatchedFailures = new List<string?>();
            if (operation == SalesforceBulkOperation.Insert)
            {
                var signatures = new SalesforceBulkSignature(records, batch.Select(o => o.Entry.EntityType));
                var pending = new Dictionary<string, Queue<SaveOperation>>(StringComparer.Ordinal);
                foreach (var (o, record) in batch.Zip(records))
                {
                    var signature = signatures.Of(record);
                    if (!pending.TryGetValue(signature, out var queue))
                    {
                        pending[signature] = queue = new Queue<SaveOperation>();
                    }

                    queue.Enqueue(o);
                }

                foreach (var (record, success) in result.Successful.Select(r => (r, true)).Concat(result.Failed.Select(r => (r, false))))
                {
                    var signature = signatures.Of(record.Fields);
                    if (pending.TryGetValue(signature, out var queue) && queue.TryDequeue(out var o))
                    {
                        outcomes[o] = new SalesforceRecordResult(record.Id, success, success ? [] : [BulkError(record.Error)]);
                    }
                    else if (success)
                    {
                        unmatchedSuccesses++;
                    }
                    else
                    {
                        unmatchedFailures.Add(record.Error);
                    }
                }
            }
            else
            {
                // 15- and 18-character Ids of a record share their first 15 characters.
                static string IdKey(string id) => id.Length >= 15 ? id[..15] : id;
                var byId = batch.ToDictionary(o => IdKey(o.Id!), StringComparer.Ordinal);
                foreach (var (record, success) in result.Successful.Select(r => (r, true)).Concat(result.Failed.Select(r => (r, false))))
                {
                    var id = record.Id ?? record.Fields.GetValueOrDefault("Id");
                    if (id != null && byId.TryGetValue(IdKey(id), out var o))
                    {
                        outcomes[o] = new SalesforceRecordResult(o.Id, success, success ? [] : [BulkError(record.Error)]);
                    }
                    else if (success)
                    {
                        unmatchedSuccesses++;
                    }
                    else
                    {
                        unmatchedFailures.Add(record.Error);
                    }
                }
            }

            // Records without a result, in a job that was started: their outcome is unknown, and they must not be sent again,
            // unless Salesforce's results account for all of them as refused or not processed (and every success was matched).
            // Those of a job that wasn't started weren't saved.
            var withoutResult = batch.Where(o => !outcomes.ContainsKey(o)).ToList();
            var unknown = batch.Take(jobFailure?.StartedRecords ?? batch.Count).Where(o => !outcomes.ContainsKey(o)).ToList();
            var outcomeUnknown = unknown.Count > 0
                                 && (unmatchedSuccesses > 0 || JobOutcomeUnknown(jobFailure)
                                     // Not for an exception made elsewhere, which may not count them.
                                     || jobFailure is null or { StartedRecords: not null } && unknown.Count > result.Unprocessed + unmatchedFailures.Count);
            if (outcomeUnknown)
            {
                MarkUnknown(unknown.Select(o => o.Entry), string.Join(", ", result.JobIds.DefaultIfEmpty("(unknown)")));
            }

            var unreported = unmatchedFailures.Count == 0
                ? "The Bulk API job didn't report this record."
                : $"The Bulk API job's results don't identify this record. Records it refused, without saying which: {string.Join("; ", unmatchedFailures.Distinct().Take(3))}";
            var unknownSet = outcomeUnknown ? unknown.ToHashSet() : [];
            foreach (var o in withoutResult)
            {
                outcomes[o] = new SalesforceRecordResult(null, false,
                    [new SalesforceError(unknownSet.Contains(o) ? "OUTCOME_UNKNOWN" : "NOT_PROCESSED", jobFailure?.Message ?? unreported)]);
            }

            var resultsById = batch.ToDictionary(o => o.Write.ReferenceId, o => ToSubresponse(o, outcomes[o]));

            // Bulk jobs aren't atomic: the records that succeeded are saved, whatever happened to the others.
            var succeeded = batch.Where(o => outcomes[o].IsSuccess).ToList();
            await RefreshAsync(succeeded, resultsById).ConfigureAwait(false);
            Complete(succeeded, resultsById);

            var failed = batch.Where(o => !outcomes[o].IsSuccess).ToList();
            if (failed.Count > 0)
            {
                var reasons = failed.Select(o => outcomes[o].Errors.FirstOrDefault()?.Message).Where(m => m != null).Distinct().Take(3);
                throw new DbUpdateException(
                    $"Saving {objectName} records through the Bulk API failed for {failed.Count} of {batch.Count} records: {SalesforceMessages.Sentence(string.Join("; ", reasons))} "
                    + $"The other {succeeded.Count} were saved: Bulk API jobs aren't atomic. "
                    + (outcomeUnknown
                        ? $"{unknown.Count} record(s) have an unknown outcome (the job may have applied them, or still do): SaveChanges won't send them again; "
                          + "reload or detach them after checking the job in Setup > Bulk Data Load Jobs. "
                        : "")
                    + $"Job(s): {string.Join(", ", result.JobIds)}." + EarlierChangesNote(savedBefore),
                    jobFailure,
                    failed.Select(o => o.Entry).ToList());
            }

            void MarkUnknown(IEnumerable<IUpdateEntry> entries, string jobs)
            {
                foreach (var entry in entries)
                {
                    outcomeTracker.MarkUnknown(entry, jobs);
                }
            }

            // Bulk errors read "STATUS_CODE:message:fields".
            static SalesforceError BulkError(string? error)
            {
                var parts = (error ?? "UNKNOWN_ERROR:The record failed.").Split(':', 3);
                return parts.Length >= 2
                    ? new SalesforceError(parts[0], parts[1], parts.Length == 3 && parts[2].Length > 0 ? parts[2].Split(',') : null)
                    : new SalesforceError("UNKNOWN_ERROR", parts[0]);
            }
        }

        async Task SaveBatchAsync(List<IUpdateEntry> batchEntries, bool useGraph)
        {
            var saved = savedEntries.Count;
            var batch = CreateOperations(batchEntries, referenceEarlierInserts: true);
            if (batch.Count == 0)
            {
                return;
            }

            // In a graph, only the writes: store-generated values are read back after it commits.
            // Delete guards go right before the deletes (after the other writes): Salesforce fails a DELETE that follows
            // another DELETE and an update in the same transaction (ENTITY_IS_DELETED) when guards and deletes alternate.
            var subrequests = batch.Where(o => o.State != EntityState.Deleted)
                .SelectMany(o => useGraph || o.Refresh == null ? [o.Write] : new[] { o.Write, o.Refresh })
                .Concat(batch.Where(o => o.Guard != null).Select(o => o.Guard!))
                .Concat(batch.Where(o => o.State == EntityState.Deleted).Select(o => o.Write))
                .ToList();
            IReadOnlyList<SalesforceCompositeSubresponse> results;

            var stopwatch = Stopwatch.StartNew();
            try
            {
                if (useGraph)
                {
                    var graph = await RunAsync(ct => salesforceClient.ExecuteGraphAsync(subrequests, ct), (c, ct) => c.ExecuteGraph(subrequests, ct)).ConfigureAwait(false);
                    results = graph.Responses;
                    if (!graph.IsSuccess && results.All(r => r.IsSuccess))
                    {
                        throw new SalesforceApiException(null,
                            [new SalesforceError("GRAPH_FAILED", "The composite graph wasn't applied, and no operation reported why.")]);
                    }
                }
                else
                {
                    results = await RunAsync(
                        ct => salesforceClient.ExecuteCompositeAsync(subrequests, allOrNone: partial == null, ct),
                        (c, ct) => c.ExecuteComposite(subrequests, allOrNone: partial == null, ct)).ConfigureAwait(false);
                }
            }
            catch (Exception e) when (SalesforceRequestFailure.Is(e))
            {
                throw new DbUpdateException(
                    $"Saving changes to Salesforce failed: {SalesforceMessages.Sentence(Diagnostics.Internal.SalesforceModelMismatch.WithHint(e).Message)}{SalesforceRequestFailure.OutcomeNote(e)}{EarlierChangesNote(saved)}",
                    e,
                    batch.Select(o => o.Entry).ToList());
            }

            commandLogger.ExecutedSave(batch.Select(o => o.Describe(commandLogger.ShouldLogSensitiveData())).ToList(), stopwatch.Elapsed);

            var resultsById = results.ToDictionary(r => r.ReferenceId);
            if (partial != null)
            {
                batch = KeepSucceeded(batch, resultsById);
            }
            else
            {
                ThrowIfFailed(batch, resultsById, saved);
            }

            if (useGraph)
            {
                await RefreshAsync(batch, resultsById).ConfigureAwait(false);
            }

            Complete(batch, resultsById);
        }

        // The request is committed; read back store-generated values (e.g. LastModifiedDate) of the records it wrote,
        // 200 per object and request. A failed read can't undo the save, so it's skipped: the values aren't refreshed.
        async Task RefreshAsync(List<SaveOperation> batch, Dictionary<string, SalesforceCompositeSubresponse> resultsById)
        {
            // Part of the save: not refused by the API budget once the save went through.
            using var continuing = Sussman.Salesforce.SalesforceApiLimits.ContinueOperation();
            var reads = batch
                .Where(o => o.RefreshFieldNames.Count > 0)
                .Select(o => (Operation: o, Id: o.Id ?? o.CreatedId(resultsById)))
                .Where(r => r.Id != null)
                .GroupBy(r => (r.Operation.ObjectName, Fields: string.Join(",", r.Operation.RefreshFieldNames)));

            foreach (var group in reads)
            {
                foreach (var chunk in group.Chunk(SalesforceClient.MaxCollectionRecords))
                {
                    try
                    {
                        var ids = chunk.Select(r => r.Id!).ToList();
                        var fields = chunk[0].Operation.RefreshFieldNames;
                        var records = await RunAsync(
                            ct => salesforceClient.RetrieveRecordsAsync(group.Key.ObjectName, ids, fields, ct),
                            (c, ct) => c.RetrieveRecords(group.Key.ObjectName, ids, fields, ct)).ConfigureAwait(false);
                        foreach (var ((operation, _), record) in chunk.Zip(records))
                        {
                            if (record.ValueKind == System.Text.Json.JsonValueKind.Object)
                            {
                                resultsById[operation.Refresh!.ReferenceId] = new SalesforceCompositeSubresponse(
                                    operation.Refresh.ReferenceId, 200, record);
                            }
                        }
                    }
                    catch (Exception e) when (e is not OutOfMemoryException)
                    {
                        // Including network errors and timeouts: throwing here would leave committed inserts as Added,
                        // and saving again would duplicate them.
                    }
                }
            }
        }

        Task<IReadOnlyList<SalesforceRecordResult>> CreateRecords(List<SalesforceNewRecord> records)
            => RunAsync(ct => salesforceClient.CreateRecordsAsync(records, allOrNone: partial == null, ct), (c, ct) => c.CreateRecords(records, allOrNone: partial == null, ct));

        Task<IReadOnlyList<SalesforceRecordResult>> UpdateRecords(List<SalesforceRecord> records)
            => RunAsync(ct => salesforceClient.UpdateRecordsAsync(records, allOrNone: partial == null, ct), (c, ct) => c.UpdateRecords(records, allOrNone: partial == null, ct));

        Task<IReadOnlyList<SalesforceRecordResult>> DeleteRecords(List<string> ids)
            => RunAsync(ct => salesforceClient.DeleteRecordsAsync(ids, allOrNone: partial == null, ct), (c, ct) => c.DeleteRecords(ids, allOrNone: partial == null, ct));

        // Synchronous SaveChanges uses synchronous I/O when the client supports it (see SalesforceCalls).
        Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> call, Func<ISalesforceSyncClient, CancellationToken, T>? syncCall)
            => SalesforceCalls.RunAsync(salesforceClient, async, call, syncCall, cancellationToken);
    }

    private enum SaveKind
    {
        Multipart,
        Composite,
        Graph,
        CollectionCreate,
        CollectionUpdate,
        CollectionDelete,
        BulkCreate,
        BulkUpdate,
        BulkDelete
    }

    /// <summary>
    /// Turns runs of collection requests of one object and operation that add up to <paramref name="threshold"/> records
    /// into one Bulk API job each. Inserts keep their dependency levels (a level's job finishes before the next level's
    /// starts); deletes that must follow other deletes (children of deleted parents) aren't merged across that boundary.
    /// </summary>
    private static List<SaveGroup> PlanBulk(
        List<SaveGroup> groups, int threshold, Func<IUpdateEntry, List<IUpdateEntry>, bool> startsNewRequest)
    {
        var planned = new List<SaveGroup>();
        var i = 0;
        while (i < groups.Count)
        {
            var kind = groups[i].Kind;
            if (kind is not (SaveKind.CollectionCreate or SaveKind.CollectionUpdate or SaveKind.CollectionDelete))
            {
                planned.Add(groups[i++]);
                continue;
            }

            // The run: consecutive groups of this kind (creates also of the same object, since they're grouped by level
            // and object), unless a delete has to wait for the deletes before it.
            var run = new List<IUpdateEntry>(groups[i].Entries);
            var objectOfRun = groups[i].Entries[0].EntityType.GetSalesforceObjectName();
            var j = i + 1;
            while (j < groups.Count && groups[j].Kind == kind
                   && (kind != SaveKind.CollectionCreate || groups[j].Entries[0].EntityType.GetSalesforceObjectName() == objectOfRun
                       && !ReferencesAny(groups[j], run))
                   && !groups[j].Entries.Any(e => startsNewRequest(e, run)))
            {
                run.AddRange(groups[j].Entries);
                j++;
            }

            // Within the run, an object with enough records gets a job; the rest stays on collections.
            var bulkKind = kind switch
            {
                SaveKind.CollectionCreate => SaveKind.BulkCreate,
                SaveKind.CollectionUpdate => SaveKind.BulkUpdate,
                _ => SaveKind.BulkDelete
            };
            var rest = new List<IUpdateEntry>();
            foreach (var byObject in run.GroupBy(e => e.EntityType.GetSalesforceObjectName(), StringComparer.Ordinal))
            {
                if (byObject.Count() >= threshold)
                {
                    planned.Add(new SaveGroup(bulkKind, byObject.ToList()));
                }
                else
                {
                    rest.AddRange(byObject);
                }
            }

            planned.AddRange(rest.Chunk(SalesforceClient.MaxCollectionRecords).Select(c => new SaveGroup(kind, c.ToList())));
            i = j;
        }

        return planned;

        // An insert group whose records reference records of the run is a later dependency level: a job of its own,
        // after the run's.
        static bool ReferencesAny(SaveGroup group, List<IUpdateEntry> run)
        {
            var keys = run.Select(TemporaryKey).Where(k => k != null).ToHashSet();
            return group.Entries.Any(e => e.EntityType.GetForeignKeys().Any(fk => e.GetCurrentValue(fk.Properties[0]) is string value && keys.Contains(value)));
        }
    }

    private sealed record SaveGroup(SaveKind Kind, List<IUpdateEntry> Entries);

    /// <summary>
    /// Groups a large save for sObject Collections: inserts by dependency level (parents in earlier requests, since
    /// records in one collection can't reference each other) and object, then updates and deletes without concurrency
    /// tokens. Upserts, replacements and concurrency-checked changes go in composite requests, in order.
    /// </summary>
    private List<SaveGroup> PlanCollections(List<IUpdateEntry> ordered, Func<IUpdateEntry, List<IUpdateEntry>, bool> startsNewRequest)
    {
        var inserts = ordered.Where(e => e.EntityState == EntityState.Added && !IsReplacement(e)).ToList();
        var insertsByKey = new Dictionary<string, IUpdateEntry>();
        foreach (var entry in inserts)
        {
            if (TemporaryKey(entry) is { } key)
            {
                insertsByKey[key] = entry;
            }
        }

        var levels = new Dictionary<IUpdateEntry, int>();
        int Level(IUpdateEntry entry, int depth)
        {
            if (levels.TryGetValue(entry, out var level))
            {
                return level;
            }

            level = depth > 100
                ? 0
                : entry.EntityType.GetForeignKeys()
                    .Select(fk => entry.GetCurrentValue(fk.Properties[0]) is string value
                                  && insertsByKey.TryGetValue(value, out var parent) && parent != entry
                        ? Level(parent, depth + 1) + 1
                        : 0)
                    .DefaultIfEmpty(0)
                    .Max();
            levels[entry] = level;
            return level;
        }

        // Stable: within a level, the original order (and so the composite requests' order) is kept.
        var reordered = inserts
            .OrderBy(e => Level(e, 0))
            .ThenBy(e => e.EntityType.GetSalesforceObjectName(), StringComparer.Ordinal)
            .Concat(ordered.Where(e => !(e.EntityState == EntityState.Added && !IsReplacement(e))))
            .ToList();

        SaveKind KindOf(IUpdateEntry entry)
            => entry switch
            {
                _ when IsReplacement(entry) => SaveKind.Composite,
                { EntityState: EntityState.Added } when upsertTracker.IsMarked(entry) => SaveKind.Composite,
                // Binary content stays on composite requests, whose size limit is documented for it.
                _ when entry.EntityType.GetFlattenedProperties().Any(p => p.ClrType == typeof(byte[])) && entry.EntityState != EntityState.Deleted
                    => SaveKind.Composite,
                { EntityState: EntityState.Added } => SaveKind.CollectionCreate,
                _ when GetConcurrencyHeaders(entry) != null => SaveKind.Composite,
                { EntityState: EntityState.Modified } => SaveKind.CollectionUpdate,
                _ => SaveKind.CollectionDelete
            };

        var groups = new List<SaveGroup>();
        var composite = new List<IUpdateEntry>();
        object? currentKey = null;

        void FlushComposite()
        {
            if (composite.Count > 0)
            {
                groups.AddRange(Batch(composite, SalesforceClient.MaxCompositeSubrequests, countRefreshes: true, startsNewRequest)
                    .Select(b => new SaveGroup(SaveKind.Composite, b)));
                composite = [];
            }
        }

        foreach (var entry in reordered)
        {
            var kind = KindOf(entry);
            if (kind == SaveKind.Composite)
            {
                composite.Add(entry);
                currentKey = null;
                continue;
            }

            FlushComposite();

            // Inserts are grouped by level and object; updates and deletes of different objects can share a request.
            object key = kind == SaveKind.CollectionCreate
                ? (kind, levels[entry], entry.EntityType.GetSalesforceObjectName())
                : kind;
            if (!Equals(key, currentKey) || groups[^1].Entries.Count == SalesforceClient.MaxCollectionRecords
                || startsNewRequest(entry, groups[^1].Entries))
            {
                groups.Add(new SaveGroup(kind, []));
                currentKey = key;
            }

            groups[^1].Entries.Add(entry);
        }

        FlushComposite();
        return groups;
    }

    /// <summary>An sObject Collections result as a composite subresponse, so both are checked and applied alike.</summary>
    private static SalesforceCompositeSubresponse ToSubresponse(SaveOperation operation, SalesforceRecordResult result)
    {
        var referenceId = operation.Write.ReferenceId;
        if (result.IsSuccess)
        {
            return new SalesforceCompositeSubresponse(referenceId, 200,
                System.Text.Json.JsonSerializer.SerializeToElement(new Dictionary<string, object?> { ["id"] = result.Id, ["success"] = true }));
        }

        // Collections report a rolled-back record with its own code; composite with PROCESSING_HALTED.
        var errors = result.WasRolledBack
            ? [new SalesforceError("PROCESSING_HALTED", "Rolled back because another record failed.")]
            : result.Errors;

        // A record that no longer exists: composite reports 404, collections a code. Either way it's a concurrency
        // failure. (For updates, INVALID_CROSS_REFERENCE_KEY can also mean a bad lookup value, so only deletes use it.)
        var missing = errors.Any(e => e.ErrorCode is "ENTITY_IS_DELETED" or "NOT_FOUND"
                                      || (operation.State == EntityState.Deleted && e.ErrorCode == "INVALID_CROSS_REFERENCE_KEY"));
        return new SalesforceCompositeSubresponse(referenceId, missing ? 404 : 400, System.Text.Json.JsonSerializer.SerializeToElement(errors));
    }

    /// <summary>
    /// Updates and deletes checked for concurrency whose token has no original value (<c>default</c>, as on an entity
    /// attached without loading it: <c>Attach(new Account { Id = id })</c>, <c>Remove(new Contact { Id = id })</c>, or
    /// <c>Update</c> of an object built from a request without the token): <c>If-Unmodified-Since</c> of year 1 would make
    /// Salesforce refuse every one as modified (<c>412</c>, checked in an org), reported as a conflict that reloading
    /// doesn't explain. Rejected before anything is sent, saying what to do (the problem, or null). Children deleted by
    /// a parent's cascade are checked too (before their parent's delete, <c>CheckBeforeDeletingAsync</c>).
    /// </summary>
    private static string? UnsetConcurrencyToken(IUpdateEntry entry, bool cascaded)
    {
        var checkedEntry = entry.EntityState is EntityState.Modified or EntityState.Deleted ? entry : entry.SharedIdentityEntry;
        if (checkedEntry?.EntityType.GetProperties().FirstOrDefault(p => p.IsConcurrencyToken) is not { } token
            || checkedEntry.GetOriginalValue(token) is not (DateTime { Ticks: 0 } or DateTimeOffset { Ticks: 0 }))
        {
            return null;
        }

        var change = entry.SharedIdentityEntry != null && entry.EntityState == EntityState.Added ? "replaced"
            : cascaded ? "deleted with its parent"
            : checkedEntry.EntityState == EntityState.Deleted ? "deleted" : "updated";
        var entity = checkedEntry.EntityType.DisplayName();
        return $"the '{entity}' being {change} is checked for concurrency by '{entity}.{token.Name}' "
               + "(IsConcurrencyToken(), as scaffolded), but the value it was loaded with is unset (0001-01-01), as on an entity attached "
               + "without being loaded (Attach, Update or Remove of a new instance with only its Id). Salesforce would refuse it as "
               + "modified. Load the record before changing it, set the version it was read with "
               + $"(context.Entry(entity).Property(e => e.{token.Name}).OriginalValue = loadedValue), or, to save it without the check, "
               + $"remove the token in OnModelCreatingPartial (Property(e => e.{token.Name}).IsConcurrencyToken(false)).";
    }

    /// <summary>
    /// Upserts of the same external Id resolve to the same record, so they would end up tracked twice with one Id.
    /// Rejected before anything is sent.
    /// </summary>
    private void CheckUpserts(List<IUpdateEntry> entries)
    {
        var upserts = entries
            .Where(e => e.EntityState == EntityState.Added && upsertTracker.IsMarked(e))
            .Select(e => (Entry: e, ExternalId: e.EntityType.FindSalesforceExternalIdProperty()))
            .Where(u => u.ExternalId != null)
            .Select(u => (u.Entry, u.ExternalId, Value: u.Entry.GetCurrentValue(u.ExternalId!)))
            .ToList();

        if (upserts.Count == 0)
        {
            return;
        }

        foreach (var duplicate in upserts.GroupBy(u => (u.Entry.EntityType, u.Value)).Where(g => g.Count() > 1 && g.Key.Value != null))
        {
            throw new InvalidOperationException(
                $"{duplicate.Count()} '{duplicate.Key.EntityType.DisplayName()}' entities are upserted with the same external Id "
                + $"'{duplicate.Key.Value}'. They would update the same record; upsert one entity per external Id.");
        }

        foreach (var (entry, externalId, value) in upserts)
        {
            var tracked = currentContext.Context.ChangeTracker.Entries()
                .FirstOrDefault(e => e.Metadata == entry.EntityType
                                     && e.State != EntityState.Added
                                     && Equals(e.Property(externalId!.Name).CurrentValue, value));
            if (tracked != null && value != null)
            {
                throw new InvalidOperationException(
                    $"A '{entry.EntityType.DisplayName()}' with external Id '{value}' is already tracked by this context. "
                    + "Change that entity instead of upserting another instance.");
            }
        }
    }

    /// <summary>
    /// The longest chain of records in the save that reference a record inserted by it (a new parent's new child's new
    /// child, ...), counting the first: what a graph's references would nest.
    /// </summary>
    private static int GraphDepth(List<IUpdateEntry> ordered)
    {
        var insertsByKey = new Dictionary<string, IUpdateEntry>();
        foreach (var entry in ordered.Where(e => e.EntityState == EntityState.Added))
        {
            if (TemporaryKey(entry) is { } key)
            {
                insertsByKey[key] = entry;
            }
        }

        var depths = new Dictionary<IUpdateEntry, int>();
        int Depth(IUpdateEntry entry, int guard)
        {
            if (depths.TryGetValue(entry, out var depth))
            {
                return depth;
            }

            // Cycles can't be saved anyway: cut off rather than recurse forever.
            depth = guard > 1000
                ? 1
                : 1 + entry.EntityType.GetForeignKeys()
                    .Select(fk => entry.GetCurrentValue(fk.Properties[0]) is string value && insertsByKey.TryGetValue(value, out var parent) && parent != entry
                        ? Depth(parent, guard + 1)
                        : 0)
                    .DefaultIfEmpty(0)
                    .Max();
            depths[entry] = depth;
            return depth;
        }

        return ordered.Where(e => e.EntityState != EntityState.Deleted).Select(e => Depth(e, 0)).DefaultIfEmpty(0).Max();
    }

    /// <summary>
    /// The binary property whose content an entry sends in a multipart request (an insert or an update of the content):
    /// the only binary content it writes, of at least <paramref name="minimumBytes"/>. Not for upserts, replaced records
    /// or concurrency-checked updates, which stay in composite requests.
    /// </summary>
    private IProperty? MultipartBinary(IUpdateEntry entry, int minimumBytes)
    {
        var updated = entry.EntityState switch
        {
            EntityState.Added when !IsReplacement(entry) && !upsertTracker.IsMarked(entry) => false,
            EntityState.Modified when entry.SharedIdentityEntry == null && GetConcurrencyHeaders(entry) == null => true,
            _ => (bool?)null
        };
        if (updated == null)
        {
            return null;
        }

        // What an insert or update would write: set (or changed), and saved by the model's rules (not read-only after insert, ...).
        var written = entry.EntityType.GetProperties()
            .Where(p => p.ClrType == typeof(byte[]) && entry.GetCurrentValue(p) != null && (!updated.Value || entry.IsModified(p))
                        && (updated.Value ? p.GetAfterSaveBehavior() : p.GetBeforeSaveBehavior()) == PropertySaveBehavior.Save
                        && !p.GetSalesforceFieldName().Contains('.'))
            .ToList();
        return written is [var binary] && ((byte[])entry.GetCurrentValue(binary)!).Length is var length && length > 0 && length >= minimumBytes
            ? binary
            : null;
    }

    /// <summary>Whether the save writes binary content (base64 in the request).</summary>
    private static bool HasBinaryContent(List<IUpdateEntry> ordered)
        => ordered.Any(e => e.EntityState != EntityState.Deleted && e.EntityType.GetFlattenedProperties().Any(p => p.ClrType == typeof(byte[])));

    /// <summary>
    /// Whether the connection's API version has the Composite Graph API (50.0 and later); assumed when it isn't known (a
    /// client passed to UseSalesforce).
    /// </summary>
    private bool SupportsGraphs(Infrastructure.Internal.SalesforceOptionsExtension? options)
    {
        var application = contextOptions.FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider;
        var version = options?.Config?.ApiVersion
                      ?? (options?.FindConnectionKey(contextOptions) is { } key
                          ? application?.GetKeyedService<Sussman.Salesforce.Configuration.SalesforceConfig>(key)?.ApiVersion
                          : application?.GetService<Microsoft.Extensions.Options.IOptions<Sussman.Salesforce.Configuration.SalesforceConfig>>()?.Value.ApiVersion);
        return version == null || !decimal.TryParse(version, NumberStyles.Number, CultureInfo.InvariantCulture, out var number) || number >= 50m;
    }

    /// <summary>
    /// Accepts the changes of entries saved by a committed composite request, as EF Core would after a successful
    /// SaveChanges. There is no public API for this on <see cref="IUpdateEntry"/>.
    /// </summary>
    private static void AcceptChanges(IEnumerable<IUpdateEntry> entries)
    {
#pragma warning disable EF1001 // Internal EF Core API
        foreach (var entry in entries)
        {
            if (entry is Microsoft.EntityFrameworkCore.ChangeTracking.Internal.InternalEntityEntry internalEntry)
            {
                internalEntry.AcceptChanges();
            }
        }
#pragma warning restore EF1001
    }

    /// <summary>
    /// An entity removed and re-added with the same key (e.g. <c>Remove(a); Add(new Account { Id = a.Id })</c>):
    /// EF Core tracks a deleted and an added entry, which together replace the record.
    /// </summary>
    private static bool IsReplacement(IUpdateEntry entry)
        => entry.EntityState == EntityState.Added && entry.SharedIdentityEntry != null;

    private static bool IsSaved(IUpdateEntry entry)
        => entry.EntityState is EntityState.Added or EntityState.Modified
           // A deleted entry replaced by an added one with the same key is saved through the added entry.
           || (entry.EntityState == EntityState.Deleted && entry.SharedIdentityEntry == null);

    /// <summary>
    /// Inserts first, with parents before children so children can reference them; then updates; then deletes,
    /// children before parents (deleting a parent may cascade to its children).
    /// </summary>
    private static List<IUpdateEntry> Order(List<IUpdateEntry> entries)
    {
        var added = entries.Where(e => e.EntityState == EntityState.Added && !IsReplacement(e)).ToList();
        var addedByTemporaryKey = new Dictionary<string, IUpdateEntry>();
        foreach (var entry in added)
        {
            if (TemporaryKey(entry) is { } key)
            {
                addedByTemporaryKey[key] = entry;
            }
        }

        var ordered = new List<IUpdateEntry>();
        var visited = new HashSet<IUpdateEntry>();

        void Visit(IUpdateEntry entry)
        {
            if (!visited.Add(entry))
            {
                return;
            }

            foreach (var foreignKey in entry.EntityType.GetForeignKeys())
            {
                if (entry.GetCurrentValue(foreignKey.Properties[0]) is string value
                    && addedByTemporaryKey.TryGetValue(value, out var principal))
                {
                    Visit(principal);
                }
            }

            ordered.Add(entry);
        }

        foreach (var entry in added)
        {
            Visit(entry);
        }

        ordered.AddRange(entries.Where(e => e.EntityState == EntityState.Modified || IsReplacement(e)));
        ordered.AddRange(OrderDeletes(entries.Where(e => e.EntityState == EntityState.Deleted).ToList()));

        return ordered;
    }

    /// <summary>
    /// Deleted records whose parent is deleted in the same save through a relationship configured with
    /// <see cref="DeleteBehavior.Cascade"/>, mapped to that parent. Salesforce deletes them with the parent.
    /// </summary>
    private static Dictionary<IUpdateEntry, IUpdateEntry> FindCascadedDeletes(List<IUpdateEntry> entries)
    {
        var deleted = DeletedById(entries);
        var cascaded = new Dictionary<IUpdateEntry, IUpdateEntry>();
        foreach (var entry in deleted.Values)
        {
            foreach (var foreignKey in entry.EntityType.GetForeignKeys().Where(fk => fk.DeleteBehavior == DeleteBehavior.Cascade))
            {
                if (entry.GetOriginalValue(foreignKey.Properties[0]) is string parentId
                    && deleted.TryGetValue(parentId, out var parent) && parent != entry
                    && foreignKey.PrincipalEntityType.IsAssignableFrom(parent.EntityType))
                {
                    cascaded[entry] = parent;
                    break;
                }
            }
        }

        // Records on a cascade cycle have no parent outside it to be deleted with, so they're deleted explicitly. Records
        // whose chain only leads into a cycle stay cascaded (to a cycle member, now deleted explicitly).
        var onCycle = new HashSet<IUpdateEntry>();
        foreach (var start in cascaded.Keys)
        {
            var path = new List<IUpdateEntry>();
            var index = new Dictionary<IUpdateEntry, int>();
            for (var current = start; cascaded.ContainsKey(current) && !onCycle.Contains(current); current = cascaded[current])
            {
                if (index.TryGetValue(current, out var cycleStart))
                {
                    onCycle.UnionWith(path.Skip(cycleStart));
                    break;
                }

                index[current] = path.Count;
                path.Add(current);
            }
        }

        foreach (var entry in onCycle)
        {
            cascaded.Remove(entry);
        }

        return cascaded;
    }

    /// <summary>
    /// For each deleted record that's sent, the sent deleted records it references. A cascaded parent (never sent) is
    /// replaced by the record whose delete cascades to it, since that delete is what removes the parent.
    /// </summary>
    private static Dictionary<IUpdateEntry, HashSet<IUpdateEntry>> FindDeletedParents(
        List<IUpdateEntry> entries, Dictionary<IUpdateEntry, IUpdateEntry> cascaded)
    {
        var deleted = DeletedById(entries);
        var parents = new Dictionary<IUpdateEntry, HashSet<IUpdateEntry>>();
        foreach (var entry in deleted.Values.Where(e => !cascaded.ContainsKey(e)))
        {
            foreach (var property in entry.EntityType.GetForeignKeys().Select(fk => fk.Properties[0]).Distinct())
            {
                if (entry.GetOriginalValue(property) is not string parentId || !deleted.TryGetValue(parentId, out var parent))
                {
                    continue;
                }

                while (cascaded.TryGetValue(parent, out var root))
                {
                    parent = root;
                }

                if (parent != entry)
                {
                    (parents.TryGetValue(entry, out var set) ? set : parents[entry] = []).Add(parent);
                }
            }
        }

        return parents;
    }

    private static Dictionary<string, IUpdateEntry> DeletedById(List<IUpdateEntry> entries)
    {
        var deleted = new Dictionary<string, IUpdateEntry>();
        foreach (var entry in entries.Where(e => e.EntityState == EntityState.Deleted))
        {
            if (entry.GetOriginalValue(GetIdProperty(entry.EntityType)) is string id)
            {
                deleted[id] = entry;
            }
        }

        return deleted;
    }

    /// <summary>
    /// Deletes children before parents: Salesforce cascades some deletes (deleting a Contact deletes its Tasks), so a
    /// child deleted after its parent would no longer exist. Records that reference another deleted record (by any
    /// lookup, polymorphic ones included) go first; otherwise deeper types go first.
    /// </summary>
    private static List<IUpdateEntry> OrderDeletes(List<IUpdateEntry> deleted)
    {
        var ranks = new Dictionary<IEntityType, int>();
        var byRank = deleted.OrderByDescending(e => Rank(e.EntityType, ranks, depth: 0)).ToList();

        var byId = new Dictionary<string, IUpdateEntry>();
        foreach (var entry in deleted)
        {
            if (entry.GetOriginalValue(GetIdProperty(entry.EntityType)) is string id)
            {
                byId[id] = entry;
            }
        }

        // Each record's children among the deleted records.
        var children = new Dictionary<IUpdateEntry, List<IUpdateEntry>>();
        foreach (var entry in byRank)
        {
            foreach (var property in entry.EntityType.GetForeignKeys().Select(fk => fk.Properties[0]).Distinct())
            {
                if (entry.GetOriginalValue(property) is string parentId
                    && byId.TryGetValue(parentId, out var parent)
                    && parent != entry)
                {
                    (children.TryGetValue(parent, out var list) ? list : children[parent] = []).Add(entry);
                }
            }
        }

        // Children first (post-order), iteratively: a long chain of records mustn't overflow the stack.
        var ordered = new List<IUpdateEntry>();
        var visited = new HashSet<IUpdateEntry>();
        var stack = new Stack<(IUpdateEntry Entry, int Child)>();

        foreach (var root in byRank)
        {
            if (!visited.Add(root))
            {
                continue;
            }

            stack.Push((root, 0));
            while (stack.Count > 0)
            {
                var (entry, next) = stack.Pop();
                var entryChildren = children.GetValueOrDefault(entry) ?? [];
                if (next < entryChildren.Count)
                {
                    stack.Push((entry, next + 1));
                    if (visited.Add(entryChildren[next]))
                    {
                        stack.Push((entryChildren[next], 0));
                    }
                }
                else
                {
                    ordered.Add(entry);
                }
            }
        }

        return ordered;
    }

    /// <summary>How deep an entity type is in the parent/child hierarchy (0 for types without parents).</summary>
    private static int Rank(IEntityType entityType, Dictionary<IEntityType, int> ranks, int depth)
    {
        if (ranks.TryGetValue(entityType, out var rank))
        {
            return rank;
        }

        // Guards against self-references and cycles.
        rank = depth > 10
            ? 0
            : entityType.GetForeignKeys()
                .Where(fk => fk.PrincipalEntityType != entityType)
                .Select(fk => Rank(fk.PrincipalEntityType, ranks, depth + 1) + 1)
                .DefaultIfEmpty(0)
                .Max();

        ranks[entityType] = rank;
        return rank;
    }

    private static string? TemporaryKey(IUpdateEntry entry)
    {
        var key = GetIdProperty(entry.EntityType);
        return entry.HasTemporaryValue(key) ? entry.GetCurrentValue(key) as string : null;
    }

    /// <summary>Splits entries into requests of at most <paramref name="maxSize"/> subrequests.</summary>
    private static List<List<IUpdateEntry>> Batch(
        List<IUpdateEntry> entries, int maxSize, bool countRefreshes, Func<IUpdateEntry, List<IUpdateEntry>, bool> startsNewRequest)
    {
        var batches = new List<List<IUpdateEntry>>();
        var current = new List<IUpdateEntry>();
        var size = 0;

        foreach (var entry in entries)
        {
            // A write and the read-back of its store-generated values must be in the same request, and so must a
            // concurrency-checked delete and its guard.
            var keyProperty = GetIdProperty(entry.EntityType);
            var refreshSize = !countRefreshes ? 0 : (IsReplacement(entry) ? EntityState.Modified : entry.EntityState) switch
            {
                // Upserts also re-read fields set on update, so count both to be safe.
                EntityState.Added => GetRefreshProperties(entry.EntityType, keyProperty, ValueGenerated.OnAdd | ValueGenerated.OnUpdate).Any() ? 1 : 0,
                EntityState.Modified => GetRefreshProperties(entry.EntityType, keyProperty, ValueGenerated.OnUpdate).Any() ? 1 : 0,
                _ => 0
            };
            var guardSize = entry.EntityState == EntityState.Deleted && GetConcurrencyHeaders(entry) != null ? 1 : 0;
            var entrySize = 1 + refreshSize + guardSize;

            if (size + entrySize > maxSize || (current.Count > 0 && startsNewRequest(entry, current)))
            {
                batches.Add(current);
                current = [];
                size = 0;
            }

            current.Add(entry);
            size += entrySize;
        }

        batches.Add(current);
        return batches;
    }

    /// <summary>
    /// Resolves temporary keys in foreign keys: to <c>@{opN.id}</c> for a parent inserted earlier in the same
    /// request, or to the Salesforce Id of a parent inserted by an earlier request.
    /// </summary>
    private sealed class KeyResolver(Dictionary<string, string> insertedIds)
    {
        private readonly Dictionary<string, string> _pending = [];

        public void AddPending(string temporaryKey, string referenceId)
            => _pending[temporaryKey] = $"@{{{referenceId}.id}}";

        public bool TryResolve(string value, out string resolved)
            => _pending.TryGetValue(value, out resolved!) || insertedIds.TryGetValue(value, out resolved!);
    }

    private static void ThrowIfFailed(
        List<SaveOperation> batch,
        Dictionary<string, SalesforceCompositeSubresponse> results,
        int savedBefore,
        bool hasStatuses = true)
    {
        var failures = batch
            .SelectMany(o => o.Subrequests.Select(r => (Operation: o, Result: results.GetValueOrDefault(r.ReferenceId))))
            .Where(f => f.Result is { IsSuccess: false })
            .ToList();

        if (failures.Count == 0)
        {
            return;
        }

        // With allOrNone, the other operations report PROCESSING_HALTED; the cause is the one that didn't.
        var (operation, result) = failures.FirstOrDefault(f => !f.Result!.WasRolledBack) is { Result: not null } cause
            ? cause
            : failures[0];

        var entry = operation.Entry;
        var errors = result!.Errors;

        if (operation.State is EntityState.Modified or EntityState.Deleted && IsConcurrencyFailure(result))
        {
            throw new DbUpdateConcurrencyException(
                $"The {entry.EntityType.GetSalesforceObjectName()} record '{operation.Id}' "
                + (result.HttpStatusCode == (int)HttpStatusCode.PreconditionFailed
                    ? "was modified in Salesforce after it was loaded."
                    : "no longer exists in Salesforce.")
                + " No changes were saved by this request. Reload the entity and retry." + EarlierChangesNote(savedBefore),
                [entry]);
        }

        var apiException = new SalesforceApiException(hasStatuses ? (HttpStatusCode)result.HttpStatusCode : null, errors);
        throw new DbUpdateException(
            $"Saving {operation.State.ToString().ToLowerInvariant()} '{entry.EntityType.DisplayName()}' to Salesforce object "
            + $"'{entry.EntityType.GetSalesforceObjectName()}' failed: {SalesforceMessages.Sentence(apiException.Message)} "
            + "No changes were saved by this request." + EarlierChangesNote(savedBefore)
            + (Diagnostics.Internal.SalesforceModelMismatch.IsMismatch(errors) ? " " + Diagnostics.Internal.SalesforceModelMismatch.Hint : ""),
            apiException,
            [entry]);
    }

    /// <summary>
    /// A request refused because of its record (a validation rule, a missing field, ...), not because of the session,
    /// the org's limits or the network, which fail a partial save as they fail any.
    /// </summary>
    private static bool IsRecordRefusal(SalesforceApiException exception)
        => !SalesforceUnsent.Contains(exception)
           && (int?)exception.StatusCode is >= 400 and < 500
           && exception.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout)
           && !exception.Errors.Any(e => e.ErrorCode is "REQUEST_LIMIT_EXCEEDED" or "INVALID_SESSION_ID" or "API_DISABLED_FOR_ORG" or "API_CURRENTLY_DISABLED");

    /// <summary>
    /// Deleted entries by the modified entries moved off them (a cascading relationship's foreign key changed from the
    /// deleted record's Id).
    /// </summary>
    private static Dictionary<IUpdateEntry, List<IUpdateEntry>> FindMovedChildren(List<IUpdateEntry> entries)
    {
        var deleted = DeletedById(entries);
        var moved = new Dictionary<IUpdateEntry, List<IUpdateEntry>>();
        if (deleted.Count == 0)
        {
            return moved;
        }

        foreach (var entry in entries.Where(e => e.EntityState == EntityState.Modified))
        {
            foreach (var foreignKey in entry.EntityType.GetForeignKeys().Where(fk => fk.DeleteBehavior == DeleteBehavior.Cascade && fk.Properties.Count == 1))
            {
                var property = foreignKey.Properties[0];
                if (entry.GetOriginalValue(property) is string parentId
                    && !Equals(entry.GetCurrentValue(property), parentId)
                    && deleted.TryGetValue(parentId, out var parent)
                    && foreignKey.PrincipalEntityType.IsAssignableFrom(parent.EntityType))
                {
                    if (!moved.TryGetValue(parent, out var children))
                    {
                        moved[parent] = children = [];
                    }

                    children.Add(entry);
                }
            }
        }

        return moved;
    }

    private static bool IsConcurrencyFailure(SalesforceCompositeSubresponse result)
        => result.HttpStatusCode is (int)HttpStatusCode.PreconditionFailed or (int)HttpStatusCode.NotFound
           || result.Errors.Any(e => e.ErrorCode is "ENTITY_IS_DELETED");

    // Whether the records without a result may have been (or still be) applied by the job.
    private static bool JobOutcomeUnknown(SalesforceBulkException? failure)
        => failure != null && (failure.OutcomeUnknown ?? SalesforceUnsent.MayHaveBeenApplied(failure.InnerException!));

    private static string EarlierChangesNote(int savedBefore)
        => savedBefore > 0
            ? $" {savedBefore} earlier change(s) in this SaveChanges call were saved by a previous composite request and can't be "
              + "rolled back; they're now marked as saved, so calling SaveChanges again only retries the remaining changes."
            : "";

    private SaveOperation? CreateOperation(
        IUpdateEntry entry, int index, KeyResolver keys, IReadOnlyDictionary<IEntityType, string> recordTypeIds)
    {
        var entityType = entry.EntityType;
        var objectName = entityType.GetSalesforceObjectName();
        var keyProperty = GetIdProperty(entityType);
        var referenceId = "op" + index.ToString(CultureInfo.InvariantCulture);
        var objectPath = "sobjects/" + Uri.EscapeDataString(objectName);

        if (IsReplacement(entry))
        {
            // The record keeps its Id, so this is an update that replaces every writable field (nulls clear fields).
            var fields = new Dictionary<string, object?>();
            foreach (var property in GetWritableProperties(entityType, keyProperty))
            {
                if (property.GetAfterSaveBehavior() == PropertySaveBehavior.Save)
                {
                    fields[property.GetSalesforceFieldName()] = GetValue(entry, property, keys);
                }
            }

            var id = entry.GetCurrentValue(keyProperty) as string
                     ?? throw new InvalidOperationException($"Cannot replace '{entityType.DisplayName()}' because its Id is not set.");
            var recordPath = $"{objectPath}/{Uri.EscapeDataString(id)}";

            return new SaveOperation(entry, EntityState.Modified, keyProperty, id, null, referenceId,
                new SalesforceCompositeSubrequest("PATCH", recordPath, referenceId, fields, GetConcurrencyHeaders(entry.SharedIdentityEntry!)),
                recordPath, GetRefreshProperties(entityType, keyProperty, ValueGenerated.OnUpdate).ToList(), fields.Keys.ToList());
        }

        switch (entry.EntityState)
        {
            case EntityState.Added when upsertTracker.IsMarked(entry):
                return CreateUpsert(entry, keyProperty, referenceId, objectPath, keys, recordTypeIds);

            case EntityState.Added:
            {
                var fields = new Dictionary<string, object?>();
                foreach (var property in GetWritableProperties(entityType, keyProperty))
                {
                    if (property.GetBeforeSaveBehavior() != PropertySaveBehavior.Save
                        || (entry.HasTemporaryValue(property) && !property.IsForeignKey()))
                    {
                        continue;
                    }

                    var value = GetValue(entry, property, keys);
                    if (value != null)
                    {
                        // Omitting nulls lets Salesforce apply field defaults.
                        fields[property.GetSalesforceFieldName()] = value;
                    }
                }

                AddRecordType(entityType, fields, recordTypeIds);

                // Salesforce fails a whole composite request with JSON_PARSER_ERROR when an insert's body is {}. With a
                // null field instead, a record missing required fields gets REQUIRED_FIELD_MISSING like any other.
                if (fields.Count == 0 && GetWritableProperties(entityType, keyProperty)
                        .FirstOrDefault(p => p.GetBeforeSaveBehavior() == PropertySaveBehavior.Save) is { } first)
                {
                    fields[first.GetSalesforceFieldName()] = null;
                }

                var refresh = GetRefreshProperties(entityType, keyProperty, ValueGenerated.OnAdd)
                    .Where(p => !fields.ContainsKey(p.GetSalesforceFieldName()))
                    .ToList();

                return new SaveOperation(entry, EntityState.Added, keyProperty, null, TemporaryKey(entry), referenceId,
                    new SalesforceCompositeSubrequest("POST", objectPath, referenceId, fields),
                    $"{objectPath}/@{{{referenceId}.id}}", refresh, fields.Keys.ToList());
            }

            case EntityState.Modified:
            {
                var fields = new Dictionary<string, object?>();
                foreach (var property in GetWritableProperties(entityType, keyProperty))
                {
                    if (entry.IsModified(property) && property.GetAfterSaveBehavior() == PropertySaveBehavior.Save)
                    {
                        fields[property.GetSalesforceFieldName()] = GetValue(entry, property, keys);
                    }
                }

                if (fields.Count == 0)
                {
                    return null;
                }

                var id = GetId(entry, keyProperty);
                var recordPath = $"{objectPath}/{Uri.EscapeDataString(id)}";

                return new SaveOperation(entry, EntityState.Modified, keyProperty, id, null, referenceId,
                    new SalesforceCompositeSubrequest("PATCH", recordPath, referenceId, fields, GetConcurrencyHeaders(entry)),
                    recordPath, GetRefreshProperties(entityType, keyProperty, ValueGenerated.OnUpdate).ToList(), fields.Keys.ToList());
            }

            case EntityState.Deleted:
            {
                var id = GetId(entry, keyProperty);
                var recordPath = $"{objectPath}/{Uri.EscapeDataString(id)}";

                var headers = GetConcurrencyHeaders(entry);
                return new SaveOperation(entry, EntityState.Deleted, keyProperty, id, null, referenceId,
                    new SalesforceCompositeSubrequest("DELETE", recordPath, referenceId),
                    recordPath, [], [])
                {
                    Guard = headers == null
                        ? null
                        : new SalesforceCompositeSubrequest("PATCH", recordPath, referenceId + "_check", new Dictionary<string, object?>(), headers)
                };
            }

            default:
                return null;
        }
    }

    /// <summary>
    /// <c>PATCH sobjects/{Object}/{ExternalIdField}/{value}</c>: updates the record with that external Id, or
    /// creates one. The response carries the record's Id in both cases.
    /// </summary>
    /// <summary>HasSalesforceRecordType: a record of that type, unless the entity sets RecordTypeId itself.</summary>
    private static void AddRecordType(IEntityType entityType, Dictionary<string, object?> fields, IReadOnlyDictionary<IEntityType, string> recordTypeIds)
    {
        if (recordTypeIds.TryGetValue(entityType, out var recordTypeId)
            && !fields.Keys.Any(f => string.Equals(f, "RecordTypeId", StringComparison.OrdinalIgnoreCase)))
        {
            fields["RecordTypeId"] = recordTypeId;
        }
    }

    /// <summary>The RecordTypeId an entry sets itself, if its entity maps that field.</summary>
    private static object? FindRecordTypeId(IUpdateEntry entry)
        => entry.EntityType.GetProperties()
            .FirstOrDefault(p => string.Equals(p.GetSalesforceFieldName(), "RecordTypeId", StringComparison.OrdinalIgnoreCase))
            is { } property
            ? entry.GetCurrentValue(property)
            : null;

    private static SaveOperation CreateUpsert(
        IUpdateEntry entry, IProperty keyProperty, string referenceId, string objectPath, KeyResolver keys,
        IReadOnlyDictionary<IEntityType, string> recordTypeIds)
    {
        var entityType = entry.EntityType;
        var externalId = entityType.FindSalesforceExternalIdProperty()
                         ?? throw new InvalidOperationException($"'{entityType.DisplayName()}' has no external Id to upsert by.");

        var externalIdValue = ToSalesforceValue(externalId, entry.GetCurrentValue(externalId)) switch
        {
            null => throw new InvalidOperationException(
                $"Cannot upsert '{entityType.DisplayName()}' because its external Id '{externalId.Name}' is null."),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            var value => value.ToString()!
        };

        var fields = new Dictionary<string, object?>();
        foreach (var property in GetWritableProperties(entityType, keyProperty))
        {
            if (property == externalId
                || property.GetBeforeSaveBehavior() != PropertySaveBehavior.Save
                || (entry.HasTemporaryValue(property) && !property.IsForeignKey()))
            {
                continue;
            }

            // Omitting nulls leaves existing values unchanged on update, and applies defaults on create.
            if (GetValue(entry, property, keys) is { } value)
            {
                fields[property.GetSalesforceFieldName()] = value;
            }
        }

        // A record created (or matched) by the upsert is of the entity's record type.
        AddRecordType(entityType, fields, recordTypeIds);

        var url = $"{objectPath}/{Uri.EscapeDataString(externalId.GetSalesforceFieldName())}/{Uri.EscapeDataString(externalIdValue)}";
        var refresh = GetRefreshProperties(entityType, keyProperty, ValueGenerated.OnAdd | ValueGenerated.OnUpdate)
            .Where(p => !fields.ContainsKey(p.GetSalesforceFieldName()))
            .ToList();

        return new SaveOperation(entry, EntityState.Added, keyProperty, null, TemporaryKey(entry), referenceId,
            new SalesforceCompositeSubrequest("PATCH", url, referenceId, fields),
            $"{objectPath}/@{{{referenceId}.id}}", refresh, [externalId.GetSalesforceFieldName(), ..fields.Keys])
        {
            IsUpsert = true
        };
    }

    private static object? GetValue(IUpdateEntry entry, IProperty property, KeyResolver keys)
    {
        var value = entry.GetCurrentValue(property);

        // A foreign key to a parent inserted in this SaveChanges holds the parent's temporary key.
        if (property.IsForeignKey() && value is string key)
        {
            if (keys.TryResolve(key, out var resolved))
            {
                return resolved;
            }

            if (entry.HasTemporaryValue(property))
            {
                throw new InvalidOperationException(
                    $"'{entry.EntityType.DisplayName()}.{property.Name}' references a record that hasn't been saved. "
                    + "Add the parent to the context so that it's saved in the same SaveChanges call.");
            }
        }

        return ToSalesforceValue(property, value);
    }

    private static Dictionary<string, string>? GetConcurrencyHeaders(IUpdateEntry entry)
    {
        var token = entry.EntityType.GetProperties().FirstOrDefault(p => p.IsConcurrencyToken);
        var original = token == null ? null : entry.GetOriginalValue(token);

        DateTime? lastModified = original switch
        {
            DateTimeOffset dto => dto.UtcDateTime,
            DateTime { Kind: DateTimeKind.Local } local => local.ToUniversalTime(),
            DateTime dt => DateTime.SpecifyKind(dt, DateTimeKind.Utc),
            _ => null
        };

        return lastModified == null
            ? null
            : new Dictionary<string, string>
            {
                // RFC 1123 HTTP-date, e.g. "Mon, 15 Jan 2024 10:30:00 GMT".
                ["If-Unmodified-Since"] = lastModified.Value.ToString("r", CultureInfo.InvariantCulture)
            };
    }

    /// <summary>Store-generated properties to re-read after an insert (<see cref="ValueGenerated.OnAdd"/>) or update.</summary>
    private static IEnumerable<IProperty> GetRefreshProperties(IEntityType entityType, IProperty keyProperty, ValueGenerated when)
        => entityType.GetFlattenedProperties().Where(p =>
            p != keyProperty
            && (p.ValueGenerated & when) != 0
            && !p.GetSalesforceFieldName().Contains('.'));

    private static IEnumerable<IProperty> GetWritableProperties(IEntityType entityType, IProperty keyProperty)
        => entityType.GetFlattenedProperties().Where(p =>
            p != keyProperty
            // Relationship paths such as Owner.Name are read-only.
            && !p.GetSalesforceFieldName().Contains('.'));

    private static IProperty GetIdProperty(IEntityType entityType)
    {
        if (entityType.FindPrimaryKey() is { Properties: [var keyProperty] }
            && keyProperty.ClrType == typeof(string)
            && string.Equals(keyProperty.GetSalesforceFieldName(), "Id", StringComparison.OrdinalIgnoreCase))
        {
            return keyProperty;
        }

        throw new NotSupportedException(
            $"Cannot save '{entityType.DisplayName()}': Salesforce writes require the entity key to be a single string "
            + "property mapped to the 'Id' field. Configure it with HasKey(e => e.Id).");
    }

    private static string GetId(IUpdateEntry entry, IProperty keyProperty)
        => entry.GetOriginalValue(keyProperty) as string is { Length: > 0 } id
            ? id
            : throw new InvalidOperationException(
                $"Cannot update or delete '{entry.EntityType.DisplayName()}' because its Id is not set.");

    /// <summary>Converts a CLR value to a JSON-serializable value in the format the Salesforce REST API expects.</summary>
    /// <summary>
    /// A property's value as the provider sends it to Salesforce (converted, dates as text, enums as picklist values).
    /// Used by the provider's other packages, so it's part of their contract.
    /// </summary>
    public static object? ToSalesforceValue(IProperty property, object? value)
    {
        var converter = property.GetTypeMapping().Converter;
        if (value != null && converter != null)
        {
            value = converter.ConvertToProvider(value);
        }

        return value switch
        {
            DateTime dt => (dt.Kind switch
            {
                DateTimeKind.Local => dt.ToUniversalTime(),
                DateTimeKind.Unspecified => DateTime.SpecifyKind(dt, DateTimeKind.Utc),
                _ => dt
            }).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
            DateTimeOffset dto => dto.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
            DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            TimeOnly t => SalesforceQuerySqlGenerator.FormatTime(t),
            TimeSpan ts => SalesforceQuerySqlGenerator.FormatTime(ts),
            Enum e => SalesforcePicklist.ToStoreValue(e),
            byte[] bytes => Convert.ToBase64String(bytes),
            // A multi-select picklist: "Golf;Tennis", or null for none.
            IEnumerable<string?> values => SalesforceMultiSelect.Join(values),
            _ => value
        };
    }

    /// <summary>One entity's change: the write itself plus, if needed, a read-back of store-generated fields.</summary>
    private sealed class SaveOperation
    {
        private readonly IProperty _keyProperty;
        private readonly IReadOnlyList<IProperty> _refreshProperties;
        private readonly IReadOnlyList<string> _fieldNames;

        public SaveOperation(
            IUpdateEntry entry,
            EntityState state,
            IProperty keyProperty,
            string? id,
            string? temporaryKey,
            string referenceId,
            SalesforceCompositeSubrequest write,
            string recordPath,
            IReadOnlyList<IProperty> refreshProperties,
            IReadOnlyList<string> fieldNames)
        {
            Entry = entry;
            State = state;
            Id = id;
            Fields = write.Body as IReadOnlyDictionary<string, object?> ?? new Dictionary<string, object?>();
            RefreshFieldNames = refreshProperties.Select(p => p.GetSalesforceFieldName()).ToList();
            TemporaryKey = temporaryKey;
            _keyProperty = keyProperty;
            _refreshProperties = refreshProperties;
            _fieldNames = fieldNames;

            Write = write;
            if (refreshProperties.Count > 0)
            {
                var fields = string.Join(",", refreshProperties.Select(p => Uri.EscapeDataString(p.GetSalesforceFieldName())));
                Refresh = new SalesforceCompositeSubrequest("GET", $"{recordPath}?fields={fields}", referenceId + "_refresh");
            }


        }

        public IUpdateEntry Entry { get; }
        public EntityState State { get; }
        public string? Id { get; }
        public string ObjectName => Entry.EntityType.GetSalesforceObjectName();

        /// <summary>The fields written (the write's body).</summary>
        public IReadOnlyDictionary<string, object?> Fields { get; }

        /// <summary>Store-generated fields to read back after the write.</summary>
        public IReadOnlyList<string> RefreshFieldNames { get; }

        public string? CreatedId(Dictionary<string, SalesforceCompositeSubresponse> results)
            => results.TryGetValue(Write.ReferenceId, out var written) && written.IsSuccess
               && written.Body.ValueKind == System.Text.Json.JsonValueKind.Object && written.Body.TryGetProperty("id", out var id)
                ? id.GetString()
                : null;

        /// <summary>For an insert: the temporary key EF Core assigned, which other entries' foreign keys may hold.</summary>
        public string? TemporaryKey { get; }
        /// <summary>All of this operation's subrequests, in order: the guard, the write, the read-back.</summary>
        public IReadOnlyList<SalesforceCompositeSubrequest> Subrequests
            => [.. Guard == null ? Array.Empty<SalesforceCompositeSubrequest>() : [Guard], Write, .. Refresh == null ? Array.Empty<SalesforceCompositeSubrequest>() : [Refresh]];

        /// <summary>The insert, update, upsert or delete itself.</summary>
        public SalesforceCompositeSubrequest Write { get; }

        /// <summary>The read-back of store-generated values, if any.</summary>
        public SalesforceCompositeSubrequest? Refresh { get; }

        /// <summary>
        /// For a concurrency-checked delete: an empty <c>PATCH</c> with <c>If-Unmodified-Since</c> before the
        /// <c>DELETE</c>, which Salesforce doesn't accept conditional headers on (it fails with an internal error). A
        /// changed record fails the PATCH with 412, and allOrNone rolls the delete back; an empty PATCH changes nothing.
        /// </summary>
        public SalesforceCompositeSubrequest? Guard { get; set; }

        /// <summary>Writes back store-generated values; returns the new record's Id for an insert.</summary>
        public string? ApplyResults(Dictionary<string, SalesforceCompositeSubresponse> results)
        {
            string? createdId = null;
            if (State == EntityState.Added
                && results.TryGetValue(Write.ReferenceId, out var created)
                && created.Body.TryGetProperty("id", out var id))
            {
                createdId = id.GetString();
                Entry.SetStoreGeneratedValue(_keyProperty, createdId);
            }

            if (Refresh != null && results.TryGetValue(Refresh.ReferenceId, out var refreshed) && refreshed.IsSuccess)
            {
                foreach (var property in _refreshProperties)
                {
                    var value = SalesforceValueReader.ReadField(refreshed.Body, SoqlExpression.CreateField(property));
                    var converter = property.GetTypeMapping().Converter;
                    if (value != null && converter != null)
                    {
                        value = converter.ConvertFromProvider(value);
                    }

                    if (value != null || property.IsNullable)
                    {
                        Entry.SetStoreGeneratedValue(property, value);
                    }
                }
            }

            return createdId;
        }

        /// <summary>An insert sent as an upsert by external Id.</summary>
        public bool IsUpsert { get; init; }

        public string Describe(bool includeId)
        {
            var objectName = Entry.EntityType.GetSalesforceObjectName();
            var target = includeId && Id != null ? $"{objectName}/{Id}" : objectName;
            var verb = State switch
            {
                EntityState.Added when IsUpsert => "UPSERT",
                EntityState.Added => "INSERT",
                EntityState.Modified => "UPDATE",
                _ => "DELETE"
            };

            return _fieldNames.Count > 0 ? $"{verb} {target} ({string.Join(", ", _fieldNames)})" : $"{verb} {target}";
        }
    }
}
