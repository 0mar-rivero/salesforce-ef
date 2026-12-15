using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.TestUtilities;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;
using Sussman.EntityFrameworkCore.Salesforce.Query.Expressions;
using Sussman.EntityFrameworkCore.Salesforce.Query.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;

namespace Sussman.EntityFrameworkCore.Salesforce.TestUtilities;

/// <summary>
/// Evaluates translated SOQL queries against in-memory data with SOQL semantics (case-insensitive strings,
/// SOQL null rules, nulls first when ascending), and returns records in the REST API's JSON format. Lets the EF Core
/// specification tests check query results without a Salesforce org.
/// </summary>
public class InMemorySoqlExecutor(ISetSource data) : ISalesforceQueryExecutor
{
    private static readonly MethodInfo SetMethod = typeof(ISetSource).GetMethod(nameof(ISetSource.Set))!;

    public Task<SalesforceQueryResult> ExecuteAsync(
        SoqlBatch batch,
        IReadOnlyDictionary<string, object?> parameterValues,
        CancellationToken cancellationToken)
    {
        // As the REST API's requests are canceled.
        cancellationToken.ThrowIfCancellationRequested();

        var soql = batch.Query;
        if (soql.IsRaw)
        {
            throw new NotSupportedException("FromSoql queries can't be evaluated in memory.");
        }

        var evaluator = new Evaluator(this, parameterValues);
        var rows = evaluator.Filter(Rows(soql.EntityType), soql.Predicate).ToList();

        if (soql.IsCount)
        {
            return Task.FromResult(new SalesforceQueryResult(rows.Count, true, null, []));
        }

        List<JsonElement> records;
        if (soql.IsAggregate)
        {
            var groups = soql.GroupBy.Count == 0
                ? [rows]
                : rows.GroupBy(r => new GroupKey(soql.GroupBy.Select(f => evaluator.Value(f, r)).ToArray())).Select(g => g.ToList()).ToList();

            var results = groups
                .Where(g => soql.Having == null || evaluator.Test(soql.Having, g[0], g))
                .Select(g => (Group: g, Row: g.Count > 0 ? g[0] : null))
                .ToList();
            results = evaluator.Order(results, soql.Orderings, r => r.Row, r => r.Group).ToList();
            records = Page(results, soql, evaluator).Select(r => evaluator.ToRecord(soql.Projection, r.Row, r.Group)).ToList();
        }
        else
        {
            var ordered = evaluator.Order(rows.Select(r => (Group: (List<object>?)null, Row: (object?)r)).ToList(), soql.Orderings, r => r.Row, _ => null);
            records = Page(ordered, soql, evaluator).Select(r => evaluator.ToRecord(soql.Projection, r.Row!, null)).ToList();
        }

        return Task.FromResult(new SalesforceQueryResult(records.Count, true, null, records));
    }

    private static IEnumerable<T> Page<T>(IEnumerable<T> rows, SoqlExpression soql, Evaluator evaluator)
    {
        if (soql.Offset != null)
        {
            rows = rows.Skip(Convert.ToInt32(evaluator.Integer(soql.Offset)));
        }

        if (soql.Limit != null)
        {
            rows = rows.Take(Convert.ToInt32(evaluator.Integer(soql.Limit)));
        }

        return rows;
    }

    private IEnumerable<object> Rows(IEntityType entityType)
        => ((IEnumerable)SetMethod.MakeGenericMethod(entityType.ClrType).Invoke(data, null)!).Cast<object>();

    private sealed class GroupKey(object?[] values)
    {
        private readonly object?[] _values = values;

        public override bool Equals(object? obj)
            => obj is GroupKey other && _values.Zip(other._values).All(p => Evaluator.AreEqual(p.First, p.Second));

        public override int GetHashCode()
            => _values.Aggregate(0, (hash, v) => HashCode.Combine(hash, v is string s ? s.ToUpperInvariant().GetHashCode() : v?.GetHashCode() ?? 0));
    }

    private sealed class Evaluator(InMemorySoqlExecutor executor, IReadOnlyDictionary<string, object?> parameters)
    {
        public IEnumerable<object> Filter(IEnumerable<object> rows, SoqlNode? predicate)
            => predicate == null ? rows : rows.Where(r => Test(predicate, r, null));

        public bool Test(SoqlNode node, object? row, List<object>? group)
            => node switch
            {
                SoqlBool b => b.Value,
                SoqlBoolParameter p => parameters[p.Parameter.Name] is true,
                SoqlBoolValue v => SalesforceQuerySqlGenerator.ResolveValue(new SoqlValue(v.Value, null), parameters) is true,
                SoqlBinary { Operator: "AND" } and => Test(and.Left, row, group) && Test(and.Right, row, group),
                SoqlBinary { Operator: "OR" } or => Test(or.Left, row, group) || Test(or.Right, row, group),
                SoqlNot not => !Test(not.Operand, row, group),
                SoqlBinary comparison => Compare(comparison.Operator, Value((SoqlField)comparison.Left, row, group), Operand(comparison.Right)),
                SoqlLike like => Like(like, Value(like.Field, row, group)),
                SoqlIn @in => In(Value(@in.Field, row, group), @in.Values.Select(v => SalesforceQuerySqlGenerator.ResolveValue(v, parameters))),
                SoqlInParameter inParameter => In(Value(inParameter.Field, row, group), SalesforceQuerySqlGenerator.ResolveCollection(inParameter, parameters)),
                SoqlSemiJoin semiJoin => SemiJoin(semiJoin, row) != semiJoin.Negated,
                _ => throw new NotSupportedException($"In-memory evaluation of '{node.GetType().Name}' is not supported.")
            };

        private object? Operand(SoqlNode node)
            => node switch
            {
                SoqlValue value => SalesforceQuerySqlGenerator.ResolveValue(value, parameters),
                _ => throw new NotSupportedException($"In-memory evaluation of '{node.GetType().Name}' is not supported.")
            };

        public long Integer(System.Linq.Expressions.Expression expression)
            => Convert.ToInt64(SalesforceQuerySqlGenerator.ResolveValue(new SoqlValue(expression, null), parameters), CultureInfo.InvariantCulture);

        private static bool Compare(string op, object? left, object? right)
        {
            if (op is "=" or "!=")
            {
                return AreEqual(left, right) == (op == "=");
            }

            // SOQL range comparisons with null are false.
            if (left == null || right == null)
            {
                return false;
            }

            var comparison = CompareValues(left, right);
            return op switch
            {
                "<" => comparison < 0,
                "<=" => comparison <= 0,
                ">" => comparison > 0,
                ">=" => comparison >= 0,
                _ => throw new NotSupportedException(op)
            };
        }

        private bool Like(SoqlLike like, object? value)
        {
            // The pattern can be a query parameter (StartsWith(prefix)).
            if (value is not string text || SalesforceQuerySqlGenerator.ResolveValue(like.Pattern, parameters) is not string pattern)
            {
                return false;
            }

            return like.Kind switch
            {
                SoqlLikeKind.StartsWith => text.StartsWith(pattern, StringComparison.OrdinalIgnoreCase),
                SoqlLikeKind.EndsWith => text.EndsWith(pattern, StringComparison.OrdinalIgnoreCase),
                SoqlLikeKind.Contains => text.Contains(pattern, StringComparison.OrdinalIgnoreCase),
                // EF.Functions.Like: % any characters, _ one; \%, \_ and \\ are the characters themselves.
                _ => Regex.IsMatch(
                    text,
                    "^" + string.Concat(Regex.Matches(pattern, @"\\[%_\\]|%|_|\\|[^%_\\]+").Select(m => m.Value switch
                    {
                        "%" => ".*",
                        "_" => ".",
                        @"\%" or @"\_" or @"\\" => Regex.Escape(m.Value[1..]),
                        _ => Regex.Escape(m.Value)
                    })) + "$",
                    RegexOptions.IgnoreCase | RegexOptions.Singleline)
            };
        }

        // As in Salesforce (verified against an org): a null in the list matches a null.
        private static bool In(object? value, IEnumerable<object?> values)
            => values.Any(v => AreEqual(value, v));

        // As in Salesforce (verified against an org): a null matches a null among the inner query's values.
        private bool SemiJoin(SoqlSemiJoin semiJoin, object? row)
        {
            var outer = Value(semiJoin.Field, row, null);
            var child = semiJoin.Subquery;
            return Filter(executor.Rows(child.EntityType), child.Predicate)
                .Any(r => AreEqual(outer, Value(child.Projection[0], r, null)));
        }

        public static bool AreEqual(object? left, object? right)
            => left == null || right == null
                ? left == null && right == null
                : CompareValues(left, right) == 0;

        private static int CompareValues(object left, object right)
        {
            if (left is string l && right is string r)
            {
                // SOQL compares strings case-insensitively.
                return string.Compare(l, r, StringComparison.OrdinalIgnoreCase);
            }

            if (IsNumber(left) && IsNumber(right))
            {
                return Convert.ToDecimal(left, CultureInfo.InvariantCulture).CompareTo(Convert.ToDecimal(right, CultureInfo.InvariantCulture));
            }

            if (left is Enum || right is Enum)
            {
                return string.Compare(
                    Convert.ToString(Format(left), CultureInfo.InvariantCulture),
                    Convert.ToString(Format(right), CultureInfo.InvariantCulture),
                    StringComparison.OrdinalIgnoreCase);
            }

            return Comparer.Default.Compare(left, right);
        }

        private static bool IsNumber(object value)
            => value is byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal;

        public IEnumerable<T> Order<T>(List<T> rows, IReadOnlyList<SoqlOrdering> orderings, Func<T, object?> row, Func<T, List<object>?> group)
        {
            if (orderings.Count == 0)
            {
                return rows;
            }

            IOrderedEnumerable<T>? ordered = null;
            foreach (var ordering in orderings)
            {
                // SOQL defaults: NULLS FIRST ascending, NULLS LAST descending.
                var comparer = Comparer<object?>.Create((a, b) =>
                    a == null ? b == null ? 0 : -1 : b == null ? 1 : CompareValues(a, b));
                Func<T, object?> key = r => Value(ordering.Field, row(r), group(r));

                ordered = ordered == null
                    ? ordering.IsAscending ? rows.OrderBy(key, comparer) : rows.OrderByDescending(key, comparer)
                    : ordering.IsAscending ? ordered.ThenBy(key, comparer) : ordered.ThenByDescending(key, comparer);
            }

            return ordered!;
        }

        public object? Value(SoqlField field, object? row, List<object>? group = null)
        {
            if (field.IsAggregate)
            {
                var values = (group ?? []).Select(r => Value(field with { Function = null, IsAggregate = false }, r)).Where(v => v != null).ToList();
                return field.Function switch
                {
                    "COUNT" => values.Count,
                    "SUM" => values.Count == 0 ? null : values.Sum(v => Convert.ToDecimal(v, CultureInfo.InvariantCulture)),
                    "AVG" => values.Count == 0 ? null : values.Average(v => Convert.ToDecimal(v, CultureInfo.InvariantCulture)),
                    "MIN" => values.Count == 0 ? null : values.Min(Comparer<object?>.Create((a, b) => CompareValues(a!, b!))),
                    "MAX" => values.Count == 0 ? null : values.Max(Comparer<object?>.Create((a, b) => CompareValues(a!, b!))),
                    _ => throw new NotSupportedException(field.Function)
                };
            }

            if (row == null)
            {
                return null;
            }

            var value = field.Property != null
                ? ReadProperty(field.Property, row)
                : FindPropertyByField(field, row);

            return field.Function switch
            {
                null => value,
                "CALENDAR_YEAR" => DatePart(value, d => d.Year),
                "CALENDAR_MONTH" => DatePart(value, d => d.Month),
                "DAY_IN_MONTH" => DatePart(value, d => d.Day),
                "DAY_IN_YEAR" => DatePart(value, d => d.DayOfYear),
                "HOUR_IN_DAY" => DatePart(value, d => d.Hour),
                "DAY_ONLY" => value is DateTime dt ? DateOnly.FromDateTime(dt) : value is DateTimeOffset dto ? DateOnly.FromDateTime(dto.UtcDateTime) : value,
                _ => throw new NotSupportedException(field.Function)
            };
        }

        private static object? FindPropertyByField(SoqlField field, object row)
        {
            // Function and aggregate items (e.g. CALENDAR_YEAR(OrderDate)) don't carry the property; find it by field
            // name, which matches the CLR property name in the test models.
            var entityProperty = row.GetType().GetProperty(field.Name);
            return entityProperty?.GetValue(row);
        }

        private static object? DatePart(object? value, Func<DateTime, int> part)
            => value switch
            {
                DateTime dt => part(dt),
                DateTimeOffset dto => part(dto.UtcDateTime),
                DateOnly d => part(d.ToDateTime(TimeOnly.MinValue)),
                _ => null
            };

        private static object? ReadProperty(IProperty property, object row)
        {
            if (property.DeclaringType.ClrType.IsInstanceOfType(row) is false)
            {
                throw new NotSupportedException($"Relationship paths can't be evaluated in memory ('{property.Name}').");
            }

            var value = property.PropertyInfo?.GetValue(row) ?? property.FieldInfo?.GetValue(row);
            var converter = property.GetTypeMapping().Converter;
            return value != null && converter != null ? converter.ConvertToProvider(value) : value;
        }

        public JsonElement ToRecord(IReadOnlyList<SoqlField> projection, object? row, List<object>? group)
        {
            var record = new JsonObject();
            foreach (var field in projection)
            {
                if (field.Subquery != null)
                {
                    throw new NotSupportedException("Child relationship subqueries can't be evaluated in memory.");
                }

                var value = Value(field, field.IsAggregate ? null : row, group);
                Set(record, field.ResultName.Split('.'), value == null ? null : JsonValue.Create(Format(value)));
            }

            return JsonSerializer.SerializeToElement(record);
        }

        private static void Set(JsonObject record, string[] path, JsonNode? value)
        {
            for (var i = 0; i < path.Length - 1; i++)
            {
                if (record[path[i]] is not JsonObject inner)
                {
                    record[path[i]] = inner = new JsonObject();
                }

                record = inner;
            }

            record[path[^1]] = value;
        }

        /// <summary>Formats a value the way the Salesforce REST API returns it.</summary>
        public static object? Format(object value)
            => value switch
            {
                DateTime dt => DateTime.SpecifyKind(dt, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'+0000'", CultureInfo.InvariantCulture),
                DateTimeOffset dto => dto.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'+0000'", CultureInfo.InvariantCulture),
                DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                TimeOnly t => SalesforceQuerySqlGenerator.FormatTime(t),
                TimeSpan ts => SalesforceQuerySqlGenerator.FormatTime(ts),
                Enum e => SalesforcePicklist.ToStoreValue(e),
                char c => c.ToString(),
                Guid g => g.ToString(),
                _ => value
            };
    }
}
