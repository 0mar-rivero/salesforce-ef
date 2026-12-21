using System.Globalization;
using Microsoft.EntityFrameworkCore.Storage;
using Sussman.EntityFrameworkCore.Salesforce.Query.Expressions;

namespace Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

/// <summary>
/// Conditional aggregates of a group (<c>g.Count(o =&gt; o.IsWon)</c>, <c>g.Sum(o =&gt; o.IsWon ? o.Amount : 0)</c>,
/// <c>g.Where(o =&gt; o.Amount &gt; 1000).Max(o =&gt; o.CloseDate)</c>), which SOQL can't compute in the groups' query: its
/// aggregates take no condition, there's no <c>CASE</c>, and <c>GROUP BY</c> takes fields, not comparisons. Each
/// condition is one more query of the groups, whose <c>WHERE</c> adds it
/// (<c>SELECT AccountId, COUNT(Id) FROM Opportunity WHERE IsWon = true GROUP BY AccountId</c>), so Salesforce evaluates
/// the condition and computes every aggregate; the client only joins each group with its row of that query by the key
/// (a group without one has no rows that match: a count of 0, a sum of 0, a null minimum). The fields are marked with
/// <see cref="SoqlField.Condition"/>, not selected by the groups' own query, and filled in its value buffers
/// (<see cref="Fill"/>) before they're filtered, sorted and paged on the client when that's by them
/// (<see cref="SoqlClientOperationKind.ConditionalGroups"/>, <see cref="Apply"/>).
/// </summary>
public static class SoqlConditionalAggregates
{
    /// <summary>Whether the query reads conditional aggregates from other queries.</summary>
    public static bool Has(SoqlExpression soql)
        => soql is { IsCount: false, CountsRows: false, IsRaw: false, IsSearch: false } && soql.Projection.Any(f => f.Condition != null);

    /// <summary>
    /// One query of the groups per condition: the groups' query without its <c>HAVING</c>, ordering and page, with the
    /// condition added to its <c>WHERE</c>, selecting the key's fields and the aggregates under that condition; with the
    /// indexes of the groups' value buffers those aggregates fill.
    /// </summary>
    public static IReadOnlyList<ConditionQuery> Queries(SoqlExpression soql)
    {
        var generator = new SalesforceQuerySqlGenerator();
        var keys = soql.GroupBy.Select(g => soql.Projection.First(f => !f.IsAggregate && f.Condition == null && Same(f, g))).ToList();
        var queries = new List<ConditionQuery>();
        var byCondition = new Dictionary<string, (SoqlNode Condition, List<int> Slots)>(StringComparer.Ordinal);
        for (var i = 0; i < soql.Projection.Count; i++)
        {
            if (soql.Projection[i].Condition is not { } condition)
            {
                continue;
            }

            // The same condition written twice (in the Select and a filter) is one query; told apart by its text.
            var text = generator.Generate(soql.WithProjection([], []).WithClientOperation(null).WithoutHaving().WithOrderings([]).ReplacePredicate(condition));
            if (!byCondition.TryGetValue(text, out var entry))
            {
                byCondition[text] = entry = (condition, []);
            }

            entry.Slots.Add(i);
        }

        foreach (var (condition, slots) in byCondition.Values)
        {
            var projection = keys.Concat(slots.Select(s => soql.Projection[s] with { Condition = null })).ToList();
            var query = soql.WithProjection(projection, [])
                .WithClientOperation(null)
                .WithOrderings([])
                .WithLimit(null)
                .WithOffset(null)
                .WithoutHaving()
                .ReplacePredicate(soql.Predicate is { } own ? new SoqlBinary("AND", own, condition) : condition);
            queries.Add(new ConditionQuery(query, keys.Count, slots));
        }

        return queries;
    }

    /// <summary>The indexes of the group's key fields in its value buffers.</summary>
    public static int[] KeyIndexes(SoqlExpression soql)
        => soql.GroupBy.Select(g => IndexOf(soql, g)).ToArray();

    private static int IndexOf(SoqlExpression soql, SoqlField groupField)
    {
        for (var i = 0; i < soql.Projection.Count; i++)
        {
            if (soql.Projection[i] is { IsAggregate: false, Condition: null } f && Same(f, groupField))
            {
                return i;
            }
        }

        throw new InvalidOperationException($"The grouped field {groupField.Expression} isn't selected, so conditional aggregates can't be joined with its groups.");
    }

    private static bool Same(SoqlField field, SoqlField groupField)
        => string.Equals(field.Expression, groupField.Expression, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The groups' value buffers with their conditional aggregates read from <paramref name="results"/> (each condition's
    /// query's rows, in <see cref="Queries"/>' order), joined by the key's values, compared as Salesforce's
    /// <c>GROUP BY</c> compares them (text ignoring the case of ASCII letters).
    /// </summary>
    public static List<ValueBuffer> Fill(
        SoqlExpression soql, IReadOnlyList<ConditionQuery> queries, IReadOnlyList<IReadOnlyList<ValueBuffer>> results, IEnumerable<ValueBuffer> groups)
    {
        var keyIndexes = KeyIndexes(soql);
        var lookups = new List<Dictionary<object?[], ValueBuffer>>();
        for (var q = 0; q < queries.Count; q++)
        {
            var lookup = new Dictionary<object?[], ValueBuffer>(KeyComparer.Instance);
            foreach (var row in results[q])
            {
                lookup.TryAdd(Enumerable.Range(0, queries[q].KeyCount).Select(i => row[i]).ToArray(), row);
            }

            lookups.Add(lookup);
        }

        var filled = new List<ValueBuffer>();
        foreach (var group in groups)
        {
            var values = new object?[soql.Projection.Count];
            for (var i = 0; i < values.Length; i++)
            {
                values[i] = group[i];
            }

            var key = keyIndexes.Select(i => group[i]).ToArray();
            for (var q = 0; q < queries.Count; q++)
            {
                var matched = lookups[q].TryGetValue(key, out var row);
                for (var s = 0; s < queries[q].Slots.Count; s++)
                {
                    var slot = queries[q].Slots[s];
                    // No row matches: a count of 0; the other aggregates of no rows are null (a Sum read as 0).
                    values[slot] = matched
                        ? row[queries[q].KeyCount + s]
                        : soql.Projection[slot].Function == "COUNT" ? Convert.ChangeType(0, soql.Projection[slot].ProviderClrType, CultureInfo.InvariantCulture) : null;
                }
            }

            filled.Add(new ValueBuffer(values));
        }

        return filled;
    }

    /// <summary>
    /// The groups filtered, sorted (stably, over the order they were read in) and paged on the client
    /// (<see cref="SoqlClientOperationKind.ConditionalGroups"/>), by counts and sums as LINQ reads them (a sum of nulls is 0).
    /// </summary>
    public static IEnumerable<ValueBuffer> Apply(
        SoqlExpression soql, SoqlClientOperation operation, List<ValueBuffer> groups, IReadOnlyDictionary<string, object?> parameters)
    {
        IEnumerable<ValueBuffer> result = groups.Where(g => operation.GroupFilters.All(f => Test(soql, f, g, parameters)));
        if (operation.GroupOrderings.Count > 0)
        {
            var orderings = operation.GroupOrderings;
            var ordered = orderings[0].IsAscending
                ? result.OrderBy(g => Number(soql, orderings[0].Field, g))
                : result.OrderByDescending(g => Number(soql, orderings[0].Field, g));
            foreach (var ordering in orderings.Skip(1))
            {
                ordered = ordering.IsAscending
                    ? ordered.ThenBy(g => Number(soql, ordering.Field, g))
                    : ordered.ThenByDescending(g => Number(soql, ordering.Field, g));
            }

            result = ordered;
        }

        if (operation.GroupOffset is { } offset)
        {
            result = result.Skip(Integer(offset, parameters));
        }

        if (operation.GroupLimit is { } limit)
        {
            result = result.Take(Integer(limit, parameters));
        }

        return result;
    }

    private static int Integer(System.Linq.Expressions.Expression value, IReadOnlyDictionary<string, object?> parameters)
        => Convert.ToInt32(SalesforceQuerySqlGenerator.ResolveValue(new SoqlValue(value, null), parameters), CultureInfo.InvariantCulture);

    /// <summary>
    /// Whether a condition can be evaluated on the client by <see cref="Apply"/>: comparisons of counts and sums with
    /// values (constants or parameters), combined with AND, OR and NOT. Null when it can, otherwise what can't.
    /// </summary>
    public static SoqlNode? Blocker(SoqlNode node)
        => node switch
        {
            SoqlBool or SoqlBoolParameter or SoqlBoolValue => null,
            SoqlBinary { Operator: "AND" or "OR" } logical => Blocker(logical.Left) ?? Blocker(logical.Right),
            SoqlNot not => Blocker(not.Operand),
            SoqlSumComparison sum => Blocker(sum.Comparison),
            SoqlBinary { Operator: "=" or "!=" or "<" or "<=" or ">" or ">=", Left: SoqlField field, Right: SoqlValue } when IsNumber(field) => null,
            SoqlIn @in when IsNumber(@in.Field) => null,
            _ => node
        };

    /// <summary>A count or a sum, which LINQ never reads as null (a sum of nulls is 0).</summary>
    public static bool IsNumber(SoqlField field) => field is { IsAggregate: true, Function: "COUNT" or "SUM" };

    private static decimal Number(SoqlExpression soql, SoqlField field, ValueBuffer group)
        => group[IndexOfField(soql, field)] is { } value ? Convert.ToDecimal(value, CultureInfo.InvariantCulture) : 0m;

    private static int IndexOfField(SoqlExpression soql, SoqlField field)
    {
        for (var i = 0; i < soql.Projection.Count; i++)
        {
            if (soql.Projection[i] == field || (field.Alias != null && soql.Projection[i].Alias == field.Alias))
            {
                return i;
            }
        }

        throw new InvalidOperationException($"The aggregate {field.Expression} isn't selected.");
    }

    private static bool Test(SoqlExpression soql, SoqlNode node, ValueBuffer group, IReadOnlyDictionary<string, object?> parameters)
    {
        switch (node)
        {
            case SoqlBool b:
                return b.Value;
            case SoqlBoolParameter p:
                return parameters.GetValueOrDefault(p.Parameter.Name) is true;
            case SoqlBoolValue v:
                return SalesforceQuerySqlGenerator.ResolveValue(new SoqlValue(v.Value, null), parameters) is true;
            case SoqlBinary { Operator: "AND" } and:
                return Test(soql, and.Left, group, parameters) && Test(soql, and.Right, group, parameters);
            case SoqlBinary { Operator: "OR" } or:
                return Test(soql, or.Left, group, parameters) || Test(soql, or.Right, group, parameters);
            case SoqlNot not:
                return !Test(soql, not.Operand, group, parameters);
            // Sums are never null here (a sum of nulls is 0), so the comparison is the condition, and its negation the opposite.
            case SoqlSumComparison sum:
                return Test(soql, sum.Comparison, group, parameters) != sum.Negated;
            case SoqlBinary { Left: SoqlField field, Right: SoqlValue value } comparison:
                return Compare(Number(soql, field, group), SalesforceQuerySqlGenerator.ResolveValue(value, parameters), comparison.Operator);
            case SoqlIn @in:
                var number = Number(soql, @in.Field, group);
                return @in.Values.Any(v => Compare(number, SalesforceQuerySqlGenerator.ResolveValue(v, parameters), "="));
            default:
                throw new InvalidOperationException($"The condition {node} of conditional aggregates can't be evaluated on the client.");
        }
    }

    // As C# compares a number with a nullable one: a null is equal only to null (never to a count or a sum), and no range holds.
    private static bool Compare(decimal left, object? right, string op)
    {
        if (right == null)
        {
            return op == "!=";
        }

        var comparison = left.CompareTo(Convert.ToDecimal(right, CultureInfo.InvariantCulture));
        return op switch
        {
            "=" => comparison == 0,
            "!=" => comparison != 0,
            "<" => comparison < 0,
            "<=" => comparison <= 0,
            ">" => comparison > 0,
            _ => comparison >= 0
        };
    }

    /// <summary>Key values as Salesforce's GROUP BY compares them: text ignoring the case of ASCII letters.</summary>
    private sealed class KeyComparer : IEqualityComparer<object?[]>
    {
        public static readonly KeyComparer Instance = new();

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
/// A query of the groups' rows that match a condition (see <see cref="SoqlConditionalAggregates.Queries"/>): it selects
/// the key's <paramref name="KeyCount"/> fields, then the aggregates that fill the groups' value buffers at <paramref name="Slots"/>.
/// </summary>
public sealed record ConditionQuery(SoqlExpression Query, int KeyCount, IReadOnlyList<int> Slots);
