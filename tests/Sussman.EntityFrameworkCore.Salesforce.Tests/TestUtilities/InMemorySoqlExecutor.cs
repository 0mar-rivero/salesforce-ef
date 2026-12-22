using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.TestUtilities;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;
using Sussman.EntityFrameworkCore.Salesforce.Query.Expressions.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Query.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;

namespace Sussman.EntityFrameworkCore.Salesforce.TestUtilities;

/// <summary>
/// Evaluates translated SOQL queries against in-memory data with SOQL semantics (case-insensitive strings,
/// SOQL null rules, nulls first ascending and last descending, as orderings are sent), and returns records in the REST API's JSON format. Lets the EF Core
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

        // As Salesforce rejects them: conditions and orderings on fields marked as not filterable or sortable.
        if (SoqlFieldCapabilities.SalesforceError(soql) is { } error)
        {
            throw new NotSupportedException(error);
        }

        var records = new Evaluator(this, parameterValues, soql.EntityType.Model).Run(soql, Rows(soql.EntityType), out var count);
        return Task.FromResult(new SalesforceQueryResult(count, true, null, records));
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

    private sealed class Evaluator(InMemorySoqlExecutor executor, IReadOnlyDictionary<string, object?> parameters, IModel model)
    {
        private readonly Dictionary<IEntityType, Dictionary<object, object>> _byKey = [];

        /// <summary>The records of a query (or of a child relationship subquery, over one parent's children).</summary>
        public List<JsonElement> Run(SoqlExpression soql, IEnumerable<object> source, out int count)
        {
            // A child subquery's ?? orderings, sorted on the client, as they're sent with these values (SoqlOrdering.SortedOnClient).
            soql = SalesforceQuerySqlGenerator.AsSent(soql, parameters);

            // As Salesforce rejects them.
            if (soql.IsAggregate && soql.Projection.Any(f => f.Subquery != null))
            {
                throw new NotSupportedException("Grouped query cannot use child relationships in the SELECT list.");
            }

            if (soql.Projection.Where(f => f.Subquery != null).GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } twice)
            {
                throw new NotSupportedException($"Cannot follow the same aggregate relationship twice: {twice.Key}.");
            }

            // Checked in an org: a child subquery's OFFSET needs the query to return one record (LIMIT 1).
            if (soql.Projection.Any(f => f.Subquery is { Offset: not null }) && (soql.Limit == null || Convert.ToInt32(Integer(soql.Limit)) != 1))
            {
                throw new NotSupportedException("SOQL OFFSET clause may not appear in a sub-query where the parent query retrieves more than one record.");
            }

            var rows = Filter(source, soql.Predicate).ToList();

            if (soql.IsCount)
            {
                count = rows.Count;
                return [];
            }

            List<JsonElement> records;
            if (soql.IsAggregate)
            {
                var groups = soql.GroupBy.Count == 0
                    ? [rows]
                    : rows.GroupBy(r => new GroupKey(soql.GroupBy.Select(f => Value(f, r)).ToArray())).Select(g => g.ToList()).ToList();

                var results = groups
                    .Where(g => soql.Having == null || Test(soql.Having, g[0], g) == true)
                    .Select(g => (Group: g, Row: g.Count > 0 ? g[0] : null))
                    .ToList();
                results = Order(results, soql.Orderings, r => r.Row, r => r.Group).ToList();
                records = Page(results, soql, this).Select(r => ToRecord(soql, r.Row, r.Group)).ToList();
            }
            else
            {
                var ordered = Order(rows.Select(r => (Group: (List<object>?)null, Row: (object?)r)).ToList(), soql.Orderings, r => r.Row, _ => null);
                records = Page(ordered, soql, this).Select(r => ToRecord(soql, r.Row!, null)).ToList();
            }

            count = records.Count;
            return records;
        }

        public IEnumerable<object> Filter(IEnumerable<object> rows, SoqlNode? predicate)
            => predicate == null ? rows : rows.Where(r => Test(predicate, r, null) == true);

        // As in Salesforce (verified against an org), three-valued: a range comparison of a null number, date, date/time or
        // time is unknown (null), and so are NOT of it and AND / OR as in SQL; text ranges (a null first) and equality are
        // true or false. Only rows that test true are kept.
        public bool? Test(SoqlNode node, object? row, List<object>? group)
            => node switch
            {
                SoqlBool b => b.Value,
                SoqlBoolParameter p => parameters[p.Parameter.Name] is true,
                SoqlBoolValue v => SalesforceQuerySqlGenerator.ResolveValue(new SoqlValue(v.Value, null), parameters) is true,
                SoqlBinary { Operator: "AND" } and => And(Test(and.Left, row, group), Test(and.Right, row, group)),
                SoqlBinary { Operator: "OR" } or => Or(Test(or.Left, row, group), Test(or.Right, row, group)),
                SoqlNot not => !Test(not.Operand, row, group),
                SoqlBinary { Left: SoqlField, Right: SoqlValue } day when SalesforceQuerySqlGenerator.WithinDay(day, parameters) is { } dates
                    => Test(dates, row, group),
                SoqlBinary comparison => Compare(comparison.Operator, Value((SoqlField)comparison.Left, row, group), Operand(comparison.Right),
                    IsText((SoqlField)comparison.Left, comparison.Right)),
                SoqlLike like => Like(like, Value(like.Field, row, group)),
                SoqlIn @in => In(Value(@in.Field, row, group), SalesforceQuerySqlGenerator.ListValues(@in, parameters).Select(v => SalesforceQuerySqlGenerator.ResolveValue(v, parameters))),
                SoqlInParameter inParameter => In(Value(inParameter.Field, row, group), SalesforceQuerySqlGenerator.ResolveCollection(inParameter, parameters)),
                SoqlSemiJoin semiJoin => SemiJoin(semiJoin, row) != semiJoin.Negated,
                SoqlSumComparison sum => SumComparison(sum, Value((SoqlField)sum.Comparison.Left, row, group)),
                _ => throw new NotSupportedException($"In-memory evaluation of '{node.GetType().Name}' is not supported.")
            };

        // LINQ's Sum, as the provider writes the comparison (checked in an org): a group of nulls (a null SUM) is 0, and a
        // comparison with null is false (true for !=); Negated is the opposite.
        private bool SumComparison(SoqlSumComparison node, object? sum)
        {
            var value = Operand(node.Comparison.Right);
            var holds = value == null ? node.Comparison.Operator == "!=" : Compare(node.Comparison.Operator, sum ?? 0m, value, false) == true;
            return holds != node.Negated;
        }

        private object? Operand(SoqlNode node)
            => node switch
            {
                SoqlValue value => SalesforceQuerySqlGenerator.ResolveValue(value, parameters),
                _ => throw new NotSupportedException($"In-memory evaluation of '{node.GetType().Name}' is not supported.")
            };

        public long Integer(System.Linq.Expressions.Expression expression)
            => Convert.ToInt64(SalesforceQuerySqlGenerator.ResolveValue(new SoqlValue(expression, null), parameters), CultureInfo.InvariantCulture);

        private static bool? And(bool? left, bool? right)
            => left == false || right == false ? false : left == null || right == null ? null : true;

        private static bool? Or(bool? left, bool? right)
            => left == true || right == true ? true : left == null || right == null ? null : false;

        /// <summary>A comparison of text (or a picklist), whose ranges put a null first instead of being unknown.</summary>
        private bool IsText(SoqlField field, SoqlNode value)
            => (Nullable.GetUnderlyingType(field.ProviderClrType) ?? field.ProviderClrType) is var type
               && (type == typeof(string) || (type.IsEnum && !field.IsDayInWeek) || type == typeof(char) || type == typeof(Guid) || Operand(value) is string or Enum);

        private static bool? Compare(string op, object? left, object? right, bool isText)
        {
            if (op is "=" or "!=")
            {
                return AreEqual(left, right) == (op == "=");
            }

            // Ranges of a null number, date or date/time are unknown; text sorts a null first.
            if (left == null || right == null)
            {
                // Compared with null (a variable that's null), a number, date or date/time range is false, as the provider
                // sends it; a null field's is unknown.
                if (!isText)
                {
                    return right == null ? false : null;
                }

                var nullComparison = left == null ? right == null ? 0 : -1 : 1;
                return op switch
                {
                    "<" => nullComparison < 0,
                    "<=" => nullComparison <= 0,
                    ">" => nullComparison > 0,
                    ">=" => nullComparison >= 0,
                    _ => throw new NotSupportedException(op)
                };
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

            // A key or a foreign key (CustomerID, which the fixture maps as the Id and lets LIKE through for: a real org rejects
            // LIKE of an Id) with its case, as the Ids it stands for are matched; other text ignoring case, as LIKE matches it.
            var comparison = like.Field.Property?.IsSalesforceReference() == true ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            return like.Kind switch
            {
                SoqlLikeKind.StartsWith => text.StartsWith(pattern, comparison),
                SoqlLikeKind.EndsWith => text.EndsWith(pattern, comparison),
                SoqlLikeKind.Contains => text.Contains(pattern, comparison),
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
                : CompareValues(left, right, equality: true) == 0;

        private static int CompareValues(object left, object right, bool equality = false)
        {
            if (left is string l && right is string r)
            {
                // SOQL's = ignores case; ORDER BY and ranges order text as Salesforce does (SalesforceCollation: ASCII
                // first, its letters ignoring case, then other characters by code point).
                return equality ? string.Compare(l, r, StringComparison.OrdinalIgnoreCase) : SalesforceCollation.Compare(l, r);
            }

            if (IsNumber(left) && IsNumber(right))
            {
                return Convert.ToDecimal(left, CultureInfo.InvariantCulture).CompareTo(Convert.ToDecimal(right, CultureInfo.InvariantCulture));
            }

            if (left is Enum || right is Enum)
            {
                var (leftText, rightText) = (Convert.ToString(Format(left), CultureInfo.InvariantCulture), Convert.ToString(Format(right), CultureInfo.InvariantCulture));
                return equality ? string.Compare(leftText, rightText, StringComparison.OrdinalIgnoreCase) : SalesforceCollation.Compare(leftText, rightText);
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
                // As the provider sends orderings: nulls first ascending (Salesforce's default), and last descending (sent
                // with NULLS LAST for values that can be null; Salesforce's default puts them first, checked in an org).
                var comparer = Comparer<object?>.Create((a, b) =>
                    a == null ? b == null ? 0 : -1 : b == null ? 1 : a is Enum && b is Enum ? Comparer<object>.Default.Compare(a, b) : CompareValues(a, b)); // an enum picklist: the enum's order, as Salesforce sorts picklists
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
                // Counts the rows of a query grouped by the Id; the objects here have no such field.
                if (field is { Function: "COUNT", Name: "SystemModstamp" })
                {
                    return group?.Count ?? 0;
                }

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

            var value = Read(field, row, out _);

            return field.Function switch
            {
                null => value,
                "CALENDAR_YEAR" => DatePart(value, d => d.Year),
                "CALENDAR_MONTH" => DatePart(value, d => d.Month),
                "DAY_IN_MONTH" => DatePart(value, d => d.Day),
                "DAY_IN_YEAR" => DatePart(value, d => d.DayOfYear),
                "DAY_IN_WEEK" => DatePart(value, d => (int)d.DayOfWeek + 1),
                "HOUR_IN_DAY" => DatePart(value, d => d.Hour),
                "DAY_ONLY" => value is DateTime dt ? DateOnly.FromDateTime(dt) : value is DateTimeOffset dto ? DateOnly.FromDateTime(dto.UtcDateTime) : value,
                _ => throw new NotSupportedException(field.Function)
            };
        }

        /// <summary>
        /// A field's value, its path (<c>Customer.City</c>) followed through the parents' lookups, as SOQL does: null when a
        /// parent on the path is missing. <paramref name="missingParent"/> is the index of the first missing parent's
        /// segment, or -1.
        /// </summary>
        private object? Read(SoqlField field, object? row, out int missingParent)
        {
            missingParent = -1;
            if (row == null)
            {
                return null;
            }

            if (field.PolymorphicType != null || field.RecordTypes != null)
            {
                throw new NotSupportedException($"Polymorphic and record type parents can't be evaluated in memory ('{field.Name}').");
            }

            var segments = field.Name.Split('.');
            var current = row;
            var entityType = EntityType(row);
            for (var i = 0; i < segments.Length - 1; i++)
            {
                (current, entityType) = Parent(current, entityType, segments[i]);
                if (current == null)
                {
                    missingParent = i;
                    return null;
                }
            }

            // Function and aggregate items (e.g. CALENDAR_YEAR(OrderDate)) don't carry the property: found by field name.
            var property = field.Property is { DeclaringType: IEntityType declaring } p && declaring.ClrType.IsInstanceOfType(current)
                ? p
                : entityType!.GetProperties().FirstOrDefault(p => string.Equals(p.GetSalesforceFieldName(), segments[^1], StringComparison.OrdinalIgnoreCase))
                  ?? throw new NotSupportedException($"No field '{segments[^1]}' on {entityType.GetSalesforceObjectName()} ('{field.Name}').");
            return ReadProperty(property, current);
        }

        private IEntityType EntityType(object row)
            => model.FindEntityType(row.GetType())
               ?? throw new NotSupportedException($"'{row.GetType().Name}' isn't an entity type of the model.");

        /// <summary>The parent a relationship (<c>Customer</c>) points to: the record whose Id the lookup holds, or null.</summary>
        private (object? Parent, IEntityType? EntityType) Parent(object row, IEntityType entityType, string relationship)
        {
            // Salesforce rejects a relationship the object doesn't have ("Didn't understand relationship").
            var foreignKey = entityType.GetForeignKeys()
                                 .FirstOrDefault(fk => string.Equals(fk.GetSalesforceParentRelationshipName(), relationship, StringComparison.OrdinalIgnoreCase))
                             ?? throw new NotSupportedException($"{entityType.GetSalesforceObjectName()} has no relationship '{relationship}'.");
            var id = RawValue(foreignKey.Properties[0], row);
            if (id == null)
            {
                return (null, null);
            }

            var principal = foreignKey.PrincipalEntityType;
            if (!_byKey.TryGetValue(principal, out var byKey))
            {
                var key = principal.FindPrimaryKey()!.Properties[0];
                _byKey[principal] = byKey = executor.Rows(principal).ToDictionary(r => RawValue(key, r)!);
            }

            return byKey.TryGetValue(id, out var parent) ? (parent, EntityType(parent)) : (null, null);
        }

        /// <summary>
        /// A child relationship subquery (<c>(SELECT ... FROM Orders)</c>): the parent's children, as the REST API nests
        /// them (null when there are none).
        /// </summary>
        private JsonObject? Children(SoqlExpression child, object parent)
        {
            var parentType = EntityType(parent);
            var navigation = parentType.GetNavigations()
                                 .FirstOrDefault(n => n.IsCollection && string.Equals(n.GetSalesforceChildRelationshipName(), child.FromRelationship, StringComparison.OrdinalIgnoreCase))
                             ?? throw new NotSupportedException($"{parentType.GetSalesforceObjectName()} has no child relationship '{child.FromRelationship}'.");
            var foreignKey = navigation.ForeignKey;
            var id = RawValue(foreignKey.PrincipalKey.Properties[0], parent);
            var children = executor.Rows(child.EntityType).Where(r => id != null && Equals(RawValue(foreignKey.Properties[0], r), id));

            var records = Run(child, children, out var count);
            return count == 0
                ? null
                : new JsonObject
                {
                    ["totalSize"] = count,
                    ["done"] = true,
                    ["records"] = new JsonArray(records.Select(r => JsonNode.Parse(r.GetRawText())).ToArray())
                };
        }

        private static object? RawValue(IProperty property, object row)
            => property.PropertyInfo?.GetValue(row) ?? property.FieldInfo?.GetValue(row);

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
            var value = RawValue(property, row);
            var converter = property.GetTypeMapping().Converter;
            return value != null && converter != null ? converter.ConvertToProvider(value) : value;
        }

        private JsonElement ToRecord(SoqlExpression soql, object? row, List<object>? group)
        {
            var record = new JsonObject();
            foreach (var field in soql.Projection)
            {
                if (field.Subquery != null)
                {
                    record[field.ResultName] = row == null ? null : Children(field.Subquery, row);
                    continue;
                }

                var path = field.ResultName.Split('.');
                if (field.IsAggregate || field.Function != null || group != null)
                {
                    var value = Value(field, field.IsAggregate ? null : row, group);
                    Set(record, path, value == null ? null : JsonValue.Create(Format(value)));
                    continue;
                }

                var read = Read(field, row, out var missingParent);
                if (missingParent >= 0)
                {
                    // A missing parent is null, not an object of nulls.
                    Set(record, path[..(missingParent + 1)], null, keep: true);
                    continue;
                }

                Set(record, path, read == null ? null : JsonValue.Create(Format(read)));
            }

            return JsonSerializer.SerializeToElement(record);
        }

        private static void Set(JsonObject record, string[] path, JsonNode? value, bool keep = false)
        {
            for (var i = 0; i < path.Length - 1; i++)
            {
                if (record[path[i]] is not JsonObject inner)
                {
                    record[path[i]] = inner = new JsonObject();
                }

                record = inner;
            }

            if (!keep || !record.ContainsKey(path[^1]))
            {
                record[path[^1]] = value;
            }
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
