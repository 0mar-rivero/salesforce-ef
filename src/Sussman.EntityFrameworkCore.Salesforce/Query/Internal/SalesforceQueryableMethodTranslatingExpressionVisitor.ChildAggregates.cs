using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore.Query;
using Sussman.EntityFrameworkCore.Salesforce.Query.Expressions.Internal;

namespace Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

/// <summary>
/// Filters and orderings of the rows by aggregates of their children (<c>Where(a =&gt; a.Contacts.Count &gt; 2)</c>,
/// <c>OrderByDescending(a =&gt; a.Contacts.Count)</c>), which SOQL can't express: no aggregate in a <c>WHERE</c> or
/// <c>ORDER BY</c> of the rows, and no <c>GROUP BY</c> in a semi-join's subquery (checked in an org:
/// <c>Id IN (SELECT AccountId FROM Contact GROUP BY AccountId HAVING COUNT(Id) &gt; 1)</c> is a <c>MALFORMED_QUERY</c>,
/// "missing value at 'GROUP'"). A count compared with 0 or 1 that tests whether there are any children
/// (<c>Count &gt; 0</c>, <c>Count == 0</c>) is <c>Any</c>, a semi-join. Other aggregates are read with the rows, as a
/// projection reads them (the children's subquery, all its pages), and the rows filtered and sorted by them on the client
/// (see <see cref="SoqlClientOperationKind.ChildAggregates"/>). What pages, counts or aggregates the rows after it
/// (<c>Skip</c>, <c>Take</c>, <c>First</c>, <c>Single</c>, <c>Last</c>, <c>ElementAt</c>, <c>Count</c>, <c>Any</c>,
/// <c>All</c>, <c>Sum</c>, ...) is done on the client too, after the filter and the sort, so SOQL reads every candidate
/// row (no <c>LIMIT</c> or <c>OFFSET</c>); without an ordering by an aggregate the rows stream, and reading stops once
/// the page is taken.
/// </summary>
public partial class SalesforceQueryableMethodTranslatingExpressionVisitor
{
    private static readonly HashSet<string> ChildAggregateMethods =
    [
        nameof(Queryable.Count), nameof(Queryable.LongCount), nameof(Queryable.Sum), nameof(Queryable.Average),
        nameof(Queryable.Min), nameof(Queryable.Max), nameof(Queryable.Any), nameof(Queryable.All)
    ];

    private const string ChildAggregateInstead =
        "add a roll-up summary field (of a master-detail relationship) and filter or order by it, or project the aggregate and "
        + "continue on the client (Select(a => new { Account = a, Contacts = a.Contacts.Count() }).AsEnumerable().Where(x => x.Contacts > 2)...)";

    /// <summary>The operation of rows filtered or ordered by their children's aggregates, or null.</summary>
    private static SoqlClientOperation? ChildAggregatesOf(ShapedQueryExpression source)
        => source.QueryExpression is SoqlExpression { ClientOperation: { Kind: SoqlClientOperationKind.ChildAggregates } operation } ? operation : null;

    /// <summary>Why an operator can't follow a filter or ordering by children's aggregates.</summary>
    private void ReportAfterChildAggregates()
        => AddTranslationErrorDetails(
            "After a filter or an ordering by an aggregate of the children (Where(a => a.Contacts.Count() > 2), OrderBy(a => a.Contacts.Count())), "
            + "which SOQL can't express, the rows are read with their children's subquery and filtered, sorted, paged and counted on the client, "
            + "which can't apply Distinct, GroupBy, DefaultIfEmpty, OfType, SelectMany, a join or a set operation after them: apply it before the filter, "
            + ChildAggregateInstead + " (Distinct(), GroupBy(...), ... of the client sequence).");

    /// <summary>Whether the rows have been paged on the client after their filter or ordering (only paging, counts and Select follow).</summary>
    private static bool IsPagedOnClient(SoqlClientOperation operation) => operation.RowsPaging.Count > 0 || operation.RowsLast;

    /// <summary>Why a Where or an ordering can't follow a page taken on the client.</summary>
    private void ReportAfterClientPage(string what)
        => AddTranslationErrorDetails(
            $"After a filter or an ordering by an aggregate of the children, a page (Skip, Take) is taken on the client, after them, and a {what} "
            + $"after the page would have to be evaluated there too: {what} before Skip/Take (Where(...).OrderBy(...).Skip(10).Take(10)), or after "
            + "AsEnumerable().");

    /// <summary>
    /// <c>Skip</c>, <c>Take</c> (and <c>ElementAt</c>'s index) of rows filtered or ordered by their children's aggregates:
    /// taken on the client after them (<see cref="SoqlClientOperation.RowsPaging"/>), of a constant or variable count.
    /// </summary>
    private ShapedQueryExpression? PageChildAggregates(ShapedQueryExpression source, SoqlClientOperation operation, string method, Expression count)
    {
        if (!IsValue(count))
        {
            AddTranslationErrorDetails(
                $"After a filter or an ordering by an aggregate of the children, {method} is applied on the client, with a count that's a constant "
                + "or a variable, not computed in the query.");
            return null;
        }

        if (method == nameof(Queryable.ElementAt) && count is ConstantExpression { Value: int and < 0 })
        {
            AddTranslationErrorDetails("ElementAt's index can't be negative.");
            return null;
        }

        var soql = (SoqlExpression)source.QueryExpression;
        return source.UpdateQueryExpression(soql.WithClientOperation(operation with { RowsPaging = [..operation.RowsPaging, (method, count)] }));
    }

    /// <summary>Whether the rows are in an order (by aggregates sorted on the client, or by SOQL's <c>ORDER BY</c>).</summary>
    private static bool IsOrdered(SoqlExpression soql, SoqlClientOperation operation)
        => operation.RowOrderings.Count > 0 || soql.Orderings.Count > 0;

    /// <summary>
    /// <c>First</c> (<paramref name="limit"/> 1) or <c>Single</c> (2, so that EF Core detects a second row) of rows filtered
    /// or ordered by their children's aggregates: the first rows read that match (all of them sorted, with an ordering by an
    /// aggregate; <c>Single</c> doesn't sort).
    /// </summary>
    private ShapedQueryExpression SingleOfChildAggregates(
        ShapedQueryExpression source, SoqlClientOperation operation, Type returnType, bool returnDefaultOnEmpty, int limit)
    {
        var soql = (SoqlExpression)source.QueryExpression;
        if (limit == 2 && operation.RowsPaging.Count == 0 && !operation.RowsLast)
        {
            operation = operation with { RowOrderings = [] };
        }

        source = source.UpdateQueryExpression(soql.WithClientOperation(operation with
        {
            RowsPaging = [..operation.RowsPaging, (nameof(Queryable.Take), Expression.Constant(limit))]
        }));
        if (source.ShaperExpression.Type != returnType)
        {
            source = source.UpdateShaperExpression(Expression.Convert(source.ShaperExpression, returnType));
        }

        return source.UpdateResultCardinality(returnDefaultOnEmpty ? ResultCardinality.SingleOrDefault : ResultCardinality.Single);
    }

    /// <summary>
    /// <c>ElementAt(n)</c> of rows filtered or ordered by their children's aggregates: the n-th that matches, in their order,
    /// on the client (a negative variable is no row: <c>ElementAtOrDefault</c>'s default).
    /// </summary>
    private ShapedQueryExpression? ElementAtOfChildAggregates(
        ShapedQueryExpression source, SoqlClientOperation operation, Expression index, bool returnDefaultOnEmpty)
    {
        if (!IsOrdered((SoqlExpression)source.QueryExpression, operation))
        {
            AddTranslationErrorDetails("ElementAt needs an order: SOQL returns rows in no particular order otherwise. Add OrderBy(...).");
            return null;
        }

        return PageChildAggregates(source, operation, nameof(Queryable.ElementAt), index) is { } paged
            ? SingleOfChildAggregates(paged, ChildAggregatesOf(paged)!, source.ShaperExpression.Type, returnDefaultOnEmpty, limit: 1)
            : null;
    }

    /// <summary>
    /// <c>Last</c> of rows filtered or ordered by their children's aggregates: with SOQL's ordering only (and no page on the
    /// client), the first that matches in the reversed ordering, as <c>Last</c> is elsewhere; otherwise the last of them
    /// all, sorted (and paged) on the client.
    /// </summary>
    private ShapedQueryExpression? LastOfChildAggregates(ShapedQueryExpression source, LambdaExpression? predicate, Type returnType, bool returnDefaultOnEmpty)
    {
        if (predicate != null && (source = TranslateWhere(source, predicate)!) == null)
        {
            return null;
        }

        var operation = ChildAggregatesOf(source)!;
        var soql = (SoqlExpression)source.QueryExpression;
        if (!IsOrdered(soql, operation))
        {
            AddTranslationErrorDetails("Last needs an order: SOQL has no last row otherwise. Add OrderBy(...), or use First with the order reversed.");
            return null;
        }

        if (operation.RowOrderings.Count == 0 && !IsPagedOnClient(operation) && !soql.HasLimitOrOffset)
        {
            var reversed = soql.WithOrderings(soql.Orderings.Select(o => o with { IsAscending = !o.IsAscending }).ToList());
            return SingleOfChildAggregates(source.UpdateQueryExpression(reversed), operation, returnType, returnDefaultOnEmpty, limit: 1);
        }

        source = source.UpdateQueryExpression(soql.WithClientOperation(operation with { RowsLast = true }));
        if (source.ShaperExpression.Type != returnType)
        {
            source = source.UpdateShaperExpression(Expression.Convert(source.ShaperExpression, returnType));
        }

        return source.UpdateResultCardinality(returnDefaultOnEmpty ? ResultCardinality.SingleOrDefault : ResultCardinality.Single);
    }

    /// <summary>
    /// <c>Count</c>, <c>LongCount</c>, <c>Any</c> or <c>All</c> (its condition negated) with a condition, of a page taken on
    /// the client (<c>OrderBy(a =&gt; a.Contacts.Count()).Take(10).Any(a =&gt; a.Industry == "Tech")</c>, <c>Contains</c>):
    /// the page's Ids are read, and the rows among them that match counted by Salesforce
    /// (<c>SELECT COUNT() ... WHERE condition AND Id IN (...)</c>), so that the condition has SOQL's semantics, as after a
    /// page SOQL takes (<see cref="SoqlClientOperation.PageCount"/>). A condition on the children's aggregates is refused.
    /// </summary>
    private ShapedQueryExpression? CountClientPage(ShapedQueryExpression source, LambdaExpression predicate, string method)
    {
        var operation = ChildAggregatesOf(source)!;
        var soql = (SoqlExpression)source.QueryExpression;
        var name = method == nameof(Queryable.All) ? "All" : method;
        if (ChildAggregates(predicate.Body, predicate.Parameters[0]).Count > 0)
        {
            AddTranslationErrorDetails(
                $"After a filter or an ordering by an aggregate of the children, a page (Skip, Take) is taken on the client, and the condition of {name} "
                + "after it is counted by Salesforce over the page's Ids, where it can't be an aggregate of the children (which SOQL can't filter by): "
                + $"filter before Skip/Take (Where(a => a.Contacts.Count() > 2).OrderBy(...).Take(10).Count()), or apply {name} after AsEnumerable().");
            return null;
        }

        var idIndex = soql.Projection.ToList().FindIndex(f => f is { IsPlainField: true, Alias: null, PolymorphicType: null }
                                                              && string.Equals(f.Name, "Id", StringComparison.OrdinalIgnoreCase));
        if (idIndex < 0)
        {
            AddTranslationErrorDetails(
                $"{name} with a condition after Skip or Take needs the page's records' Ids, which this query doesn't read: "
                + "filter before paging, or test the page on the client (AsEnumerable()).");
            return null;
        }

        var unpaged = source.UpdateQueryExpression(soql.WithClientOperation(null).WithLimit(null).WithOffset(null).WithOrderings([]));
        if (TranslateOperatorPredicate(unpaged, predicate, $"{name} after Skip or Take") is not { QueryExpression: SoqlExpression filtered })
        {
            return null;
        }

        var kind = method switch
        {
            nameof(Queryable.Count) => SoqlClientOperationKind.Count,
            nameof(Queryable.LongCount) => SoqlClientOperationKind.LongCount,
            nameof(Queryable.Any) => SoqlClientOperationKind.Any,
            _ => SoqlClientOperationKind.All
        };
        var idField = soql.Projection[idIndex];
        // COUNT() runs over REST: Bulk API query jobs don't count (the page itself is read through one, as asked).
        var pageCount = new SoqlClientOperation(kind) { CountQuery = filtered.AsCount().WithoutBulkApi(), IdField = idField };
        return new ShapedQueryExpression(soql.WithClientOperation(operation with { PageCount = pageCount }), CreateRead(soql, idField, idIndex, typeof(string)))
            .UpdateResultCardinality(ResultCardinality.Single);
    }

    /// <summary>
    /// <c>Count</c>, <c>LongCount</c>, <c>Any</c> or <c>All</c> (with its condition negated) of rows filtered or ordered by
    /// their children's aggregates, or whose condition is one (<c>Count(a =&gt; a.Contacts.Count() &gt; 2)</c>): the rows
    /// that match counted on the client (<c>Any</c> stops at the first), without sorting them when they aren't paged.
    /// False when it's neither.
    /// </summary>
    private bool TryCountChildAggregates(ShapedQueryExpression source, LambdaExpression? predicate, string method, out ShapedQueryExpression? result)
    {
        result = null;
        if (_isSubquery || source.ShaperExpression is SoqlGroupingExpression or SoqlClientGroupsExpression)
        {
            return false;
        }

        if (ChildAggregatesOf(source) == null)
        {
            // Only when the condition is evaluated on the client; otherwise counted as without it (COUNT(), a page's count).
            if (predicate == null || source.QueryExpression is not SoqlExpression { IsRaw: false, IsCount: false, ClientOperation: null })
            {
                return false;
            }

            ShapedQueryExpression? candidate;
            _quiet++;
            try
            {
                candidate = TranslateWhere(source, predicate);
            }
            finally
            {
                _quiet--;
            }

            if (candidate == null || ChildAggregatesOf(candidate) == null)
            {
                return false;
            }

            source = candidate;
        }
        else if (predicate != null && IsPagedOnClient(ChildAggregatesOf(source)!))
        {
            result = CountClientPage(source, predicate, method);
            return true;
        }
        else if (predicate != null && (source = TranslateWhere(source, predicate)!) == null)
        {
            return true;
        }

        var operation = ChildAggregatesOf(source)!;
        var soql = (SoqlExpression)source.QueryExpression;
        if (!IsPagedOnClient(operation))
        {
            // The order doesn't change a count, unless it defines a page read before (Take(10).Where(...)).
            operation = operation with { RowOrderings = [] };
            if (!soql.HasLimitOrOffset)
            {
                soql = soql.WithOrderings([]);
            }
        }

        if (method is nameof(Queryable.Any) or nameof(Queryable.All))
        {
            operation = operation with { RowsPaging = [..operation.RowsPaging, (nameof(Queryable.Take), Expression.Constant(1))] };
        }

        var rows = Expression.Parameter(typeof(IEnumerable<bool>), "rows");
        Expression count = method switch
        {
            nameof(Queryable.Count) => Expression.Call(typeof(Enumerable), nameof(Enumerable.Count), [typeof(bool)], rows),
            nameof(Queryable.LongCount) => Expression.Call(typeof(Enumerable), nameof(Enumerable.LongCount), [typeof(bool)], rows),
            nameof(Queryable.Any) => Expression.Call(typeof(Enumerable), nameof(Enumerable.Any), [typeof(bool)], rows),
            _ => Expression.Not(Expression.Call(typeof(Enumerable), nameof(Enumerable.Any), [typeof(bool)], rows))
        };
        result = new ShapedQueryExpression(
                soql.WithClientOperation(operation with { RowsResult = Expression.Lambda(Expression.NewArrayInit(count.Type, count), rows) }),
                Expression.Constant(true))
            .UpdateResultCardinality(ResultCardinality.Single);
        return true;
    }

    /// <summary>
    /// Rows filtered or ordered by the children's aggregates, unless they're also ordered by a <c>??</c> of a field whose
    /// fallback sorts among its values (<c>ThenBy(a =&gt; a.AnnualRevenue ?? 5)</c>, <see cref="SoqlOrdering.Fallback"/>),
    /// which is sorted on the client too, by another sort the provider doesn't combine with this one: refused (null).
    /// </summary>
    private ShapedQueryExpression? WithoutClientSortedFallbacks(ShapedQueryExpression result)
    {
        if (((SoqlExpression)result.QueryExpression).Orderings.FirstOrDefault(o => o.Fallback is ConstantExpression) is not { } fallback)
        {
            return result;
        }

        AddTranslationErrorDetails(
            $"SOQL can't order by '{fallback.Field.Name} ?? {SoqlClientSort.Describe(fallback.Fallback!)}' (the fallback may sort anywhere among the "
            + "field's values) nor filter or order by an aggregate of the children, so both are done on the client, which doesn't combine them in one "
            + "query: order by the field itself (nulls sort first ascending, last descending) or with a fallback below or above every value "
            + "(?? decimal.MinValue, ?? DateTime.MaxValue, ?? \"\" for text), or project the aggregate and sort on the client after AsEnumerable() "
            + "(Select(a => new { Account = a, Contacts = a.Contacts.Count() }).AsEnumerable().OrderBy(x => x.Contacts).ThenBy(x => x.Account.AnnualRevenue ?? 5)).");
        return null;
    }

    /// <summary>
    /// The condition of an operator that needs the rows filtered in SOQL (a <c>Where</c> after <c>DefaultIfEmpty()</c>, the
    /// condition of a count after a page, counted over the page's Ids) as a filter of the rows, refused when it would be
    /// evaluated on the client by the children's aggregates. (<c>First</c>'s, <c>Count</c>'s, ... conditions on them filter
    /// the rows on the client, where the operator is applied too: see <see cref="TryCountChildAggregates"/>.)
    /// </summary>
    private ShapedQueryExpression? TranslateOperatorPredicate(ShapedQueryExpression source, LambdaExpression predicate, string operation)
    {
        var filtered = TranslateWhere(source, predicate);
        if (filtered != null && ChildAggregatesOf(filtered) != null && ChildAggregatesOf(source) == null)
        {
            AddTranslationErrorDetails(
                $"SOQL can't filter rows by an aggregate of their children (other than a count compared with 0 or 1, which is Any), so the provider "
                + "evaluates such a condition on the client, over every row read with its children's subquery: not as the condition of "
                + $"{operation}, which needs the rows filtered in SOQL. Add a roll-up summary field (of a master-detail relationship) and filter by it, "
                + "or filter with Where and apply the operator on the client (.Where(a => a.Contacts.Count() > 2).AsEnumerable()...).");
            return null;
        }

        return filtered;
    }

    /// <summary>
    /// The aggregates of the row's children in <paramref name="expression"/> (<c>a.Contacts.Count()</c>,
    /// <c>a.Opportunities.Sum(o =&gt; o.Amount)</c>, <c>a.Contacts.Any(...)</c>), not those inside them.
    /// </summary>
    private static List<MethodCallExpression> ChildAggregates(Expression expression, ParameterExpression row)
    {
        var found = new List<MethodCallExpression>();
        new ChildAggregateFinder(row, found.Add, _ => { }).Visit(expression);
        return found;
    }

    /// <summary>Whether <paramref name="expression"/> reads the row other than through its children's aggregates (<c>a.Name</c>).</summary>
    private static bool ReadsRowOutsideChildAggregates(Expression expression, ParameterExpression row)
    {
        var reads = false;
        new ChildAggregateFinder(row, _ => { }, _ => reads = true).Visit(expression);
        return reads;
    }

    private static bool IsChildAggregate(Expression expression, ParameterExpression row)
        => expression is MethodCallExpression { Method: { DeclaringType: var type, Name: var name }, Arguments: [var children, ..] }
           && (type == typeof(Queryable) || type == typeof(Enumerable)) && ChildAggregateMethods.Contains(name)
           && children.Type != typeof(string) && References(children, row);

    /// <summary>An aggregate SOQL can't filter or order the rows by, unlike Any/All (semi-joins).</summary>
    private static bool IsCountingAggregate(MethodCallExpression aggregate)
        => aggregate.Method.Name is not (nameof(Queryable.Any) or nameof(Queryable.All));

    private static bool References(Expression expression, ParameterExpression row)
    {
        var found = false;
        new ParameterFinder(row, () => found = true).Visit(expression);
        return found;
    }

    private sealed class ParameterFinder(ParameterExpression parameter, Action found) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node)
        {
            if (node == parameter)
            {
                found();
            }

            return node;
        }
    }

    private sealed class ChildAggregateFinder(ParameterExpression row, Action<MethodCallExpression> aggregate, Action<ParameterExpression> rowRead)
        : ExpressionVisitor
    {
        public override Expression? Visit(Expression? node)
        {
            if (node != null && IsChildAggregate(node, row))
            {
                aggregate((MethodCallExpression)node);
                return node;
            }

            return base.Visit(node);
        }

        protected override Expression VisitParameter(ParameterExpression node)
        {
            if (node == row)
            {
                rowRead(node);
            }

            return node;
        }
    }

    /// <summary>
    /// A count of the children compared with 0 or 1 that tests whether there are any (<c>a.Contacts.Count &gt; 0</c>,
    /// <c>Count(c =&gt; ...) &gt;= 1</c>, <c>!= 0</c>; <c>== 0</c>, <c>&lt; 1</c>, <c>&lt;= 0</c>) as <c>Any</c> (or
    /// <c>!Any</c>), which is a semi-join.
    /// </summary>
    private static Expression CountsAsAny(Expression body, ParameterExpression row) => new CountToAnyRewriter(row).Visit(body)!;

    private sealed class CountToAnyRewriter(ParameterExpression row) : ExpressionVisitor
    {
        protected override Expression VisitBinary(BinaryExpression node)
        {
            if (node.NodeType is ExpressionType.GreaterThan or ExpressionType.GreaterThanOrEqual or ExpressionType.LessThan
                    or ExpressionType.LessThanOrEqual or ExpressionType.Equal or ExpressionType.NotEqual)
            {
                if (Count(node.Left) is { } left && Number(node.Right) is { } right && Any(left, node.NodeType, right) is { } any)
                {
                    return any;
                }

                if (Count(node.Right) is { } count && Number(node.Left) is { } value && Any(count, Mirror(node.NodeType), value) is { } mirrored)
                {
                    return mirrored;
                }
            }

            return base.VisitBinary(node);
        }

        private MethodCallExpression? Count(Expression expression)
            => StripConvert(expression) is MethodCallExpression { Method.Name: nameof(Queryable.Count) or nameof(Queryable.LongCount) } call
               && IsChildAggregate(call, row)
                ? call
                : null;

        private static long? Number(Expression expression)
            => StripConvert(expression) is ConstantExpression { Value: int or long } constant ? Convert.ToInt64(constant.Value) : null;

        private static Expression StripConvert(Expression expression)
            => expression is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert ? StripConvert(convert.Operand) : expression;

        private static ExpressionType Mirror(ExpressionType type)
            => type switch
            {
                ExpressionType.GreaterThan => ExpressionType.LessThan,
                ExpressionType.GreaterThanOrEqual => ExpressionType.LessThanOrEqual,
                ExpressionType.LessThan => ExpressionType.GreaterThan,
                ExpressionType.LessThanOrEqual => ExpressionType.GreaterThanOrEqual,
                _ => type
            };

        private static Expression? Any(MethodCallExpression count, ExpressionType comparison, long value)
        {
            bool? any = (comparison, value) switch
            {
                (ExpressionType.GreaterThan, 0) or (ExpressionType.GreaterThanOrEqual, 1) or (ExpressionType.NotEqual, 0) => true,
                (ExpressionType.Equal, 0) or (ExpressionType.LessThan, 1) or (ExpressionType.LessThanOrEqual, 0) => false,
                _ => null
            };
            if (any == null)
            {
                return null;
            }

            var method = count.Method.DeclaringType!.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Single(m => m.Name == nameof(Queryable.Any) && m.GetParameters().Length == count.Arguments.Count)
                .MakeGenericMethod(count.Method.GetGenericArguments());
            Expression call = Expression.Call(method, count.Arguments);
            return any.Value ? call : Expression.Not(call);
        }
    }

    private static IEnumerable<Expression> Conjuncts(Expression expression)
        => expression is BinaryExpression { NodeType: ExpressionType.AndAlso } and
            ? Conjuncts(and.Left).Concat(Conjuncts(and.Right))
            : [expression];

    /// <summary>
    /// Why the rows of <paramref name="source"/> can't be filtered or ordered on the client by their children's aggregates,
    /// or null when they can: a query of entities (not after a Select, GroupBy or another client operation), whose
    /// condition or key reads the row only through the aggregates, of values compared as LINQ compares them (numbers,
    /// dates; not text, which Salesforce compares otherwise).
    /// </summary>
    private string? ChildAggregatesProblem(ShapedQueryExpression source, LambdaExpression lambda, IReadOnlyList<Expression> parts, string what)
    {
        var row = lambda.Parameters[0];
        if (source.QueryExpression is not SoqlExpression { IsRaw: false, IsCount: false, IsSearch: false, IsAggregate: false } soql
            || soql.ClientOperation is { Kind: not SoqlClientOperationKind.ChildAggregates }
            || source.ShaperExpression is not (StructuralTypeShaperExpression or IncludeExpression))
        {
            return $"SOQL can't {what} rows by an aggregate of their children, so the provider reads the rows with their children's subquery and "
                   + $"applies it on the client, which it does for the rows of a query of entities (before a Select, GroupBy or Distinct; not a FromSoql query): "
                   + $"{what} before the Select, or " + ChildAggregateInstead + ".";
        }

        foreach (var part in parts)
        {
            if (ReadsRowOutsideChildAggregates(part, row))
            {
                return $"SOQL can't {what} rows by an aggregate of their children, so the provider reads the rows with their children's subquery and "
                       + "applies it on the client, where it compares the aggregates only with values (a.Contacts.Count() > 2, a variable), not with the row's "
                       + $"fields, which the client would compare otherwise than Salesforce: write the field's condition separately (&&), or " + ChildAggregateInstead + ".";
            }

            if (!ClientValues.CanPrepare(part, row))
            {
                return $"SOQL can't {what} rows by an aggregate of their children, so the provider reads the rows with their children's subquery and "
                       + "applies it on the client, where a Min, Max or Average of a non-nullable value of a row without children is null (as on EF Core's "
                       + "relational providers): it's compared (Max(o => o.Probability) > 50) or ordered by as it is, not computed with "
                       + "(Max(o => o.Probability) + 1 > 50). Cast the value to nullable (Max(o => (int?)o.Probability)), or " + ChildAggregateInstead + ".";
            }

            if (ChildAggregates(part, row).FirstOrDefault(a => !ComparedOnClient(a.Type)) is { } text)
            {
                return $"SOQL can't {what} rows by an aggregate of their children, so the provider reads the rows with their children's subquery and "
                       + $"applies it on the client, which compares numbers, dates and times there as LINQ does, not {text.Method.Name} of "
                       + $"{(text.Type == typeof(string) ? "text" : SalesforceClientGroups.DisplayName(text.Type))} (Salesforce compares text case-insensitively, in its own order): "
                       + ChildAggregateInstead + ".";
            }
        }

        return null;
    }

    /// <summary>Whether an aggregate's value is compared on the client as Salesforce would order or filter it: not text.</summary>
    private static bool ComparedOnClient(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return type.IsPrimitive && type != typeof(char) || type == typeof(decimal) || type == typeof(DateTime) || type == typeof(DateTimeOffset)
               || type == typeof(DateOnly) || type == typeof(TimeOnly) || type == typeof(TimeSpan);
    }

    /// <summary>
    /// A <c>Where</c> with conditions on the children's aggregates (<c>a.Contacts.Count &gt; 2</c>), or of rows already
    /// filtered or ordered by them: its other conditions (<c>&amp;&amp;</c>) in SOQL, those in the client's filters.
    /// False when it's neither.
    /// </summary>
    private bool TryFilterByChildAggregates(ShapedQueryExpression source, LambdaExpression predicate, out ShapedQueryExpression? result)
    {
        result = null;
        var operation = ChildAggregatesOf(source);
        var row = predicate.Parameters[0];
        var conjuncts = Conjuncts(predicate.Body).ToList();
        var client = conjuncts.Where(c => ChildAggregates(c, row).Any(IsCountingAggregate)).ToList();
        if (client.Count == 0 && operation == null)
        {
            return false;
        }

        if (operation != null && IsPagedOnClient(operation))
        {
            ReportAfterClientPage("filter");
            return true;
        }

        if (client.Count > 0 && ChildAggregatesProblem(source, predicate, client, "filter") is { } problem)
        {
            AddTranslationErrorDetails(problem);
            return true;
        }

        var soql = (SoqlExpression)source.QueryExpression;
        var current = operation == null ? source : source.UpdateQueryExpression(soql.WithClientOperation(null));
        var server = conjuncts.Except(client).ToList();
        if (server.Count > 0)
        {
            // Filters commute: in SOQL, before the client's.
            if (TranslateWhere(current, Expression.Lambda(server.Aggregate(Expression.AndAlso), row)) is not { } filtered)
            {
                return true;
            }

            current = filtered;
        }

        var filters = operation?.RowFilters ?? [];
        if (client.Count > 0)
        {
            // Read as a projection reads them (the children's subquery), as a condition of the value buffer.
            var condition = ClientValues.Prepare(client.Aggregate(Expression.AndAlso), row);
            if (TranslateSelect(current, Expression.Lambda(condition, row)) is not { } projected)
            {
                return true;
            }

            current = current.UpdateQueryExpression(projected.QueryExpression);
            filters = [..filters, projected.ShaperExpression];
        }

        var updated = (operation ?? new SoqlClientOperation(SoqlClientOperationKind.ChildAggregates)) with { RowFilters = filters };
        result = WithoutClientSortedFallbacks(current.UpdateQueryExpression(((SoqlExpression)current.QueryExpression).WithClientOperation(updated)));
        return true;
    }

    /// <summary>
    /// An ordering by the children's aggregates (<c>OrderByDescending(a =&gt; a.Contacts.Count)</c>), sorted on the client,
    /// or another ordering of rows filtered or ordered by them. A <c>ThenBy</c> of a field after the aggregates' is sent as
    /// SOQL's <c>ORDER BY</c>, which the stable sort by the aggregates keeps among their ties; an aggregate after a field's
    /// ordering is refused (the client would sort the field otherwise than Salesforce). False when it's neither.
    /// </summary>
    private bool TryOrderByChildAggregates(
        ShapedQueryExpression source, LambdaExpression keySelector, bool ascending, bool thenBy, out ShapedQueryExpression? result)
    {
        result = null;
        var operation = ChildAggregatesOf(source);
        var row = keySelector.Parameters[0];
        var aggregate = ChildAggregates(keySelector.Body, row).Count > 0;
        if (!aggregate && operation == null)
        {
            return false;
        }

        if (operation != null && IsPagedOnClient(operation))
        {
            ReportAfterClientPage("ordering");
            return true;
        }

        var soql = (SoqlExpression)source.QueryExpression;
        if (!aggregate)
        {
            // A field: in SOQL (the first key there after the aggregates' orderings).
            var stripped = source.UpdateQueryExpression(soql.WithClientOperation(null));
            var first = thenBy && operation!.RowOrderings.Count > 0 && !operation.FieldOrderingsFollow && !soql.HasLimitOrOffset;
            if (TranslateOrdering(stripped, keySelector, ascending, thenBy && !first) is not { QueryExpression: SoqlExpression ordered } translated)
            {
                return true;
            }

            var following = operation! with
            {
                RowOrderings = thenBy ? operation.RowOrderings : [],
                FieldOrderingsFollow = thenBy && (operation.FieldOrderingsFollow || operation.RowOrderings.Count > 0)
            };
            result = WithoutClientSortedFallbacks(translated.UpdateQueryExpression(ordered.WithClientOperation(following)));
            return true;
        }

        if (ChildAggregatesProblem(source, keySelector, [keySelector.Body], "order") is { } problem)
        {
            AddTranslationErrorDetails(problem);
            return true;
        }

        if (thenBy && operation is not { RowOrderings.Count: > 0, FieldOrderingsFollow: false })
        {
            AddTranslationErrorDetails(
                "SOQL can't order rows by an aggregate of their children, so the provider sorts them on the client by it, first, with the "
                + "orderings written after it sent as SOQL's ORDER BY; a ThenBy by an aggregate after an ordering by a field would need the client "
                + "to sort the field as Salesforce does: order by the aggregate first (OrderBy(a => a.Contacts.Count()).ThenBy(a => a.Name)), or "
                + ChildAggregateInstead + ".");
            return true;
        }

        var current = source.UpdateQueryExpression(soql.WithClientOperation(null));
        if (TranslateSelect(current, Expression.Lambda(ClientValues.PrepareKey(keySelector.Body, row), row)) is not { QueryExpression: SoqlExpression projected } key)
        {
            return true;
        }

        // OrderBy replaces the ordering, unless it defines a page read before (Take(10).OrderBy(...)), sorted on the client.
        if (!thenBy && !projected.HasLimitOrOffset)
        {
            projected = projected.WithOrderings([]);
        }

        var keyExpression = key.ShaperExpression.Type.IsValueType ? Expression.Convert(key.ShaperExpression, typeof(object)) : key.ShaperExpression;
        var updated = (operation ?? new SoqlClientOperation(SoqlClientOperationKind.ChildAggregates)) with
        {
            RowOrderings = thenBy ? [..operation!.RowOrderings, (keyExpression, ascending)] : [(keyExpression, ascending)],
            FieldOrderingsFollow = false
        };
        result = WithoutClientSortedFallbacks(current.UpdateQueryExpression(projected.WithClientOperation(updated)));
        return true;
    }
    /// <summary>
    /// The conditions and keys of the children's aggregates as the client evaluates them, as EF Core's relational
    /// providers evaluate the aggregate's SQL: a <c>Min</c>, <c>Max</c> or <c>Average</c> of a non-nullable value
    /// (<c>Max(o =&gt; o.Probability)</c>, which LINQ to Objects throws for without children) as its nullable form, null
    /// for a row without children, so a comparison with it is a lifted one (false for <c>&lt;</c>, <c>&gt;</c>, <c>==</c>,
    /// true for <c>!=</c>) and an ordering by it puts that row first ascending (and last descending); and date/times
    /// compared or ordered in UTC (Salesforce returns UTC, a variable may be local: <c>DateTime.Now</c>), as
    /// <see cref="SoqlClientFilter"/> compares them.
    /// </summary>
    internal static class ClientValues
    {
        private static readonly MethodInfo UtcMethod = typeof(ClientValues).GetMethod(nameof(Utc), [typeof(DateTime)])!;
        private static readonly MethodInfo NullableUtcMethod = typeof(ClientValues).GetMethod(nameof(Utc), [typeof(DateTime?)])!;

        public static DateTime Utc(DateTime value)
            => value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc);

        public static DateTime? Utc(DateTime? value) => value is { } dateTime ? Utc(dateTime) : null;

        /// <summary>Whether every Min/Max/Average of a non-nullable value is compared or ordered by as it is (see <see cref="Prepare"/>).</summary>
        public static bool CanPrepare(Expression expression, ParameterExpression row)
        {
            var rewriter = new Rewriter(row);
            rewriter.Visit(Lift(expression, row) ?? expression);
            return !rewriter.Unprepared;
        }

        public static Expression Prepare(Expression condition, ParameterExpression row) => new Rewriter(row).Visit(condition)!;

        public static Expression PrepareKey(Expression key, ParameterExpression row)
        {
            key = Lift(key, row) ?? new Rewriter(row).Visit(key)!;
            return (System.Nullable.GetUnderlyingType(key.Type) ?? key.Type) != typeof(DateTime)
                ? key
                : Expression.Call(key.Type == typeof(DateTime) ? UtcMethod : NullableUtcMethod, key);
        }

        /// <summary>A non-nullable Min/Max/Average of the children (or a conversion of one) as its nullable form; null for anything else.</summary>
        private static Expression? Lift(Expression expression, ParameterExpression row)
        {
            if (expression is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked, Operand: var operand } convert
                && Lift(operand, row) is { } liftedOperand)
            {
                return Expression.Convert(liftedOperand, NullableOf(convert.Type));
            }

            if (expression is not MethodCallExpression { Method.Name: nameof(Queryable.Min) or nameof(Queryable.Max) or nameof(Queryable.Average) } call
                || !IsChildAggregate(call, row) || !call.Type.IsValueType || System.Nullable.GetUnderlyingType(call.Type) != null)
            {
                return null;
            }

            var type = call.Method.DeclaringType!;
            var source = call.Arguments[0];
            if (call.Arguments.Count == 2)
            {
                var selector = (LambdaExpression)(call.Arguments[1] is UnaryExpression { NodeType: ExpressionType.Quote } quote ? quote.Operand : call.Arguments[1]);
                var nullableSelector = Expression.Lambda(Expression.Convert(selector.Body, NullableOf(selector.ReturnType)), selector.Parameters);
                var element = selector.Parameters[0].Type;
                var method = call.Method.Name == nameof(Queryable.Average)
                    ? Overloads(type, call.Method.Name, 2).Select(m => m.IsGenericMethodDefinition ? m.MakeGenericMethod(element) : m)
                        .Single(m => SelectorReturn(m.GetParameters()[1].ParameterType) == nullableSelector.ReturnType)
                    : Overloads(type, call.Method.Name, 2).Single(m => m.GetGenericArguments().Length == 2).MakeGenericMethod(element, nullableSelector.ReturnType);
                return Expression.Call(method, source, type == typeof(Queryable) ? Expression.Quote(nullableSelector) : nullableSelector);
            }

            // Of the values themselves (a.Opportunities.Select(o => o.Probability).Max()): of them as nullable.
            var valueType = call.Method.GetParameters()[0].ParameterType.GetGenericArguments()[0];
            var value = Expression.Parameter(valueType, "value");
            var toNullable = Expression.Lambda(Expression.Convert(value, NullableOf(valueType)), value);
            var select = Overloads(type, nameof(Queryable.Select), 2)
                .First(m => SelectorReturn(m.GetParameters()[1].ParameterType) is { IsGenericParameter: true } && SelectorArity(m.GetParameters()[1].ParameterType) == 2)
                .MakeGenericMethod(valueType, toNullable.ReturnType);
            var nullableValues = Expression.Call(select, source, type == typeof(Queryable) ? Expression.Quote(toNullable) : toNullable);
            var aggregate = call.Method.Name == nameof(Queryable.Average)
                ? Overloads(type, call.Method.Name, 1).Single(m => !m.IsGenericMethodDefinition && m.GetParameters()[0].ParameterType.GetGenericArguments()[0] == toNullable.ReturnType)
                : Overloads(type, call.Method.Name, 1).Single(m => m.IsGenericMethodDefinition).MakeGenericMethod(toNullable.ReturnType);
            return Expression.Call(aggregate, nullableValues);
        }

        private static IEnumerable<MethodInfo> Overloads(Type type, string name, int parameters)
            => type.GetMethods(BindingFlags.Public | BindingFlags.Static).Where(m => m.Name == name && m.GetParameters().Length == parameters);

        // Expression<Func<T, R>> or Func<T, R>: R, and the Func's arity.
        private static Type SelectorReturn(Type parameter) => FuncOf(parameter).GetGenericArguments()[^1];

        private static int SelectorArity(Type parameter) => FuncOf(parameter).GetGenericArguments().Length;

        private static Type FuncOf(Type parameter)
            => parameter.IsGenericType && parameter.GetGenericTypeDefinition() == typeof(Expression<>) ? parameter.GetGenericArguments()[0] : parameter;

        private static Type NullableOf(Type type)
            => type.IsValueType && System.Nullable.GetUnderlyingType(type) == null ? typeof(Nullable<>).MakeGenericType(type) : type;

        private sealed class Rewriter(ParameterExpression row) : ExpressionVisitor
        {
            public bool Unprepared { get; private set; }

            public override Expression? Visit(Expression? node)
            {
                if (node != null && IsChildAggregate(node, row))
                {
                    // Not inside a comparison: computed with, where it would throw for a row without children.
                    if (Lift(node, row) != null)
                    {
                        Unprepared = true;
                    }

                    return node;
                }

                return base.Visit(node);
            }

            protected override Expression VisitBinary(BinaryExpression node)
            {
                if (node.NodeType is not (ExpressionType.GreaterThan or ExpressionType.GreaterThanOrEqual or ExpressionType.LessThan
                    or ExpressionType.LessThanOrEqual or ExpressionType.Equal or ExpressionType.NotEqual))
                {
                    return base.VisitBinary(node);
                }

                var (left, right) = (Lift(node.Left, row), Lift(node.Right, row));
                var leftOperand = left ?? Visit(node.Left)!;
                var rightOperand = right ?? Visit(node.Right)!;
                if (left != null || right != null)
                {
                    leftOperand = ToNullable(leftOperand);
                    rightOperand = ToNullable(rightOperand);
                }

                if ((System.Nullable.GetUnderlyingType(leftOperand.Type) ?? leftOperand.Type) == typeof(DateTime)
                    && (System.Nullable.GetUnderlyingType(rightOperand.Type) ?? rightOperand.Type) == typeof(DateTime))
                {
                    leftOperand = Expression.Call(leftOperand.Type == typeof(DateTime) ? UtcMethod : NullableUtcMethod, leftOperand);
                    rightOperand = Expression.Call(rightOperand.Type == typeof(DateTime) ? UtcMethod : NullableUtcMethod, rightOperand);
                }

                return leftOperand == node.Left && rightOperand == node.Right
                    ? node
                    : Expression.MakeBinary(node.NodeType, leftOperand, rightOperand);
            }

            private static Expression ToNullable(Expression expression)
                => NullableOf(expression.Type) == expression.Type ? expression : Expression.Convert(expression, NullableOf(expression.Type));
        }
    }
}
