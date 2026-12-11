using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Salesforce.Client;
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
    /// The queries must use the same terms and scope, and different objects (SOSL returns each object once).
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

        // 1. Each query records its SOSL instead of sending it.
        var parts = new List<(string Text, string Find, string Returning, string ObjectName)>();
        foreach (var query in queries)
        {
            batch.BeginCapture();
            try
            {
                await ToListAsync(query, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                var captured = batch.EndCapture();
                if (captured.Count != 1)
                {
                    throw new ArgumentException(
                        $"Each query must be a Search() over one object, e.g. context.Accounts.Search(\"acme*\"); '{query.ElementType.Name}' "
                        + (captured.Count == 0 ? "isn't one." : "runs several searches."), nameof(queries));
                }

                parts.Add(captured[0]);
            }
        }

        if (parts.Select(p => p.Find).Distinct(StringComparer.Ordinal).Count() > 1)
        {
            throw new ArgumentException("The searches must use the same terms and scope, since they run as one FIND.", nameof(queries));
        }

        if (parts.GroupBy(p => p.ObjectName, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } duplicate)
        {
            throw new ArgumentException(
                $"Two searches return '{duplicate.Key}' records; SOSL returns each object once. Combine them into one query.", nameof(queries));
        }

        // 2. One request for every object.
        var sosl = parts[0].Find + " RETURNING " + string.Join(", ", parts.Select(p => p.Returning));
        var result = await context.GetService<ISalesforceClient>().SearchAsync(sosl, cancellationToken).ConfigureAwait(false);

        var byObject = result.Records.ToLookup(
            record => record.TryGetProperty("attributes", out var attributes) && attributes.TryGetProperty("type", out var type) ? type.GetString() : null,
            StringComparer.OrdinalIgnoreCase);

        // 3. Each query materializes its object's records.
        batch.BeginReplay(parts.ToDictionary(
            p => p.Text,
            p =>
            {
                var records = byObject[p.ObjectName].ToList();
                return new SalesforceQueryResult(records.Count, true, null, records);
            },
            StringComparer.Ordinal));
        try
        {
            var lists = new List<IReadOnlyList<object>>();
            foreach (var query in queries)
            {
                lists.Add(await ToListAsync(query, cancellationToken).ConfigureAwait(false));
            }

            return new SalesforceSearchResults(lists, queries.Select(q => q.ElementType).ToList());
        }
        finally
        {
            batch.EndReplay();
        }
    }

    /// <inheritdoc cref="SearchAsync(DbContext, IReadOnlyList{IQueryable}, CancellationToken)" />
    public static Task<SalesforceSearchResults> SearchAsync(this DbContext context, params IQueryable[] queries)
        => SearchAsync(context, (IReadOnlyList<IQueryable>)queries);

    private static async Task<IReadOnlyList<object>> ToListAsync(IQueryable query, CancellationToken cancellationToken)
    {
        if (query.ElementType.IsValueType)
        {
            throw new ArgumentException($"Search results must be entities or other reference types, not '{query.ElementType.Name}'.", nameof(query));
        }

        var list = new List<object>();
        await foreach (var item in ((IAsyncEnumerable<object>)query).WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            list.Add(item);
        }

        return list;
    }
}

/// <summary>The results of <c>context.SearchAsync(...)</c>: one list per query, in order.</summary>
public sealed class SalesforceSearchResults(IReadOnlyList<IReadOnlyList<object>> results, IReadOnlyList<Type> elementTypes)
{
    /// <summary>The results of the query at <paramref name="index"/>.</summary>
    public IReadOnlyList<object> this[int index] => results[index];

    /// <summary>The number of queries.</summary>
    public int Count => results.Count;

    /// <summary>The results of the (first) query whose elements are <typeparamref name="T"/>.</summary>
    public IReadOnlyList<T> Of<T>()
    {
        for (var i = 0; i < results.Count; i++)
        {
            if (elementTypes[i] == typeof(T))
            {
                return results[i].Cast<T>().ToList();
            }
        }

        throw new InvalidOperationException($"None of the searches returns '{typeof(T).Name}'.");
    }
}
