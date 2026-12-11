using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Salesforce.Bulk;
using Salesforce.Rest;
using Salesforce.EntityFrameworkCore.Diagnostics.Internal;
using Salesforce.EntityFrameworkCore.Query.Expressions;
using Salesforce.EntityFrameworkCore.Query.Internal;

namespace Salesforce.EntityFrameworkCore;

/// <summary>Searching several objects with one SOSL request.</summary>
public static class SalesforceSearchExtensions
{
    /// <summary>
    /// Runs several <c>Search</c> queries with the same terms as one SOSL request, e.g.
    /// <c>context.SearchAsync(context.Accounts.Search("acme*").Take(10), context.Contacts.Search("acme*"))</c> sends
    /// <c>FIND {acme*} IN ALL FIELDS RETURNING Account(... LIMIT 10), Contact(...)</c>. Each query's results are
    /// materialized (and tracked) as if it had run on its own.
    /// </summary>
    /// <remarks>
    /// The queries must use the same terms and scope, and different objects (SOSL returns each object once). Nothing is
    /// sent to Salesforce until all of them are checked.
    /// </remarks>
    public static async Task<SalesforceSearchResults> SearchAsync(
        this DbContext context, IReadOnlyList<IQueryable> queries, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(queries);
        if (queries.Count == 0)
        {
            return new SalesforceSearchResults([], []);
        }

        var batch = context.GetService<SalesforceSearchBatch>();
        var generator = new SalesforceQuerySqlGenerator();

        // 1. Each query records its SOSL instead of sending anything. Its own errors (translation, cancellation) propagate.
        var parts = new List<(string Find, string Returning, string LoggedFind, string LoggedReturning, SoqlExpression Query)>();
        foreach (var query in queries)
        {
            IReadOnlyList<(SoqlBatch Batch, IReadOnlyDictionary<string, object?> Parameters)> captured;
            batch.BeginCapture();
            try
            {
                await ToListAsync(query, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                captured = batch.EndCapture();
            }

            if (captured is not [{ Batch.Query.IsSearch: true } search])
            {
                throw new ArgumentException(
                    $"Each query must be a Search() over one object, e.g. context.Accounts.Search(\"acme*\"); the query of "
                    + $"'{query.ElementType.Name}' isn't.", nameof(queries));
            }

            var (find, returning) = generator.GenerateSearchParts(search.Batch.Query, search.Parameters);
            var (loggedFind, loggedReturning) = generator.GenerateSearchParts(search.Batch.Query, null);
            parts.Add((find, returning, loggedFind, loggedReturning, search.Batch.Query));
        }

        if (parts.Select(p => p.Find).Distinct(StringComparer.Ordinal).Count() > 1)
        {
            throw new ArgumentException("The searches must use the same terms and scope, since they run as one FIND.", nameof(queries));
        }

        if (parts.GroupBy(p => p.Query.ObjectName, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } duplicate)
        {
            throw new ArgumentException(
                $"Two searches return '{duplicate.Key}' records; SOSL returns each object once. Combine them into one query.", nameof(queries));
        }

        // 2. One request for every object.
        var options = SalesforceQuerySqlGenerator.SearchOptions(parts.Select(p => p.Query));
        var sosl = parts[0].Find + " RETURNING " + string.Join(", ", parts.Select(p => p.Returning)) + options;
        if (Uri.EscapeDataString(sosl).Length > SalesforceQuerySqlGenerator.MaxEncodedQueryLength)
        {
            throw new InvalidOperationException(
                $"The search over {parts.Count} objects is too long for one Salesforce request. Select fewer fields, or run the searches separately.");
        }

        var stopwatch = Stopwatch.StartNew();
        var result = await context.GetService<ISalesforceQueryExecutor>()
            .ExecuteAsync(new SoqlBatch(sosl, parts[0].Query), new Dictionary<string, object?>(), cancellationToken).ConfigureAwait(false);
        var logger = context.GetService<IDiagnosticsLogger<DbLoggerCategory.Database.Command>>();
        logger.ExecutedQuery(
            logger.ShouldLogSensitiveData() ? sosl : parts[0].LoggedFind + " RETURNING " + string.Join(", ", parts.Select(p => p.LoggedReturning)) + options,
            stopwatch.Elapsed);

        var byObject = result.Records.ToLookup(
            record => record.TryGetProperty("attributes", out var attributes) && attributes.TryGetProperty("type", out var type) ? type.GetString() : null,
            StringComparer.OrdinalIgnoreCase);

        // 3. Each query materializes its object's records, in order.
        var lists = new List<IReadOnlyList<object>>();
        for (var i = 0; i < queries.Count; i++)
        {
            var records = byObject[parts[i].Query.ObjectName].ToList();
            batch.BeginReplay(new SalesforceQueryResult(records.Count, true, null, records));
            try
            {
                lists.Add(await ToListAsync(queries[i], cancellationToken).ConfigureAwait(false));
            }
            finally
            {
                batch.EndReplay();
            }
        }

        return new SalesforceSearchResults(lists, queries.Select(q => q.ElementType).ToList());
    }

    /// <inheritdoc cref="SearchAsync(DbContext, IReadOnlyList{IQueryable}, CancellationToken)" />
    public static Task<SalesforceSearchResults> SearchAsync(this DbContext context, params IQueryable[] queries)
        => SearchAsync(context, (IReadOnlyList<IQueryable>)queries);

    /// <inheritdoc cref="SearchAsync(DbContext, IReadOnlyList{IQueryable}, CancellationToken)" />
    public static Task<SalesforceSearchResults> SearchAsync(this DbContext context, CancellationToken cancellationToken, params IQueryable[] queries)
        => SearchAsync(context, (IReadOnlyList<IQueryable>)queries, cancellationToken);

    internal static async Task<IReadOnlyList<object>> ToListAsync(IQueryable query, CancellationToken cancellationToken)
    {
        if (query.ElementType.IsValueType || query is not IAsyncEnumerable<object> enumerable)
        {
            throw new ArgumentException(
                $"Query results must be entities or other reference types from an EF Core query, not '{query.ElementType.Name}'.", nameof(query));
        }

        var list = new List<object>();
        await foreach (var item in enumerable.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            list.Add(item);
        }

        return list;
    }
}

/// <summary>The results of <c>context.SearchAsync(...)</c>: one list per query, in order.</summary>
public sealed class SalesforceSearchResults(IReadOnlyList<IReadOnlyList<object>> results, IReadOnlyList<Type> elementTypes)
    : SalesforceQueryResults(results, elementTypes);
