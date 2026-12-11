using System.Diagnostics;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Salesforce.Client;
using Salesforce.EntityFrameworkCore.Diagnostics.Internal;
using Salesforce.EntityFrameworkCore.Query.Expressions;
using Salesforce.EntityFrameworkCore.Storage.Internal;

namespace Salesforce.EntityFrameworkCore.Query.Internal;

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
        var ids = await QueryIdsAsync(queryContext, operation.IdQuery, async, cancellationToken).ConfigureAwait(false);

        var objectName = operation.IdQuery.ObjectName;
        var fields = operation.Setters.ToDictionary(
            s => s.Field.Name,
            s => SalesforceDatabase.ToSalesforceValue(
                s.Property,
                SalesforceQuerySqlGenerator.ResolveValue(new SoqlValue(s.Value, null), queryContext.Parameters)));

        var client = queryContext.SalesforceClient;
        var logger = queryContext.CommandLogger;

        // WithBulkApi(), or more records than UseBulkApi's threshold: Bulk API 2.0 jobs.
        var extension = queryContext.Context.GetService<IDbContextOptions>().FindExtension<Infrastructure.Internal.SalesforceOptionsExtension>();
        if (ids.Count > 0 && (operation.UseBulkApi || extension?.BulkApiThreshold is { } threshold && ids.Count >= threshold))
        {
            return await RunBulkJobAsync(queryContext, operation, objectName, ids, fields, extension?.BulkOptions, async, cancellationToken)
                .ConfigureAwait(false);
        }

        var done = 0;

        foreach (var chunk in ids.Chunk(SalesforceClient.MaxCollectionRecords))
        {
            var stopwatch = Stopwatch.StartNew();
            IReadOnlyList<SalesforceRecordResult> results;
            try
            {
                var records = chunk.Select(id => new SalesforceRecord(objectName, id, fields)).ToList();
                results = operation.Kind == SoqlBulkOperationKind.Delete
                    ? await SalesforceCalls.RunAsync(client, async,
                        ct => client.DeleteRecordsAsync(chunk, allOrNone: true, ct),
                        (sync, ct) => sync.DeleteRecords(chunk, allOrNone: true, ct), cancellationToken).ConfigureAwait(false)
                    : await SalesforceCalls.RunAsync(client, async,
                        ct => client.UpdateRecordsAsync(records, allOrNone: true, ct),
                        (sync, ct) => sync.UpdateRecords(records, allOrNone: true, ct), cancellationToken).ConfigureAwait(false);
            }
            catch (SalesforceApiException e)
            {
                throw Failure(operation, objectName, done, e);
            }

            var verb = operation.Kind == SoqlBulkOperationKind.Delete ? "DELETE" : "UPDATE";
            logger.ExecutedSave(
                [operation.Kind == SoqlBulkOperationKind.Delete
                    ? $"{verb} {objectName} ({chunk.Length} records)"
                    : $"{verb} {objectName} ({chunk.Length} records: {string.Join(", ", fields.Keys)})"],
                stopwatch.Elapsed);

            // With allOrNone, the other records report ALL_OR_NONE_OPERATION_ROLLED_BACK; the cause is the one that didn't.
            if ((results.FirstOrDefault(r => !r.Success && !r.WasRolledBack) ?? results.FirstOrDefault(r => !r.Success)) is { } failed)
            {
                throw Failure(operation, objectName, done, new SalesforceApiException(System.Net.HttpStatusCode.BadRequest, failed.Errors, null));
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
        IReadOnlyDictionary<string, object?> fields,
        SalesforceBulkOptions? options,
        bool async,
        CancellationToken cancellationToken)
    {
        if (queryContext.SalesforceClient is not ISalesforceBulkClient bulk)
        {
            throw new NotSupportedException(
                $"The Salesforce client ({queryContext.SalesforceClient.GetType().Name}) doesn't implement ISalesforceBulkClient, which the Bulk API needs.");
        }

        var isDelete = operation.Kind == SoqlBulkOperationKind.Delete;
        var records = ids
            .Select(id => (IReadOnlyDictionary<string, object?>)(isDelete
                ? new Dictionary<string, object?> { ["Id"] = id }
                : new Dictionary<string, object?>(fields) { ["Id"] = id }))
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
        catch (Exception e) when (e is SalesforceBulkException or SalesforceApiException or TimeoutException or InvalidOperationException)
        {
            var partial = (e as SalesforceBulkException)?.PartialResult;
            throw new DbUpdateException(
                $"{(isDelete ? "Deleting" : "Updating")} {objectName} records with the Bulk API failed: {e.Message}"
                + (partial is { Successful.Count: > 0 }
                    ? $" {partial.Successful.Count} records were already {(isDelete ? "deleted" : "updated")} and weren't undone."
                    : ""),
                e);
        }

        var verb = isDelete ? "DELETE" : "UPDATE";
        queryContext.CommandLogger.ExecutedSave(
            [$"{verb} {objectName} ({records.Count} records, Bulk API job {string.Join(", ", result.JobIds)}"
             + (isDelete ? ")" : $": {string.Join(", ", fields.Keys)})")],
            stopwatch.Elapsed);

        if (result.Failed.Count > 0 || result.Unprocessed > 0)
        {
            var errors = result.Failed.Select(f => f.Error).Where(e => e != null).Distinct().Take(3);
            throw new DbUpdateException(
                $"{(isDelete ? "Deleting" : "Updating")} {objectName} records with the Bulk API failed for {result.Failed.Count + result.Unprocessed} "
                + $"of {records.Count} records: {string.Join("; ", errors)}. The other {result.Successful.Count} were "
                + $"{(isDelete ? "deleted" : "updated")}: Bulk API jobs aren't atomic. See job {string.Join(", ", result.JobIds)} in Setup > Bulk Data Load Jobs.");
        }

        return result.Successful.Count;
    }

    private static DbUpdateException Failure(SoqlBulkOperationExpression operation, string objectName, int done, SalesforceApiException e)
        => new(
            $"{(operation.Kind == SoqlBulkOperationKind.Delete ? "Deleting" : "Updating")} {objectName} records failed: {e.Message}"
            + (done > 0
                ? $" {done} record(s) were already {(operation.Kind == SoqlBulkOperationKind.Delete ? "deleted" : "updated")} by earlier "
                  + $"requests ({SalesforceClient.MaxCollectionRecords} records each) and were not rolled back."
                : " No records were changed."),
            e);

    private static async Task<List<string>> QueryIdsAsync(
        SalesforceQueryContext queryContext, SoqlExpression idQuery, bool async, CancellationToken cancellationToken)
    {
        var ids = new List<string>();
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
                        ids.Add(value);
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
