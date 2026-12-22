using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;
using Sussman.EntityFrameworkCore.Salesforce.Query.Expressions.Internal;
using Sussman.Salesforce;

namespace Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

/// <summary>A SOQL query to run: the generated text and the query it was generated from.</summary>
public sealed record SoqlBatch(string Text, SoqlExpression Query);

/// <summary>
/// Runs one batch of a query. The default implementation sends the text to Salesforce; tests can replace it to
/// evaluate <see cref="SoqlBatch.Query"/> against in-memory data.
/// </summary>
public interface ISalesforceQueryExecutor
{
    Task<SalesforceQueryResult> ExecuteAsync(
        SoqlBatch batch,
        IReadOnlyDictionary<string, object?> parameterValues,
        CancellationToken cancellationToken);

    /// <summary>Runs one batch for a synchronous EF Core call. By default, runs <see cref="ExecuteAsync"/> on the thread pool.</summary>
    SalesforceQueryResult Execute(
        SoqlBatch batch,
        IReadOnlyDictionary<string, object?> parameterValues,
        CancellationToken cancellationToken)
        => Task.Run(() => ExecuteAsync(batch, parameterValues, cancellationToken), cancellationToken).GetAwaiter().GetResult();

    /// <summary>
    /// Runs several batches together (<c>context.QueryBatchAsync</c>), returning their results in order. By default,
    /// runs each with <see cref="ExecuteAsync"/>.
    /// </summary>
    async Task<IReadOnlyList<SalesforceQueryResult>> ExecuteBatchAsync(
        IReadOnlyList<(SoqlBatch Batch, IReadOnlyDictionary<string, object?> Parameters)> batches,
        CancellationToken cancellationToken)
    {
        var results = new List<SalesforceQueryResult>(batches.Count);
        foreach (var (batch, parameters) in batches)
        {
            results.Add(await ExecuteAsync(batch, parameters, cancellationToken).ConfigureAwait(false));
        }

        return results;
    }

    /// <summary>
    /// Runs several batches together for a synchronous EF Core call, returning their results in order. By default, runs
    /// each with <see cref="Execute"/>.
    /// </summary>
    IReadOnlyList<SalesforceQueryResult> ExecuteBatch(
        IReadOnlyList<(SoqlBatch Batch, IReadOnlyDictionary<string, object?> Parameters)> batches,
        CancellationToken cancellationToken)
        => batches.Select(b => Execute(b.Batch, b.Parameters, cancellationToken)).ToList();
}

public class SalesforceQueryExecutor(ISalesforceClient client) : ISalesforceQueryExecutor
{
    // A field or object the org doesn't have: the error says how to find the mapping mistake.
    private static async Task<T> WithMismatchHint<T>(Func<Task<T>> query)
    {
        try
        {
            return await query().ConfigureAwait(false);
        }
        catch (SalesforceApiException e) when (Diagnostics.Internal.SalesforceModelMismatch.HasHint(e.Errors))
        {
            throw Diagnostics.Internal.SalesforceModelMismatch.WithHint(e);
        }
    }

    /// <summary>The Composite API's limit on query (and queryAll) subrequests per request.</summary>
    public const int MaxCompositeQueries = 5;

    /// <summary>Composite requests of up to <see cref="MaxCompositeQueries"/> GET subrequests.</summary>
    public Task<IReadOnlyList<SalesforceQueryResult>> ExecuteBatchAsync(
        IReadOnlyList<(SoqlBatch Batch, IReadOnlyDictionary<string, object?> Parameters)> batches,
        CancellationToken cancellationToken)
        => ExecuteBatchCoreAsync(batches, async: true, cancellationToken);

    /// <inheritdoc cref="ExecuteBatchAsync" />
    public IReadOnlyList<SalesforceQueryResult> ExecuteBatch(
        IReadOnlyList<(SoqlBatch Batch, IReadOnlyDictionary<string, object?> Parameters)> batches,
        CancellationToken cancellationToken)
        => ExecuteBatchCoreAsync(batches, async: false, cancellationToken).GetAwaiter().GetResult();

    // Completes synchronously when async is false (see SalesforceCalls).
    private async Task<IReadOnlyList<SalesforceQueryResult>> ExecuteBatchCoreAsync(
        IReadOnlyList<(SoqlBatch Batch, IReadOnlyDictionary<string, object?> Parameters)> batches,
        bool async,
        CancellationToken cancellationToken)
    {
        var results = new List<SalesforceQueryResult>(batches.Count);
        for (var start = 0; start < batches.Count; start += MaxCompositeQueries)
        {
            var chunk = batches.Skip(start).Take(MaxCompositeQueries).Select(b => b.Batch).ToList();
            var subrequests = chunk.Select((b, i) => Subrequest(b, "q" + i)).ToList();

            var responses = await WithMismatchHint(() => Storage.Internal.SalesforceCalls.RunAsync(
                client,
                async,
                ct => client.ExecuteCompositeAsync(subrequests, allOrNone: false, ct),
                (sync, ct) => sync.ExecuteComposite(subrequests, allOrNone: false, ct),
                cancellationToken)).ConfigureAwait(false);
            for (var i = 0; i < chunk.Count; i++)
            {
                var response = responses.FirstOrDefault(r => r.ReferenceId == "q" + i)
                               ?? throw new SalesforceException($"The Composite response has no result for query {start + i + 1}.");

                // A transient failure of one query, which the pipeline can't see in the response: sent on its own, with
                // the retries and timeouts of any query.
                if (IsTransient(response))
                {
                    var (batch, parameters) = batches[start + i];
                    results.Add(async
                        ? await ExecuteAsync(batch, parameters, cancellationToken).ConfigureAwait(false)
                        : Execute(batch, parameters, cancellationToken));
                    continue;
                }

                results.Add(ReadResult(response, chunk[i]));
            }
        }

        return results;
    }

    private static SalesforceCompositeSubrequest Subrequest(SoqlBatch batch, string referenceId)
        => new(
            "GET",
            (batch.Query.IsSearch ? "search" : batch.Query.IncludeDeleted ? "queryAll" : "query") + "?q=" + Uri.EscapeDataString(batch.Text),
            referenceId);

    private static bool IsTransient(SalesforceCompositeSubresponse response) => response.HttpStatusCode is 408 or 429 or >= 500;

    private static SalesforceQueryResult ReadResult(SalesforceCompositeSubresponse response, SoqlBatch batch)
        => response.IsSuccess
            ? ToQueryResult(response.Body, batch.Query.IsSearch)
            : throw Diagnostics.Internal.SalesforceModelMismatch.WithHint(
                new SalesforceApiException((System.Net.HttpStatusCode)response.HttpStatusCode, response.Errors, response.Body.GetRawText()));

    /// <summary>
    /// Whether a query is too long for a URL (a record with several included collections of wide objects, an ordered query
    /// with a long Contains list): it's sent as the only operation of a Composite request, whose body holds it.
    /// </summary>
    private static bool NeedsBody(SoqlBatch batch) => !batch.Query.IsSearch && SalesforceQuerySqlGenerator.ExceedsUrl(batch.Text);

    // The pipeline retries the request, which only queries; not a transient failure of the query inside the response, which
    // it can't see: that's sent once more. Completes synchronously when async is false (see SalesforceCalls).
    private async Task<SalesforceQueryResult> ExecuteInBodyAsync(SoqlBatch batch, bool async, CancellationToken cancellationToken)
    {
        SalesforceCompositeSubrequest[] subrequests = [Subrequest(batch, "q0")];
        for (var retry = false;; retry = true)
        {
            var responses = await Storage.Internal.SalesforceCalls.RunAsync(
                client,
                async,
                ct => client.ExecuteCompositeAsync(subrequests, allOrNone: false, ct),
                (sync, ct) => sync.ExecuteComposite(subrequests, allOrNone: false, ct),
                cancellationToken).ConfigureAwait(false);
            var response = responses.FirstOrDefault(r => r.ReferenceId == "q0")
                           ?? throw new SalesforceException("The Composite response has no result for the query.");
            if (retry || !IsTransient(response))
            {
                return ReadResult(response, batch);
            }
        }
    }

    /// <summary>A query result, or a search result (<c>{"searchRecords": [...]}</c>) as one.</summary>
    private static SalesforceQueryResult ToQueryResult(System.Text.Json.JsonElement body, bool search)
    {
        if (!search)
        {
            try
            {
                return System.Text.Json.JsonSerializer.Deserialize<SalesforceQueryResult>(body)
                       ?? throw new SalesforceException("Received an empty query result in the Composite response.");
            }
            catch (System.Text.Json.JsonException e)
            {
                throw new SalesforceException($"A query result in the Composite response couldn't be read: {e.Message}", e);
            }
        }

        if (body.ValueKind != System.Text.Json.JsonValueKind.Object || !body.TryGetProperty("searchRecords", out var found)
            || found.ValueKind != System.Text.Json.JsonValueKind.Array)
        {
            throw new SalesforceException("Received a search result without searchRecords in the Composite response.");
        }

        var records = found.EnumerateArray().Select(r => r.Clone()).ToList();
        return new SalesforceQueryResult(records.Count, true, null, records);
    }

    public Task<SalesforceQueryResult> ExecuteAsync(
        SoqlBatch batch,
        IReadOnlyDictionary<string, object?> parameterValues,
        CancellationToken cancellationToken)
        => WithMismatchHint(() => NeedsBody(batch) ? ExecuteInBodyAsync(batch, async: true, cancellationToken) : SendAsync(batch, cancellationToken));

    private Task<SalesforceQueryResult> SendAsync(SoqlBatch batch, CancellationToken cancellationToken)
        => batch.Query.IsSearch
            ? client.SearchAsync(batch.Text, cancellationToken)
            : batch.Query.IncludeDeleted
                ? client.ExecuteSoqlIncludingDeletedAsync(batch.Text, cancellationToken)
                : client.ExecuteSoqlAsync(batch.Text, cancellationToken);

    public SalesforceQueryResult Execute(
        SoqlBatch batch,
        IReadOnlyDictionary<string, object?> parameterValues,
        CancellationToken cancellationToken)
    {
        if (client is not ISalesforceSyncClient { SupportsSynchronousIO: true } sync)
        {
            return Task.Run(() => ExecuteAsync(batch, parameterValues, cancellationToken), cancellationToken).GetAwaiter().GetResult();
        }

        try
        {
            if (NeedsBody(batch))
            {
                return ExecuteInBodyAsync(batch, async: false, cancellationToken).GetAwaiter().GetResult();
            }

            return batch.Query.IsSearch
                ? sync.Search(batch.Text, cancellationToken)
                : batch.Query.IncludeDeleted
                    ? sync.ExecuteSoqlIncludingDeleted(batch.Text, cancellationToken)
                    : sync.ExecuteSoql(batch.Text, cancellationToken);
        }
        catch (SalesforceApiException e) when (Diagnostics.Internal.SalesforceModelMismatch.HasHint(e.Errors))
        {
            throw Diagnostics.Internal.SalesforceModelMismatch.WithHint(e);
        }
    }
}
