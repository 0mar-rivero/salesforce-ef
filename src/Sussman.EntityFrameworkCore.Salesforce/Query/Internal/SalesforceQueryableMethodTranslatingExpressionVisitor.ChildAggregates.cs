using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore.Query;
using Sussman.EntityFrameworkCore.Salesforce.Query.Expressions;

namespace Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

/// <summary>
/// Filters and orderings of the rows by aggregates of their children (<c>Where(a =&gt; a.Contacts.Count &gt; 2)</c>,
/// <c>OrderByDescending(a =&gt; a.Contacts.Count)</c>), which SOQL can't express: no aggregate in a <c>WHERE</c> or
/// <c>ORDER BY</c> of the rows, and no <c>GROUP BY</c> in a semi-join's subquery (checked in an org:
/// <c>Id IN (SELECT AccountId FROM Contact GROUP BY AccountId HAVING COUNT(Id) &gt; 1)</c> is a <c>MALFORMED_QUERY</c>,
/// "missing value at 'GROUP'"). A count compared with 0 or 1 that tests whether there are any children
/// (<c>Count &gt; 0</c>, <c>Count == 0</c>) is <c>Any</c>, a semi-join. Other aggregates are read with the rows, as a
/// projection reads them (the children's subquery, all its pages), and the rows filtered and sorted by them on the client
/// (see <see cref="SoqlClientOperationKind.ChildAggregates"/>), which is exact only when nothing pages the rows after it:
/// only <c>Where</c>, <c>OrderBy</c>/<c>ThenBy</c> and <c>Select</c> can follow.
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

    /// <summary>Why nothing but Where, OrderBy/ThenBy and Select can follow a filter or ordering by children's aggregates.</summary>
    private void ReportAfterChildAggregates()
        => AddTranslationErrorDetails(
            "After a filter or an ordering by an aggregate of the children (Where(a => a.Contacts.Count() > 2), OrderBy(a => a.Contacts.Count())), "
            + "which SOQL can't express, the rows are read with their children's subquery and filtered and sorted on the client, so only Where, "
            + "OrderBy/ThenBy and Select can follow: a page (Skip, Take, First, Single, Last, ElementAt), a count (Count, Any, All, Contains), "
            + "Distinct, GroupBy or an aggregate would need every row read first. Page before the filter, " + ChildAggregateInstead
            + " (Take, Count(), ... of the client sequence).");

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
            if (TranslateSelect(current, Expression.Lambda(client.Aggregate(Expression.AndAlso), row)) is not { } projected)
            {
                return true;
            }

            current = current.UpdateQueryExpression(projected.QueryExpression);
            filters = [..filters, projected.ShaperExpression];
        }

        var updated = (operation ?? new SoqlClientOperation(SoqlClientOperationKind.ChildAggregates)) with { RowFilters = filters };
        result = current.UpdateQueryExpression(((SoqlExpression)current.QueryExpression).WithClientOperation(updated));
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
            result = translated.UpdateQueryExpression(ordered.WithClientOperation(following));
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
        if (TranslateSelect(current, keySelector) is not { QueryExpression: SoqlExpression projected } key)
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
        result = current.UpdateQueryExpression(projected.WithClientOperation(updated));
        return true;
    }
}
