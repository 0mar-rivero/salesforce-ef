using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Salesforce.EntityFrameworkCore.Diagnostics.Internal;
using Salesforce.EntityFrameworkCore.Query.Internal;
using Salesforce.Rest;

namespace Salesforce.EntityFrameworkCore;

/// <summary>Running several queries with one request.</summary>
public static class SalesforceQueryBatchExtensions
{
    /// <summary>
    /// Runs several queries with one Composite API request (one per 25 queries) instead of one request each, e.g.
    /// <c>context.QueryBatchAsync(context.Accounts.Where(a =&gt; a.Id == id), context.Contacts.Where(c =&gt; c.AccountId == id))</c>.
    /// Each query's results are materialized (and tracked) as if it had run on its own; read them with
    /// <see cref="SalesforceQueryResults.Of{T}"/> or by index.
    /// </summary>
    /// <remarks>
    /// Saves round trips (and API calls count once per request) for pages that load several unrelated sets. Results
    /// larger than a page fetch their further pages as usual. Nothing is sent to Salesforce until every query is
    /// translated; a query that fails in Salesforce fails the whole batch. <c>WithBulkApi()</c> queries can't be batched.
    /// </remarks>
    public static async Task<SalesforceQueryResults> QueryBatchAsync(
        this DbContext context, IReadOnlyList<IQueryable> queries, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(queries);
        if (queries.Count == 0)
        {
            return new SalesforceQueryResults([], []);
        }

        var batch = context.GetService<SalesforceSearchBatch>();
        var generator = new SalesforceQuerySqlGenerator();

        // 1. Each query records its requests instead of sending anything. Its own errors (translation, cancellation) propagate.
        var captured = new List<IReadOnlyList<(SoqlBatch Batch, IReadOnlyDictionary<string, object?> Parameters)>>();
        foreach (var query in queries)
        {
            batch.BeginCapture();
            try
            {
                await SalesforceSearchExtensions.ToListAsync(query, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                captured.Add(batch.EndCapture());
            }
        }

        // 2. Composite requests of up to 25 queries.
        var all = captured.SelectMany((c, query) => c.Select(b => (Query: query, b.Batch))).ToList();
        var client = context.GetService<ISalesforceClient>();
        var logger = context.GetService<IDiagnosticsLogger<DbLoggerCategory.Database.Command>>();
        var results = new Dictionary<int, Dictionary<string, Queue<SalesforceQueryResult>>>();
        for (var start = 0; start < all.Count; start += SalesforceClient.MaxCompositeSubrequests)
        {
            var chunk = all.Skip(start).Take(SalesforceClient.MaxCompositeSubrequests).ToList();
            var subrequests = chunk.Select((b, i) => new SalesforceCompositeSubrequest(
                "GET",
                (b.Batch.Query.IsSearch ? "search" : b.Batch.Query.IncludeDeleted ? "queryAll" : "query") + "?q=" + Uri.EscapeDataString(b.Batch.Text),
                "q" + i)).ToList();

            var stopwatch = Stopwatch.StartNew();
            var responses = await client.ExecuteCompositeAsync(subrequests, allOrNone: false, cancellationToken).ConfigureAwait(false);
            for (var i = 0; i < chunk.Count; i++)
            {
                logger.ExecutedQuery(
                    "(Composite) " + (logger.ShouldLogSensitiveData() ? chunk[i].Batch.Text : generator.Generate(chunk[i].Batch.Query)),
                    stopwatch.Elapsed);

                var response = responses.FirstOrDefault(r => r.ReferenceId == "q" + i)
                               ?? throw new InvalidOperationException($"The Composite response has no result for query {chunk[i].Query + 1}.");
                if (!response.IsSuccess)
                {
                    throw new SalesforceApiException((System.Net.HttpStatusCode)response.HttpStatusCode, response.Errors, response.Body.GetRawText());
                }

                var result = ToQueryResult(response.Body, chunk[i].Batch.Query.IsSearch);
                if (!results.TryGetValue(chunk[i].Query, out var byText))
                {
                    results[chunk[i].Query] = byText = new Dictionary<string, Queue<SalesforceQueryResult>>(StringComparer.Ordinal);
                }

                if (!byText.TryGetValue(chunk[i].Batch.Text, out var queue))
                {
                    byText[chunk[i].Batch.Text] = queue = new Queue<SalesforceQueryResult>();
                }

                queue.Enqueue(result);
            }
        }

        // 3. Each query materializes its results.
        var lists = new List<IReadOnlyList<object>>();
        for (var i = 0; i < queries.Count; i++)
        {
            batch.BeginQueryReplay(results.GetValueOrDefault(i) ?? []);
            try
            {
                lists.Add(await SalesforceSearchExtensions.ToListAsync(queries[i], cancellationToken).ConfigureAwait(false));
            }
            finally
            {
                batch.EndQueryReplay();
            }
        }

        return new SalesforceQueryResults(lists, queries.Select(q => q.ElementType).ToList());
    }

    /// <inheritdoc cref="QueryBatchAsync(DbContext, IReadOnlyList{IQueryable}, CancellationToken)" />
    public static Task<SalesforceQueryResults> QueryBatchAsync(this DbContext context, params IQueryable[] queries)
        => QueryBatchAsync(context, (IReadOnlyList<IQueryable>)queries);

    /// <inheritdoc cref="QueryBatchAsync(DbContext, IReadOnlyList{IQueryable}, CancellationToken)" />
    public static Task<SalesforceQueryResults> QueryBatchAsync(this DbContext context, CancellationToken cancellationToken, params IQueryable[] queries)
        => QueryBatchAsync(context, (IReadOnlyList<IQueryable>)queries, cancellationToken);

    /// <summary>A query result, or a search result (<c>{"searchRecords": [...]}</c>) as one.</summary>
    private static SalesforceQueryResult ToQueryResult(JsonElement body, bool search)
    {
        if (!search)
        {
            return body.Deserialize<SalesforceQueryResult>()
                   ?? throw new InvalidOperationException("Received an empty query result in the Composite response.");
        }

        var records = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("searchRecords", out var found)
            ? found.EnumerateArray().Select(r => r.Clone()).ToList()
            : [];
        return new SalesforceQueryResult(records.Count, true, null, records);
    }
}

/// <summary>The results of several queries run together: one list per query, in order.</summary>
public class SalesforceQueryResults(IReadOnlyList<IReadOnlyList<object>> results, IReadOnlyList<Type> elementTypes)
{
    /// <summary>The results of the query at <paramref name="index"/>.</summary>
    public IReadOnlyList<object> this[int index] => results[index];

    /// <summary>The number of queries.</summary>
    public int Count => results.Count;

    /// <summary>
    /// The results of the query whose elements are <typeparamref name="T"/> (or, if none, the first whose elements are
    /// assignable to it, e.g. a base type of a record type hierarchy).
    /// </summary>
    public IReadOnlyList<T> Of<T>()
    {
        var index = elementTypes.ToList().IndexOf(typeof(T));
        if (index < 0)
        {
            index = elementTypes.ToList().FindIndex(t => typeof(T).IsAssignableFrom(t));
        }

        return index >= 0
            ? results[index].Cast<T>().ToList()
            : throw new InvalidOperationException($"None of the queries returns '{typeof(T).Name}'.");
    }
}
