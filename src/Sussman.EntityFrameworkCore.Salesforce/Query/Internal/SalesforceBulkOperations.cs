using System.Globalization;
using System.Diagnostics;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;
using Sussman.EntityFrameworkCore.Salesforce.Diagnostics.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Query.Expressions.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;
using Sussman.Salesforce;

namespace Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

/// <summary>
/// Runs <c>ExecuteDelete</c>/<c>ExecuteUpdate</c>: queries the Ids of the matching records, then deletes or updates
/// them through sObject Collections, 200 records per all-or-nothing call.
/// </summary>
public static class SalesforceBulkOperations
{
    public static readonly MethodInfo ExecuteMethod = typeof(SalesforceBulkOperations).GetMethod(nameof(Execute))!;
    public static readonly MethodInfo ExecuteAsyncMethod = typeof(SalesforceBulkOperations).GetMethod(nameof(ExecuteAsync))!;

    // Synchronous calls complete synchronously (see SalesforceCalls), so waiting here doesn't block on async work.
    public static int Execute(SalesforceQueryContext queryContext, SoqlBulkOperationExpression operation)
        => ExecuteAsync(queryContext, operation, async: false).GetAwaiter().GetResult();

    public static Task<int> ExecuteAsync(SalesforceQueryContext queryContext, SoqlBulkOperationExpression operation)
        => ExecuteAsync(queryContext, operation, async: true);

    private static async Task<int> ExecuteAsync(SalesforceQueryContext queryContext, SoqlBulkOperationExpression operation, bool async)
    {
        var cancellationToken = queryContext.CancellationToken;
        var computed = operation.Setters.Where(s => s.Computed != null).ToList();

        // The records themselves only when values are computed from them; otherwise just their Ids. A record can show up
        // twice (paging over records that change), but is changed once.
        List<(string Id, System.Text.Json.JsonElement Record)> matches;
        try
        {
            matches = (await QueryRecordsAsync(queryContext, operation.IdQuery, keepRecords: computed.Count > 0, async, cancellationToken)
                    .ConfigureAwait(false))
                .DistinctBy(m => m.Id, StringComparer.Ordinal)
                .ToList();
        }
        catch (Exception e) when (SalesforceRequestFailure.Is(e))
        {
            // Every page is read before anything is written.
            throw new DbUpdateException(
                $"{(operation.Kind == SoqlBulkOperationKind.Delete ? "Deleting" : "Updating")} {operation.IdQuery.ObjectName} records failed "
                + $"while reading which ones match: {SalesforceMessages.Sentence(e.Message)} No records were changed.", e);
        }
        var ids = matches.Select(m => m.Id).ToList();

        var objectName = operation.IdQuery.ObjectName;

        // The same values for every record, and values computed from each record.
        var fields = operation.Setters.Where(s => s.Computed == null).ToDictionary(
            s => s.Field.Name,
            s => SalesforceDatabase.ToSalesforceValue(
                s.Property,
                SalesforceQuerySqlGenerator.ResolveValue(new SoqlValue(s.Value, null), queryContext.Parameters)));
        var fieldNames = operation.Setters.Select(s => s.Field.Name).ToList();

        // Every value is computed before anything is sent.
        var computedFields = computed.Count == 0
            ? null
            : matches.ToDictionary(m => m.Id, m => Compute(m.Id, m.Record, fields, computed, queryContext.Parameters), StringComparer.Ordinal);
        Func<string, IReadOnlyDictionary<string, object?>> recordFields = computedFields == null ? _ => fields : id => computedFields[id];

        var client = queryContext.SalesforceClient;
        var logger = queryContext.CommandLogger;

        // WithBulkApi(), or more records than UseBulkApi's threshold: Bulk API 2.0 jobs.
        var extension = queryContext.Context.GetService<IDbContextOptions>().FindExtension<Infrastructure.Internal.SalesforceOptionsExtension>();
        if (ids.Count > 0 && (operation.UseBulkApi || extension?.BulkApiThreshold is { } threshold && ids.Count >= threshold))
        {
            return await RunBulkJobAsync(queryContext, operation, objectName, ids, recordFields, fieldNames, extension?.BulkOptions, async, cancellationToken)
                .ConfigureAwait(false);
        }

        var done = 0;

        foreach (var chunk in ids.Chunk(SalesforceClient.MaxCollectionRecords))
        {
            var stopwatch = Stopwatch.StartNew();
            IReadOnlyList<SalesforceRecordResult> results;
            try
            {
                var records = chunk.Select(id => new SalesforceRecord(objectName, id, recordFields(id))).ToList();
                results = operation.Kind == SoqlBulkOperationKind.Delete
                    ? await SalesforceCalls.RunAsync(client, async,
                        ct => client.DeleteRecordsAsync(chunk, allOrNone: true, ct),
                        (sync, ct) => sync.DeleteRecords(chunk, allOrNone: true, ct), cancellationToken).ConfigureAwait(false)
                    : await SalesforceCalls.RunAsync(client, async,
                        ct => client.UpdateRecordsAsync(records, allOrNone: true, ct),
                        (sync, ct) => sync.UpdateRecords(records, allOrNone: true, ct), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (SalesforceRequestFailure.Is(e))
            {
                throw Failure(operation, objectName, done, e);
            }

            var verb = operation.Kind == SoqlBulkOperationKind.Delete ? "DELETE" : "UPDATE";
            logger.ExecutedSave(
                [operation.Kind == SoqlBulkOperationKind.Delete
                    ? $"{verb} {objectName} ({chunk.Length} records)"
                    : $"{verb} {objectName} ({chunk.Length} records: {string.Join(", ", fieldNames)})"],
                stopwatch.Elapsed);

            // With allOrNone, the other records report ALL_OR_NONE_OPERATION_ROLLED_BACK; the cause is the one that didn't.
            if ((results.FirstOrDefault(r => !r.IsSuccess && !r.WasRolledBack) ?? results.FirstOrDefault(r => !r.IsSuccess)) is { } failed)
            {
                throw Failure(operation, objectName, done, new SalesforceApiException(null, failed.Errors));
            }

            done += chunk.Length;
        }

        return done;
    }

    private static async Task<int> RunBulkJobAsync(
        SalesforceQueryContext queryContext,
        SoqlBulkOperationExpression operation,
        string objectName,
        IReadOnlyList<string> ids,
        Func<string, IReadOnlyDictionary<string, object?>> recordFields,
        IReadOnlyList<string> fieldNames,
        SalesforceBulkOptions? options,
        bool async,
        CancellationToken cancellationToken)
    {
        var bulk = queryContext.Context.GetService<SalesforceBulkClientAccessor>().Client;

        var isDelete = operation.Kind == SoqlBulkOperationKind.Delete;
        var records = ids
            .Select(id => (IReadOnlyDictionary<string, object?>)(isDelete
                ? new Dictionary<string, object?> { ["Id"] = id }
                : new Dictionary<string, object?>(recordFields(id)) { ["Id"] = id }))
            .ToList();

        var stopwatch = Stopwatch.StartNew();
        var job = new SalesforceBulkJob(objectName, isDelete ? SalesforceBulkOperation.Delete : SalesforceBulkOperation.Update);

        // Synchronous calls wait for the job on the thread pool (SalesforceCalls): a bulk job has no synchronous API.
        SalesforceBulkResult result;
        try
        {
            result = await SalesforceCalls.RunAsync<SalesforceBulkResult>(queryContext.SalesforceClient, async,
                ct => bulk.RunBulkJobAsync(job, records, options, ct), null, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (SalesforceRequestFailure.Is(e) || e is InvalidOperationException)
        {
            var partial = (e as SalesforceBulkException)?.PartialResult;
            throw new DbUpdateException(
                $"{(isDelete ? "Deleting" : "Updating")} {objectName} records with the Bulk API failed: {SalesforceMessages.Sentence(e.Message)}"
                + (partial is { Successful.Count: > 0 }
                    ? $" {partial.Successful.Count} records were already {(isDelete ? "deleted" : "updated")} and weren't undone."
                    : ""),
                e);
        }

        var verb = isDelete ? "DELETE" : "UPDATE";
        queryContext.CommandLogger.ExecutedSave(
            [$"{verb} {objectName} ({records.Count} records, Bulk API job {string.Join(", ", result.JobIds)}"
             + (isDelete ? ")" : $": {string.Join(", ", fieldNames)})")],
            stopwatch.Elapsed);

        if (result.Failed.Count > 0 || result.Unprocessed > 0)
        {
            var errors = result.Failed.Select(f => f.Error).Where(e => e != null).Distinct().Take(3);
            throw new DbUpdateException(
                $"{(isDelete ? "Deleting" : "Updating")} {objectName} records with the Bulk API failed for {result.Failed.Count + result.Unprocessed} "
                + $"of {records.Count} records: {SalesforceMessages.Sentence(string.Join("; ", errors))} The other {result.Successful.Count} were "
                + $"{(isDelete ? "deleted" : "updated")}: Bulk API jobs aren't atomic. See job {string.Join(", ", result.JobIds)} in Setup > Bulk Data Load Jobs.");
        }

        return result.Successful.Count;
    }

    private static DbUpdateException Failure(SoqlBulkOperationExpression operation, string objectName, int done, Exception e)
        => new(
            $"{(operation.Kind == SoqlBulkOperationKind.Delete ? "Deleting" : "Updating")} {objectName} records failed: {SalesforceMessages.Sentence(e.Message)}"
            + (done > 0
                ? $" {done} record(s) were already {(operation.Kind == SoqlBulkOperationKind.Delete ? "deleted" : "updated")} by earlier "
                  + $"requests ({SalesforceClient.MaxCollectionRecords} records each) and were not rolled back."
                : SalesforceRequestFailure.MayHaveBeenApplied(e) ? "" : " No records were changed.")
            + (SalesforceRequestFailure.MayHaveBeenApplied(e)
                ? $" This request's records (up to {SalesforceClient.MaxCollectionRecords}) may or may not have been "
                  + $"{(operation.Kind == SoqlBulkOperationKind.Delete ? "deleted" : "updated")}."
                : ""),
            e);

    /// <summary>A record's fields to set: the shared values, and those computed from it.</summary>
    private static Dictionary<string, object?> Compute(
        string id, System.Text.Json.JsonElement record, IReadOnlyDictionary<string, object?> shared, IReadOnlyList<SoqlBulkSetter> computed,
        IReadOnlyDictionary<string, object?> parameters)
    {
        var fields = new Dictionary<string, object?>(shared);
        foreach (var setter in computed)
        {
            var inputs = setter.Computed!.Inputs.Select(field =>
            {
                // As the property's value (through its converter), as the expression sees it.
                var value = SalesforceValueReader.ReadField(record, field);
                return value != null && field.Property!.GetTypeMapping().Converter is { } converter ? converter.ConvertFromProvider(value) : value;
            }).ToArray();

            // Formatting (ToString, interpolation) the same on every machine.
            object? value;
            var culture = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
                value = setter.Computed.Compute(inputs, parameters);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                throw new InvalidOperationException(
                    $"Computing '{setter.Property.Name}' ({setter.Computed.Description}) for record '{id}' failed: {SalesforceMessages.Sentence(e.Message)} No records were changed.", e);
            }
            finally
            {
                CultureInfo.CurrentCulture = culture;
            }

            fields[setter.Field.Name] = SalesforceDatabase.ToSalesforceValue(setter.Property, value);
        }

        return fields;
    }

    /// <summary>The matching records' Ids, and with <paramref name="keepRecords"/> the records (with the fields computed values read).</summary>
    private static async Task<List<(string Id, System.Text.Json.JsonElement Record)>> QueryRecordsAsync(
        SalesforceQueryContext queryContext, SoqlExpression idQuery, bool keepRecords, bool async, CancellationToken cancellationToken)
    {
        var ids = new List<(string, System.Text.Json.JsonElement)>();
        var idField = idQuery.Projection[0];
        var logger = queryContext.CommandLogger;

        foreach (var batch in new SalesforceQuerySqlGenerator().GenerateBatches(idQuery, queryContext.Parameters))
        {
            var stopwatch = Stopwatch.StartNew();
            var result = async
                ? await queryContext.QueryExecutor.ExecuteAsync(batch, queryContext.Parameters, cancellationToken).ConfigureAwait(false)
                : queryContext.QueryExecutor.Execute(batch, queryContext.Parameters, cancellationToken);
            logger.ExecutedQuery(logger.ShouldLogSensitiveData() ? batch.Text : new SalesforceQuerySqlGenerator().Generate(idQuery), stopwatch.Elapsed);

            while (true)
            {
                foreach (var record in result.Records)
                {
                    if (SalesforceValueReader.TryGetPath(record, idField.ResultName, out var id) && id.GetString() is { } value)
                    {
                        ids.Add((value, keepRecords ? record : default));
                    }
                }

                if (result is not { Done: false, NextRecordsUrl: { Length: > 0 } next })
                {
                    break;
                }

                result = await SalesforceCalls.RunAsync(queryContext.SalesforceClient, async,
                    ct => queryContext.SalesforceClient.GetNextRecordsAsync(next, ct),
                    (sync, ct) => sync.GetNextRecords(next, ct), cancellationToken).ConfigureAwait(false);
            }
        }

        return ids;
    }
}
