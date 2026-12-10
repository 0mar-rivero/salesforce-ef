using System.Diagnostics;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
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

    // On the thread pool, so blocking can't deadlock under a synchronization context.
    public static int Execute(SalesforceQueryContext queryContext, SoqlBulkOperationExpression operation)
        => Task.Run(() => ExecuteAsync(queryContext, operation)).GetAwaiter().GetResult();

    public static async Task<int> ExecuteAsync(SalesforceQueryContext queryContext, SoqlBulkOperationExpression operation)
    {
        var cancellationToken = queryContext.CancellationToken;
        var ids = await QueryIdsAsync(queryContext, operation.IdQuery, cancellationToken).ConfigureAwait(false);

        var objectName = operation.IdQuery.ObjectName;
        var fields = operation.Setters.ToDictionary(
            s => s.Field.Name,
            s => SalesforceDatabase.ToSalesforceValue(
                s.Property,
                SalesforceQuerySqlGenerator.ResolveValue(new SoqlValue(s.Value, null), queryContext.Parameters)));

        var client = queryContext.SalesforceClient;
        var logger = queryContext.CommandLogger;
        var done = 0;

        foreach (var chunk in ids.Chunk(SalesforceClient.MaxCollectionRecords))
        {
            var stopwatch = Stopwatch.StartNew();
            IReadOnlyList<SalesforceRecordResult> results;
            try
            {
                results = operation.Kind == SoqlBulkOperationKind.Delete
                    ? await client.DeleteRecordsAsync(chunk, allOrNone: true, cancellationToken).ConfigureAwait(false)
                    : await client.UpdateRecordsAsync(
                        chunk.Select(id => new SalesforceRecord(objectName, id, fields)).ToList(), allOrNone: true, cancellationToken)
                        .ConfigureAwait(false);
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

    private static DbUpdateException Failure(SoqlBulkOperationExpression operation, string objectName, int done, SalesforceApiException e)
        => new(
            $"{(operation.Kind == SoqlBulkOperationKind.Delete ? "Deleting" : "Updating")} {objectName} records failed: {e.Message}"
            + (done > 0
                ? $" {done} record(s) were already {(operation.Kind == SoqlBulkOperationKind.Delete ? "deleted" : "updated")} by earlier "
                  + $"requests ({SalesforceClient.MaxCollectionRecords} records each) and were not rolled back."
                : " No records were changed."),
            e);

    private static async Task<List<string>> QueryIdsAsync(
        SalesforceQueryContext queryContext, SoqlExpression idQuery, CancellationToken cancellationToken)
    {
        var ids = new List<string>();
        var idField = idQuery.Projection[0];
        var logger = queryContext.CommandLogger;

        foreach (var batch in new SalesforceQuerySqlGenerator().GenerateBatches(idQuery, queryContext.Parameters))
        {
            var stopwatch = Stopwatch.StartNew();
            var result = await queryContext.QueryExecutor.ExecuteAsync(batch, queryContext.Parameters, cancellationToken).ConfigureAwait(false);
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

                result = await queryContext.SalesforceClient.GetNextRecordsAsync(next, cancellationToken).ConfigureAwait(false);
            }
        }

        return ids;
    }
}
