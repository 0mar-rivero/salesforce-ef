using System.Collections;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Storage;
using Sussman.EntityFrameworkCore.Salesforce.Query.Expressions.Internal;

namespace Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

/// <summary>
/// <c>Count</c>, <c>LongCount</c>, <c>Any</c> or <c>All</c> after <c>Skip</c>/<c>Take</c>: SOQL's <c>COUNT()</c> counts
/// every matching row whatever the <c>LIMIT</c> and <c>OFFSET</c>, so the page's rows are read (their Ids) and counted
/// here. With a condition, it's counted by Salesforce over the page's Ids
/// (<c>SELECT COUNT() ... WHERE condition AND Id IN (...)</c>), so that it has SOQL's semantics, as in any filter. A page
/// of distinct values or groups has no Ids: its rows are tested on the client, by a condition evaluated as Salesforce
/// does (<see cref="SoqlClientOperation.ClientFilter"/>). The page is SOQL's, or one taken on the client after a filter or
/// ordering by the children's aggregates (<see cref="SalesforceChildAggregateRowsEnumerable{T}"/>).
/// </summary>
public sealed class SalesforcePageCountEnumerable<TRows, TRow, TResult>(
    SalesforceQueryContext queryContext,
    TRows rows,
    SoqlClientOperation operation,
    bool threadSafetyChecksEnabled)
    : IEnumerable<TResult>, IAsyncEnumerable<TResult>, IQueryingEnumerable
    where TRows : IEnumerable<TRow>, IAsyncEnumerable<TRow>, IQueryingEnumerable
{
    public IEnumerator<TResult> GetEnumerator()
    {
        yield return CountAsync(async: false, CancellationToken.None).GetAwaiter().GetResult();
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public async IAsyncEnumerator<TResult> GetAsyncEnumerator(CancellationToken cancellationToken = default)
    {
        yield return await CountAsync(async: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The page's query, and with a condition the count of the page's rows that match it, run for the page's Ids.</summary>
    public string ToQueryString()
        => operation.CountQuery == null
            ? rows.ToQueryString()
            : rows.ToQueryString() + Environment.NewLine
              + new SalesforceQuerySqlGenerator().Generate(operation.CountQuery.WithPredicate(new SoqlInLiterals(operation.IdField!, [":pageIds"])));

    private async ValueTask<TResult> CountAsync(bool async, CancellationToken cancellationToken)
    {
        var ids = operation.CountQuery == null ? null : new List<string>();
        var values = operation.ClientFilter == null ? null : new List<ValueBuffer>();
        var count = 0;
        var enumerator = async ? rows.GetAsyncEnumerator(cancellationToken) : null;
        using var syncEnumerator = async ? null : rows.GetEnumerator();
        try
        {
            while (async ? await enumerator!.MoveNextAsync().ConfigureAwait(false) : syncEnumerator!.MoveNext())
            {
                count++;
                if (ids != null)
                {
                    ids.Add((string)(object)(async ? enumerator!.Current : syncEnumerator!.Current)!);
                }
                else if (values != null)
                {
                    values.Add((ValueBuffer)(object)(async ? enumerator!.Current : syncEnumerator!.Current)!);
                }
                else if (operation.Kind == SoqlClientOperationKind.Any)
                {
                    // One row is enough.
                    break;
                }
            }
        }
        finally
        {
            if (enumerator != null)
            {
                await enumerator.DisposeAsync().ConfigureAwait(false);
            }
        }

        if (values != null)
        {
            // A page of distinct values or groups, which has no Ids: its rows that match, as Salesforce evaluates the condition.
            count = operation.ClientFilter!.Filter(values, queryContext.Parameters)!.Count;
        }
        else if (ids is { Count: > 0 })
        {
            var idField = operation.IdField!;
            var counted = operation.CountQuery!.WithPredicate(
                new SoqlIn(idField, ids.Select(id => new SoqlValue(Expression.Constant(id), idField.Property)).ToList()));
            var counts = new SalesforceQueryingEnumerable<int>(
                queryContext, counted, static (_, valueBuffer) => Convert.ToInt32(valueBuffer[0]), false, threadSafetyChecksEnabled)
            {
                // All counts the rows that don't match: one decides it, as one that matches decides Any.
                StopsAtFirstMatch = operation.Kind is SoqlClientOperationKind.Any or SoqlClientOperationKind.All
            };
            if (async)
            {
                await using var countEnumerator = counts.GetAsyncEnumerator(cancellationToken);
                count = await countEnumerator.MoveNextAsync().ConfigureAwait(false) ? countEnumerator.Current : 0;
            }
            else
            {
                using var countEnumerator = counts.GetEnumerator();
                count = countEnumerator.MoveNext() ? countEnumerator.Current : 0;
            }
        }
        else if (ids != null)
        {
            count = 0;
        }

        object result = operation.Kind switch
        {
            SoqlClientOperationKind.Count => count,
            SoqlClientOperationKind.LongCount => (long)count,
            SoqlClientOperationKind.Any => count > 0,
            SoqlClientOperationKind.All => count == 0,
            _ => throw new InvalidOperationException($"Unexpected client operation {operation.Kind}.")
        };

        return (TResult)result;
    }
}

/// <summary>
/// A final <c>GroupBy</c> (<c>context.Accounts.GroupBy(a =&gt; a.Industry).ToList()</c>): SOQL returns no groups of
/// records, so the rows are read and grouped here, in the order their keys first appear, as LINQ groups them. Rows are
/// in a group when their key's values are equal (the fields, and an entity's key), as EF Core's relational providers
/// compare keys, whether or not the key's type defines equality; text ignoring case, as Salesforce's GROUP BY groups it.
/// </summary>
public sealed class SalesforceGroupingEnumerable<TKey, TElement>(SalesforceQueryingEnumerable<SalesforceGroupRow<TKey, TElement>> rows)
    : IEnumerable<IGrouping<TKey, TElement>>, IAsyncEnumerable<IGrouping<TKey, TElement>>, IQueryingEnumerable
{
    public IEnumerator<IGrouping<TKey, TElement>> GetEnumerator() => Group(rows).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public async IAsyncEnumerator<IGrouping<TKey, TElement>> GetAsyncEnumerator(CancellationToken cancellationToken = default)
    {
        var read = new List<SalesforceGroupRow<TKey, TElement>>();
        await foreach (var row in rows.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            read.Add(row);
        }

        foreach (var group in Group(read))
        {
            yield return group;
        }
    }

    public string ToQueryString() => rows.ToQueryString();

    private static List<IGrouping<TKey, TElement>> Group(IEnumerable<SalesforceGroupRow<TKey, TElement>> rows)
    {
        var groups = new List<IGrouping<TKey, TElement>>();
        var byKey = new Dictionary<object?[], Grouping>(KeyValuesComparer.Instance);
        foreach (var row in rows)
        {
            if (!byKey.TryGetValue(row.KeyValues, out var group))
            {
                byKey[row.KeyValues] = group = new Grouping(row.Key);
                groups.Add(group);
            }

            group.Add(row.Element);
        }

        return groups;
    }

    private sealed class Grouping(TKey key) : List<TElement>, IGrouping<TKey, TElement>
    {
        public TKey Key { get; } = key;
    }

    private sealed class KeyValuesComparer : IEqualityComparer<object?[]>
    {
        public static readonly KeyValuesComparer Instance = new();

        // Text as Salesforce's GROUP BY groups it: ignoring the case of ASCII letters only (checked in an org: 'Acme' and
        // 'ACME' are one group, 'Åb' and 'åb' two; SalesforceCaseMapping.GroupKeyComparer). 18-character Ids differ in more
        // than case, so Ids compare the same either way.
        public bool Equals(object?[]? x, object?[]? y)
            => x!.Length == y!.Length && x.Zip(y).All(p => p is (string first, string second)
                ? SalesforceCaseMapping.GroupKeyComparer.Equals(first, second)
                : object.Equals(p.First, p.Second));

        public int GetHashCode(object?[] values)
        {
            var hash = new HashCode();
            foreach (var value in values)
            {
                hash.Add(value is string text ? SalesforceCaseMapping.GroupKeyComparer.GetHashCode(text) : value);
            }

            return hash.ToHashCode();
        }
    }
}

/// <summary>
/// Operators of a final <c>GroupBy</c>'s groups (<c>Where</c>, <c>OrderBy</c>, <c>Take</c>, <c>Count</c>, ...): computed
/// with LINQ to Objects from the groups made on the client (see <see cref="SalesforceGroupingEnumerable{TKey, TElement}"/>).
/// </summary>
public sealed class SalesforceClientGroupsEnumerable<TKey, TElement, TResult>(
    SalesforceQueryContext queryContext,
    SalesforceGroupingEnumerable<TKey, TElement> groups,
    Func<QueryContext, IEnumerable<IGrouping<TKey, TElement>>, IEnumerable<TResult>> compute)
    : IEnumerable<TResult>, IAsyncEnumerable<TResult>, IQueryingEnumerable
{
    public IEnumerator<TResult> GetEnumerator() => compute(queryContext, groups.ToList()).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public async IAsyncEnumerator<TResult> GetAsyncEnumerator(CancellationToken cancellationToken = default)
    {
        var read = new List<IGrouping<TKey, TElement>>();
        await foreach (var group in groups.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            read.Add(group);
        }

        foreach (var result in compute(queryContext, read))
        {
            yield return result;
        }
    }

    public string ToQueryString() => groups.ToQueryString();
}

/// <summary>A row of a final <c>GroupBy</c>: the values its key is compared by, the key, and the element.</summary>
public sealed class SalesforceGroupRow<TKey, TElement>(object?[] keyValues, TKey key, TElement element)
{
    public object?[] KeyValues { get; } = keyValues;
    public TKey Key { get; } = key;
    public TElement Element { get; } = element;
}

/// <summary>
/// What's computed from a query's rows on the client (<c>Take(10).Sum(o =&gt; o.Amount)</c>), with LINQ to Objects (see
/// <see cref="SoqlClientOperationKind.Aggregate"/>), also after <c>DefaultIfEmpty()</c> (of the rows or the default row).
/// </summary>
public sealed class SalesforceClientRowsEnumerable<TRows, TRow, TResult>(
    SalesforceQueryContext queryContext,
    TRows rows,
    Func<QueryContext, IEnumerable<TRow>, IEnumerable<TResult>> compute)
    : IEnumerable<TResult>, IAsyncEnumerable<TResult>, IQueryingEnumerable
    where TRows : IEnumerable<TRow>, IAsyncEnumerable<TRow>, IQueryingEnumerable
{
    public IEnumerator<TResult> GetEnumerator() => compute(queryContext, rows.ToList()).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public async IAsyncEnumerator<TResult> GetAsyncEnumerator(CancellationToken cancellationToken = default)
    {
        var read = new List<TRow>();
        await foreach (var row in rows.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            read.Add(row);
        }

        foreach (var result in compute(queryContext, read))
        {
            yield return result;
        }
    }

    public string ToQueryString() => rows.ToQueryString();
}

/// <summary>
/// <c>DefaultIfEmpty()</c>: the rows, or one default row when there are none: <paramref name="defaultRow"/> over
/// <paramref name="defaultValues"/> (no values, or nulls for a projection of the row's fields). After a <c>Where</c>
/// (<paramref name="condition"/>, which filtered the rows in SOQL), the default row when the condition holds for a record
/// of nulls (<see cref="SoqlClientFilter.HoldsForNulls"/>) and the query has no rows before it (<paramref name="exists"/>
/// reads none).
/// </summary>
public sealed class SalesforceDefaultIfEmptyEnumerable<T>(
    SalesforceQueryContext queryContext,
    SalesforceQueryingEnumerable<T> rows,
    Func<QueryContext, ValueBuffer, T> defaultRow,
    ValueBuffer defaultValues,
    SoqlNode? condition,
    SalesforceQueryingEnumerable<bool>? exists)
    : IEnumerable<T>, IAsyncEnumerable<T>, IQueryingEnumerable
{
    public IEnumerator<T> GetEnumerator()
    {
        var any = false;
        foreach (var row in rows)
        {
            any = true;
            yield return row;
        }

        if (!any && HoldsForDefault())
        {
            using var enumerator = exists?.GetEnumerator();
            if (enumerator == null || !enumerator.MoveNext())
            {
                yield return defaultRow(queryContext, defaultValues);
            }
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public async IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
    {
        var any = false;
        await foreach (var row in rows.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            any = true;
            yield return row;
        }

        if (!any && HoldsForDefault())
        {
            var hasRows = false;
            if (exists != null)
            {
                await using var enumerator = exists.GetAsyncEnumerator(cancellationToken);
                hasRows = await enumerator.MoveNextAsync().ConfigureAwait(false);
            }

            if (!hasRows)
            {
                yield return defaultRow(queryContext, defaultValues);
            }
        }
    }

    /// <summary>The query, and after a <c>Where</c>, the query of whether there are rows before it.</summary>
    public string ToQueryString()
        => exists == null ? rows.ToQueryString() : rows.ToQueryString() + Environment.NewLine + exists.ToQueryString();

    private bool HoldsForDefault() => condition == null || SoqlClientFilter.HoldsForNulls(condition, queryContext.Parameters);
}

/// <summary>A row sorted on the client (see <see cref="SalesforceClientSortedEnumerable{T}"/>): its keys and the row.</summary>
public sealed class SalesforceSortedRow<T>(object?[] keys, T value)
{
    public object?[] Keys { get; } = keys;
    public T Value { get; } = value;
}

/// <summary>
/// Rows sorted on the client, not paged (see <see cref="SoqlClientSort"/>): groups ordered by a <c>Sum</c>, by the sums as
/// LINQ reads them (a group whose values are all null is 0, where Salesforce's <c>SUM</c> is null), and rows ordered by a
/// <c>field ?? fallback</c>; stably as LINQ sorts.
/// </summary>
public sealed class SalesforceClientSortedEnumerable<T>(SalesforceQueryingEnumerable<SalesforceSortedRow<T>> rows, SoqlClientSort sort)
    : IEnumerable<T>, IAsyncEnumerable<T>, IQueryingEnumerable
{
    public IEnumerator<T> GetEnumerator() => sort.Sort(rows.ToList()).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public async IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
    {
        var read = new List<SalesforceSortedRow<T>>();
        await foreach (var row in rows.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            read.Add(row);
        }

        foreach (var value in sort.Sort(read))
        {
            yield return value;
        }
    }

    public string ToQueryString() => rows.ToQueryString();
}

/// <summary>
/// Rows filtered or ordered by aggregates of their children (see <see cref="SoqlClientOperationKind.ChildAggregates"/>):
/// the value buffers read (with the children's subqueries, all their pages), those matching every filter, sorted by the
/// keys (a stable sort, over the rows in the query's own <c>ORDER BY</c>), then shaped, so the rows filtered out aren't
/// materialized nor tracked, then paged (<see cref="SalesforceClientPage"/>, and <c>Last</c>'s last row). Without orderings,
/// the rows are shaped as they're read (for <c>Last</c>, only the last kept), and no more are read once the page is taken. The filters, keys and shaper run as
/// the query's own shaper does: inside the concurrency detector's critical section, their failures logged.
/// </summary>
public sealed class SalesforceChildAggregateRowsEnumerable<T>(
    SalesforceQueryContext queryContext,
    SalesforceQueryingEnumerable<ValueBuffer> rows,
    Func<QueryContext, ValueBuffer, T> shaper,
    Func<QueryContext, ValueBuffer, bool>[] filters,
    Func<QueryContext, ValueBuffer, object?>[] keys,
    bool[] ascending,
    SalesforceClientPage[] paging,
    bool last,
    bool threadSafetyChecksEnabled)
    : IEnumerable<T>, IAsyncEnumerable<T>, IQueryingEnumerable
{
    public IEnumerator<T> GetEnumerator()
    {
        var (offset, limit) = SalesforceClientPage.Window(paging, queryContext);
        if (limit == 0)
        {
            yield break;
        }

        var read = new List<(ValueBuffer Row, object?[] Keys)>();
        var (skipped, taken) = (0, 0);
        ValueBuffer? lastRow = null;
        foreach (var row in rows)
        {
            if (Read(row, CancellationToken.None) is not { } matched)
            {
                continue;
            }

            if (keys.Length > 0)
            {
                read.Add((row, matched));
            }
            else if (skipped < offset)
            {
                skipped++;
            }
            else
            {
                // In the order read: shaped as read (Last keeps only the latest), and no more read once the page is taken.
                taken++;
                if (last)
                {
                    lastRow = row;
                }
                else
                {
                    yield return Shape(row, CancellationToken.None);
                }

                if (taken == limit)
                {
                    break;
                }
            }
        }

        if (keys.Length == 0)
        {
            if (lastRow is { } final)
            {
                yield return Shape(final, CancellationToken.None);
            }

            yield break;
        }

        foreach (var row in Page(Sort(read), offset, limit))
        {
            yield return Shape(row, CancellationToken.None);
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public async IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
    {
        var (offset, limit) = SalesforceClientPage.Window(paging, queryContext);
        if (limit == 0)
        {
            yield break;
        }

        var read = new List<(ValueBuffer Row, object?[] Keys)>();
        var (skipped, taken) = (0, 0);
        ValueBuffer? lastRow = null;
        await foreach (var row in rows.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (Read(row, cancellationToken) is not { } matched)
            {
                continue;
            }

            if (keys.Length > 0)
            {
                read.Add((row, matched));
            }
            else if (skipped < offset)
            {
                skipped++;
            }
            else
            {
                // In the order read: shaped as read (Last keeps only the latest), and no more read once the page is taken.
                taken++;
                if (last)
                {
                    lastRow = row;
                }
                else
                {
                    yield return Shape(row, cancellationToken);
                }

                if (taken == limit)
                {
                    break;
                }
            }
        }

        if (keys.Length == 0)
        {
            if (lastRow is { } final)
            {
                yield return Shape(final, cancellationToken);
            }

            yield break;
        }

        foreach (var row in Page(Sort(read), offset, limit))
        {
            yield return Shape(row, cancellationToken);
        }
    }

    /// <summary>The page of the sorted rows, and with <c>Last</c> its last row.</summary>
    private IEnumerable<ValueBuffer> Page(IEnumerable<ValueBuffer> sorted, int offset, int? limit)
    {
        var page = sorted.Skip(offset);
        if (limit is { } count)
        {
            page = page.Take(count);
        }

        return last ? page.TakeLast(1) : page;
    }

    /// <summary>The row's keys when it matches every filter (none without orderings), or null.</summary>
    private object?[]? Read(ValueBuffer row, CancellationToken cancellationToken)
        => Run(() =>
        {
            foreach (var filter in filters)
            {
                if (!filter(queryContext, row))
                {
                    return null;
                }
            }

            return keys.Length == 0 ? [] : keys.Select(k => k(queryContext, row)).ToArray();
        }, cancellationToken);

    private T Shape(ValueBuffer row, CancellationToken cancellationToken) => Run(() => shaper(queryContext, row), cancellationToken);

    private TResult Run<TResult>(Func<TResult> run, CancellationToken cancellationToken)
    {
        try
        {
            using var _ = threadSafetyChecksEnabled ? queryContext.ConcurrencyDetector.EnterCriticalSection() : default(ConcurrencyDetectorCriticalSectionDisposer?);
            return run();
        }
        catch (Exception exception)
        {
            if (queryContext.ExceptionDetector.IsCancellation(exception, cancellationToken))
            {
                queryContext.QueryLogger.QueryCanceled(queryContext.Context.GetType());
            }
            else
            {
                queryContext.QueryLogger.QueryIterationFailed(queryContext.Context.GetType(), exception);
            }

            throw;
        }
    }

    // Null first ascending, as LINQ orders a nullable value (and the provider's orderings elsewhere); stably, as LINQ sorts,
    // so ties keep the order the rows were read in (the query's ORDER BY: the orderings written after the aggregates').
    private IEnumerable<ValueBuffer> Sort(List<(ValueBuffer Row, object?[] Keys)> read)
    {
        if (read.Count == 0)
        {
            return [];
        }

        var order = ascending[0]
            ? read.OrderBy(r => r.Keys[0], Comparer<object?>.Default)
            : read.OrderByDescending(r => r.Keys[0], Comparer<object?>.Default);
        for (var k = 1; k < keys.Length; k++)
        {
            var key = k;
            order = ascending[key]
                ? order.ThenBy(r => r.Keys[key], Comparer<object?>.Default)
                : order.ThenByDescending(r => r.Keys[key], Comparer<object?>.Default);
        }

        return order.Select(r => r.Row);
    }

    /// <summary>The query, and what's done on the client after it.</summary>
    public string ToQueryString()
    {
        var steps = new List<string>();
        if (filters.Length > 0)
        {
            steps.Add("filtered by the children's aggregates");
        }

        if (keys.Length > 0)
        {
            steps.Add("sorted by the children's aggregates");
        }

        steps.AddRange(paging.Select(p => p.Method));
        if (last)
        {
            steps.Add("Last");
        }

        return steps.Count == 0 ? rows.ToQueryString() : rows.ToQueryString() + Environment.NewLine + "-- then on the client: " + string.Join(", ", steps);
    }
}

/// <summary>
/// One <c>Skip</c>, <c>Take</c> or <c>ElementAt</c> taken on the client (see <see cref="SoqlClientOperation.RowsPaging"/>),
/// its count or index read from the execution's parameters.
/// </summary>
public sealed class SalesforceClientPage(string method, Func<QueryContext, int> count)
{
    public string Method { get; } = method;
    public Func<QueryContext, int> Count { get; } = count;

    /// <summary>
    /// The rows the pages keep, as LINQ to Objects takes them: how many are skipped, and how many taken after them (null for
    /// all). A negative count skips or takes none; a negative <c>ElementAt</c> index is no row.
    /// </summary>
    public static (int Offset, int? Limit) Window(IReadOnlyList<SalesforceClientPage> pages, QueryContext queryContext)
    {
        var (offset, limit) = (0, (int?)null);
        foreach (var page in pages)
        {
            var count = page.Count(queryContext);
            switch (page.Method)
            {
                case nameof(Queryable.Take):
                    limit = Math.Min(limit ?? int.MaxValue, Math.Max(count, 0));
                    break;
                case nameof(Queryable.ElementAt) when count < 0:
                    limit = 0;
                    break;
                default:
                    // Skip, and ElementAt(n): skip n, then take one.
                    count = Math.Max(count, 0);
                    offset = (int)Math.Min((long)offset + count, int.MaxValue);
                    limit = limit is { } taken ? Math.Max(taken - count, 0) : null;
                    if (page.Method == nameof(Queryable.ElementAt))
                    {
                        limit = Math.Min(limit ?? int.MaxValue, 1);
                    }

                    break;
            }
        }

        return (offset, limit);
    }
}
