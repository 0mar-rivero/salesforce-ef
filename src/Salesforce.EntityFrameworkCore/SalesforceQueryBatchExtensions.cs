using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Salesforce.EntityFrameworkCore.Diagnostics.Internal;
using Salesforce.EntityFrameworkCore.Query.Internal;

namespace Salesforce.EntityFrameworkCore;

/// <summary>Running several queries with one request.</summary>
public static class SalesforceQueryBatchExtensions
{
    /// <summary>
    /// Runs several queries with one Composite API request (one per 5 queries, Salesforce's limit) instead of one request each, e.g.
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

        // 2. Composite requests (of up to 5 queries each, Salesforce's limit).
        var all = captured.SelectMany(c => c).ToList();
        var stopwatch = Stopwatch.StartNew();
        var allResults = all.Count == 0
            ? []
            : await context.GetService<ISalesforceQueryExecutor>().ExecuteBatchAsync(all, cancellationToken).ConfigureAwait(false);
        var logger = context.GetService<IDiagnosticsLogger<DbLoggerCategory.Database.Command>>();
        foreach (var (query, _) in all)
        {
            logger.ExecutedQuery(
                $"(batch of {all.Count}) " + (logger.ShouldLogSensitiveData() ? query.Text : generator.Generate(query.Query)),
                stopwatch.Elapsed);
        }

        // 3. Each query materializes its results, handed out in the order it captured them.
        var lists = new List<IReadOnlyList<object>>();
        var next = 0;
        for (var i = 0; i < queries.Count; i++)
        {
            batch.BeginQueryReplay(allResults.Skip(next).Take(captured[i].Count));
            next += captured[i].Count;
            bool complete;
            try
            {
                lists.Add(await SalesforceSearchExtensions.ToListAsync(queries[i], cancellationToken).ConfigureAwait(false));
            }
            finally
            {
                complete = batch.EndQueryReplay();
            }

            if (!complete)
            {
                throw new InvalidOperationException(
                    $"The query of '{queries[i].ElementType.Name}' sent fewer requests than when it was prepared (its parameters changed between the runs).");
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
