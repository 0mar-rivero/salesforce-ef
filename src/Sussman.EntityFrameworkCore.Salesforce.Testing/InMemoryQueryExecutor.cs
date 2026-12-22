using System.Collections;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Sussman.EntityFrameworkCore.Salesforce.Query.Expressions.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Query.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;
using Sussman.Salesforce.Rest;
using Record = Sussman.EntityFrameworkCore.Salesforce.Testing.InMemorySalesforceOrg.Record;
using Sussman.EntityFrameworkCore.Salesforce.Metadata.Internal;

namespace Sussman.EntityFrameworkCore.Salesforce.Testing;

/// <summary>
/// Runs the provider's translated queries against the in-memory org's records, with SOQL's semantics: case-insensitive
/// text, null rules (range comparisons with null are false), nulls first ascending and last descending, as orderings are sent, parent paths and child
/// relationship subqueries through the model's relationships.
/// </summary>
internal sealed class InMemoryQueryExecutor(ISalesforceClient client) : ISalesforceQueryExecutor
{
    private readonly InMemorySalesforceOrg _org = (client as InMemorySalesforceClient)?.Org
                                                  ?? throw new InvalidOperationException(
                                                      "The in-memory query executor needs the in-memory org's client: use UseSalesforceInMemory(org).");

    public Task<SalesforceQueryResult> ExecuteAsync(SoqlBatch batch, IReadOnlyDictionary<string, object?> parameterValues, CancellationToken cancellationToken)
    {
        // As the REST API's requests are canceled.
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<SalesforceQueryResult>(cancellationToken);
        }

        try
        {
            lock (_org.Lock)
            {
                return Task.FromResult(new Evaluator(_org, parameterValues).Run(batch.Query));
            }
        }
        catch (NotSupportedException e)
        {
            return Task.FromException<SalesforceQueryResult>(e);
        }
    }

    public SalesforceQueryResult Execute(SoqlBatch batch, IReadOnlyDictionary<string, object?> parameterValues, CancellationToken cancellationToken)
        => ExecuteAsync(batch, parameterValues, cancellationToken).GetAwaiter().GetResult();

    private sealed class Evaluator(InMemorySalesforceOrg org, IReadOnlyDictionary<string, object?> parameters)
    {
        public SalesforceQueryResult Run(SoqlExpression soql)
        {
            if (soql.IsRaw)
            {
                throw new NotSupportedException(
                    "FromSoql queries can't be evaluated by the in-memory org: compose LINQ over the entity set instead, or test them against a sandbox.");
            }

            if (soql.IsSearch)
            {
                throw new NotSupportedException("Search (SOSL) can't be evaluated by the in-memory org: test it against a sandbox.");
            }

            // As Salesforce rejects them (INVALID_FIELD, MALFORMED_QUERY): conditions and orderings on fields marked with
            // IsSalesforceFilterable/IsSalesforceSortable(false), also in child subqueries, whatever the data.
            if (SoqlFieldCapabilities.SalesforceError(soql) is { } error)
            {
                throw new NotSupportedException(error);
            }

            var rows = Filter(org.RecordsOf(soql.ObjectName, soql.IncludeDeleted), soql).ToList();
            if (soql.IsCount)
            {
                return new SalesforceQueryResult(rows.Count, true, null, []);
            }

            var records = Shape(soql, rows);
            return new SalesforceQueryResult(records.Count, true, null, records);
        }

        /// <summary>The most rows of an aggregate query, which Salesforce returns in one response.</summary>
        internal const int MaxAggregateRows = 2_000;

        private IEnumerable<Record> Filter(IEnumerable<Record> rows, SoqlExpression soql)
            => soql.Predicate == null ? rows : rows.Where(r => Test(soql.Predicate, soql, r, null) == true);

        private List<JsonElement> Shape(SoqlExpression soql, List<Record> rows)
        {
            // A child subquery's ?? orderings, sorted on the client, as they're sent with these values (SoqlOrdering.SortedOnClient).
            soql = SalesforceQuerySqlGenerator.AsSent(soql, parameters);

            // As Salesforce rejects them (MALFORMED_QUERY).
            if (soql.IsAggregate && soql.Projection.Any(f => f.Subquery != null))
            {
                throw new NotSupportedException("Grouped query cannot use child relationships in the SELECT list.");
            }

            if (soql.Projection.Where(f => f.Subquery != null).GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } twice)
            {
                throw new NotSupportedException($"Cannot follow the same aggregate relationship twice: {twice.Key}.");
            }

            // Checked in an org: a child subquery's OFFSET needs the query to return one record (LIMIT 1).
            if (soql.Projection.Any(f => f.Subquery is { Offset: not null }) && (soql.Limit == null || Integer(soql.Limit) != 1))
            {
                throw new NotSupportedException("SOQL OFFSET clause may not appear in a sub-query where the parent query retrieves more than one record.");
            }

            if (soql.IsAggregate)
            {
                var groups = soql.GroupBy.Count == 0 ? [rows] : Groups(soql, rows);
                var results = groups
                    .Where(g => soql.Having == null || Test(soql.Having, soql, g.FirstOrDefault(), g) == true)
                    .Select(g => (Row: g.FirstOrDefault(), Group: (List<Record>?)g))
                    .ToList();
                var page = Page(Order(results, soql), soql).ToList();

                // Checked in an org: an aggregate query isn't paged (queryMore), so one of more rows than a response holds
                // (2,000) fails, whatever its LIMIT says (a LIMIT of 2,000 or less keeps it within one).
                if (page.Count > MaxAggregateRows)
                {
                    throw new Sussman.Salesforce.SalesforceApiException(System.Net.HttpStatusCode.BadRequest,
                        [new Sussman.Salesforce.SalesforceError("EXCEEDED_ID_LIMIT", "Aggregate query does not support queryMore(), use LIMIT to restrict the results to a single batch")], null);
                }

                return page.Select(r => Serialize(soql, r.Row, r.Group)).ToList();
            }

            var ordered = Order(rows.Select(r => (Row: (Record?)r, Group: (List<Record>?)null)).ToList(), soql);
            return Page(ordered, soql).Select(r => Serialize(soql, r.Row, null)).ToList();
        }

        /// <summary>
        /// The groups of <c>GROUP BY</c>; with <c>ROLLUP</c>, also the subtotals over the last fields, then the first ones;
        /// with <c>CUBE</c>, over every combination of them (a <see cref="Subtotal"/>, whose rolled-up fields read as null).
        /// </summary>
        private List<List<Record>> Groups(SoqlExpression soql, List<Record> rows)
        {
            var fields = soql.GroupBy;
            var all = Enumerable.Range(0, fields.Count).ToArray();
            IEnumerable<int[]> sets = soql.GroupByModifier switch
            {
                "ROLLUP" => Enumerable.Range(0, fields.Count + 1).Select(n => all[..(fields.Count - n)]),
                "CUBE" => Enumerable.Range(0, 1 << fields.Count)
                    .Select(mask => all.Where(i => (mask & (1 << i)) == 0).ToArray())
                    .OrderByDescending(kept => kept.Length),
                _ => [all]
            };

            return sets.SelectMany(kept =>
            {
                var rolledUp = all.Except(kept).Select(i => fields[i].Expression).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (kept.Length == 0)
                {
                    return rows.Count == 0 ? [] : new List<List<Record>> { new Subtotal(rows, rolledUp) };
                }

                return rows.GroupBy(r => new GroupKey(kept.Select(i => Value(fields[i], soql, r, null)).ToArray()))
                    .Select(g => rolledUp.Count == 0 ? g.ToList() : new Subtotal(g, rolledUp))
                    .ToList();
            }).ToList();
        }

        /// <summary>A subtotal row's records, and the grouped fields it rolls up (null in it, GROUPING 1).</summary>
        private sealed class Subtotal(IEnumerable<Record> rows, HashSet<string> rolledUp) : List<Record>(rows)
        {
            public HashSet<string> RolledUp { get; } = rolledUp;
        }

        private IEnumerable<T> Page<T>(IEnumerable<T> rows, SoqlExpression soql)
        {
            if (soql.Offset != null)
            {
                rows = rows.Skip((int)Integer(soql.Offset));
            }

            if (soql.Limit != null)
            {
                rows = rows.Take((int)Integer(soql.Limit));
            }

            return rows;
        }

        private long Integer(System.Linq.Expressions.Expression expression)
            => Convert.ToInt64(SalesforceQuerySqlGenerator.ResolveValue(new SoqlValue(expression, null), parameters), CultureInfo.InvariantCulture);

        private List<(Record? Row, List<Record>? Group)> Order(List<(Record? Row, List<Record>? Group)> rows, SoqlExpression soql)
        {
            if (soql.Orderings.Count == 0)
            {
                return rows;
            }

            IOrderedEnumerable<(Record? Row, List<Record>? Group)>? ordered = null;
            foreach (var ordering in soql.Orderings)
            {
                // As the provider sends orderings: nulls first ascending (Salesforce's default), and last descending (sent
                // with NULLS LAST for values that can be null; Salesforce's default puts them first, checked in an org).
                // A picklist mapped to an enum sorts in the enum's order, and one mapped to a string whose values the model
                // lists (IsSalesforcePicklist("Hot", ...)) in theirs, as Salesforce sorts a picklist in its values' order
                // (checked in an org), with values not listed after them (descending, before them: Salesforce sorts values
                // its picklist doesn't have so, checked in an org). Other strings, and an enum mapped to a text field
                // (IsSalesforcePicklist(false)), sort as text.
                // NULLS LAST ascending (NULLS FIRST descending) when the nulls sort as the highest value (SoqlOrdering.NullsHigh).
                // A ?? of a variable (SoqlOrdering.Fallback) is sent as decided with its value (the generator refused it if it's neither).
                var nullsHigh = ordering.NullsHigh
                                || (ordering.Fallback is { } fallback && ParameterValueExpression.Evaluate(fallback, parameters) is { } value
                                    && SoqlClientSort.IsBeyondValues(ordering.Field, value) == true);
                var field = ordering.Field is { Function: null, IsAggregate: false } ? ordering.Field : null;
                // Ids and lookups case-sensitively, code unit by code unit, as Salesforce orders them (seen in an org:
                // ...cZAAR before ...cfAAB), not as text.
                var ordinal = field?.Property?.IsSalesforceReference() == true;
                var comparer = Comparer<object?>.Create((a, b) => a == null ? b == null ? 0 : nullsHigh ? 1 : -1 : b == null ? nullsHigh ? -1 : 1
                    : ordinal && a is string left && b is string right ? string.CompareOrdinal(left, right) : CompareOrderValues(a, b));
                var picklist = field == null ? null : OrderedEnumType(field.Property);
                var listed = field?.Property?.GetSalesforcePicklistValues() is { } values ? new SalesforcePicklistOrder(values) : null;
                object? Key((Record? Row, List<Record>? Group) r)
                    => Value(ordering.Field, soql, r.Row, r.Group) is var value && value is string text
                        ? picklist != null ? SalesforcePicklist.TryFromValue(picklist, text) ?? value
                        : listed?.Position(text) is { } position ? new ListedValue(position)
                        : value
                        : value;
                ordered = ordered == null
                    ? ordering.IsAscending ? rows.OrderBy(Key, comparer) : rows.OrderByDescending(Key, comparer)
                    : ordering.IsAscending ? ordered.ThenBy(Key, comparer) : ordered.ThenByDescending(Key, comparer);
            }

            return ordered!.ToList();
        }

        // --- Conditions ---

        // As in Salesforce (verified against an org), three-valued: a range comparison (<, >, ...) of a null number, date,
        // date/time or time is unknown (null), and so are NOT of it and AND / OR as in SQL; text ranges and equality are
        // true or false. Only rows that test true are kept.
        private bool? Test(SoqlNode node, SoqlExpression soql, Record? row, List<Record>? group)
            => node switch
            {
                SoqlBool b => b.Value,
                SoqlBoolParameter p => parameters.GetValueOrDefault(p.Parameter.Name) is true,
                SoqlBoolValue v => SalesforceQuerySqlGenerator.ResolveValue(new SoqlValue(v.Value, null), parameters) is true,
                SoqlBinary { Operator: "AND" } and => And(Test(and.Left, soql, row, group), Test(and.Right, soql, row, group)),
                SoqlBinary { Operator: "OR" } or => Or(Test(or.Left, soql, row, group), Test(or.Right, soql, row, group)),
                SoqlNot not => !Test(not.Operand, soql, row, group),
                SoqlBinary { Left: SoqlField, Right: SoqlValue } day when SalesforceQuerySqlGenerator.WithinDay(day, parameters) is { } comparison
                    => Test(comparison, soql, row, group),
                SoqlBinary { Left: SoqlField field, Right: SoqlDateLiteral literal } dated
                    => DateCompare(dated.Operator, Value(field, soql, row, group), Literal(literal)),
                // Ids as Salesforce matches them: with their case, an 18-character Id also by its 15-character form (checked in an org).
                SoqlBinary { Operator: "=" or "!=", Left: SoqlField idField, Right: SoqlValue } idComparison when IsId(idField)
                    => SameId(Value(idField, soql, row, group), Operand(idComparison.Right)) == (idComparison.Operator == "="),
                SoqlBinary { Left: SoqlField field } comparison
                    => Compare(comparison.Operator, Value(field, soql, row, group), Operand(comparison.Right), IsText(field, comparison.Right)),
                SoqlLike like => Like(like, Value(like.Field, soql, row, group)),
                SoqlIn @in when IsId(@in.Field) => @in.Values.Any(v => SameId(Value(@in.Field, soql, row, group), Normalize(SalesforceQuerySqlGenerator.ResolveValue(v, parameters)))),
                SoqlInParameter inParameter when IsId(inParameter.Field)
                    => SalesforceQuerySqlGenerator.ResolveCollection(inParameter, parameters).Any(v => SameId(Value(inParameter.Field, soql, row, group), Normalize(v))),
                SoqlIn @in => In(Value(@in.Field, soql, row, group), SalesforceQuerySqlGenerator.ListValues(@in, parameters).Select(v => Normalize(SalesforceQuerySqlGenerator.ResolveValue(v, parameters)))),
                SoqlInParameter inParameter => In(Value(inParameter.Field, soql, row, group),
                    SalesforceQuerySqlGenerator.ResolveCollection(inParameter, parameters).Select(Normalize)),
                SoqlInLiterals idLiterals when IsId(idLiterals.Field)
                    => idLiterals.Literals.Any(l => SameId(Value(idLiterals.Field, soql, row, group), l == "null" ? null : l.Trim('\''))),
                SoqlInLiterals literals => literals.Literals.Contains(SalesforceQuerySqlGenerator.FormatLiteral(Value(literals.Field, soql, row, group)),
                    StringComparer.OrdinalIgnoreCase),
                SoqlIncludes includes => Includes(includes, Value(includes.Field, soql, row, group) as string),
                SoqlSemiJoin semiJoin => SemiJoin(semiJoin, soql, row) != semiJoin.Negated,
                SoqlPolymorphicComparison polymorphic => Polymorphic(polymorphic, soql, row, group),
                SoqlSumComparison sum => SumComparison(sum, Value((SoqlField)sum.Comparison.Left, soql, row, group)),
                _ => throw new NotSupportedException($"The in-memory org can't evaluate the condition '{node.GetType().Name}'.")
            };

        // An Id or a lookup (a key, a foreign key, marked, or a field named as Salesforce's lookups are), stored as text.
        private static bool IsId(SoqlField field)
            => field is { Function: null, IsAggregate: false }
               && (Nullable.GetUnderlyingType(field.ProviderClrType) ?? field.ProviderClrType) == typeof(string)
               && (field.Property is { } property ? property.IsSalesforceReference() : field.Name.EndsWith("Id", StringComparison.Ordinal));

        private static bool SameId(object? stored, object? value)
            => stored is string or null && value is string or null ? SalesforceClientText.AreSameId((string?)stored, (string?)value) : AreEqual(stored, value);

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
                SoqlValue value => Normalize(SalesforceQuerySqlGenerator.ResolveValue(value, parameters)),
                SoqlCurrencyLiteral currency => Normalize(SalesforceQuerySqlGenerator.ResolveValue(new SoqlValue(currency.Amount, null), parameters)),
                _ => throw new NotSupportedException($"The in-memory org can't evaluate the value '{node.GetType().Name}'.")
            };

        /// <summary>Query values as stored ones compare: enums as their picklist values, multi-select values joined.</summary>
        private static object? Normalize(object? value)
            => value switch
            {
                Enum e => SalesforcePicklist.ToStoreValue(e),
                IEnumerable<string?> values => SalesforceMultiSelect.Join(values),
                char c => c.ToString(),
                Guid g => g.ToString(),
                _ => value
            };

        private static bool? And(bool? left, bool? right)
            => left == false || right == false ? false : left == null || right == null ? null : true;

        private static bool? Or(bool? left, bool? right)
            => left == true || right == true ? true : left == null || right == null ? null : false;

        /// <summary>A comparison of text (or a picklist), whose ranges put a null first instead of being unknown.</summary>
        private bool IsText(SoqlField field, SoqlNode value)
            => (Nullable.GetUnderlyingType(field.ProviderClrType) ?? field.ProviderClrType) is var type
               && (type == typeof(string) || (type.IsEnum && !field.IsDayInWeek) || type == typeof(char) || type == typeof(Guid)
                   || (value is SoqlValue soqlValue && Operand(soqlValue) is string));

        private static bool? Compare(string op, object? left, object? right, bool isText)
        {
            if (op is "=" or "!=")
            {
                return AreEqual(left, right) == (op == "=");
            }

            if (left == null || right == null)
            {
                // Compared with null (a variable that's null), a number, date or date/time range is false, as the provider
                // sends it; a null field's is unknown.
                if (!isText)
                {
                    return right == null ? false : null;
                }

                // Text sorts a null first (checked in an org: Name < 'M' has the records without a name).
                var nullComparison = left == null ? right == null ? 0 : -1 : 1;
                return op switch
                {
                    "<" => nullComparison < 0,
                    "<=" => nullComparison <= 0,
                    ">" => nullComparison > 0,
                    ">=" => nullComparison >= 0,
                    _ => throw new NotSupportedException($"The in-memory org can't evaluate the operator '{op}'.")
                };
            }

            var comparison = CompareValues(left, right);
            return op switch
            {
                "<" => comparison < 0,
                "<=" => comparison <= 0,
                ">" => comparison > 0,
                ">=" => comparison >= 0,
                _ => throw new NotSupportedException($"The in-memory org can't evaluate the operator '{op}'.")
            };
        }

        private bool Like(SoqlLike like, object? value)
            => value is string text && SalesforceQuerySqlGenerator.ResolveValue(like.Pattern, parameters) is string pattern
               && (like.Kind == SoqlLikeKind.Pattern
                   // % any characters, _ one (of the uppercased text: checked in an org, 'STRA__E' matches Straße).
                   ? SalesforceClientText.MatchesLikePattern(text, pattern)
                   // Ignoring case as Salesforce does (SalesforceCaseMapping): the uppercased text matches the uppercased pattern.
                   : SalesforceClientText.IsLikeOfUppercased(text, Upper(pattern), like.Kind));

        // The constants' uppercased text (SalesforceCaseMapping), computed once for the rows.
        private readonly Dictionary<string, string> _uppercased = new(StringComparer.Ordinal);

        private string Upper(string text)
        {
            if (!_uppercased.TryGetValue(text, out var upper))
            {
                _uppercased[text] = upper = SalesforceCaseMapping.ToUpper(text);
            }

            return upper;
        }

        // As in Salesforce (verified against an org): a null in the list matches a null, so AccountId IN (null, '001...')
        // has the records with no account, and NOT IN (null, ...) doesn't. Text as =, uppercased (the row's once).
        private bool In(object? value, IEnumerable<object?> values)
        {
            if (value is not string text)
            {
                return values.Any(v => AreEqual(value, v));
            }

            var upper = SalesforceCaseMapping.ToUpper(text);
            return values.Any(v => v is string other ? string.Equals(upper, Upper(other), StringComparison.Ordinal) : AreEqual(value, v));
        }

        // INCLUDES ('a', 'b;c'): has a, or has both b and c; EXCLUDES: none of them. Values compared as = compares text (not
        // checked in an org beyond case: a multi-select's values are the picklist's).
        private bool Includes(SoqlIncludes includes, string? stored)
        {
            var selected = (stored ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet(SalesforceCaseMapping.Comparer!);
            var wanted = includes.Values
                .Select(v => SalesforceQuerySqlGenerator.ResolveValue(v, parameters))
                .SelectMany(v => v is IEnumerable items and not string ? items.Cast<object?>() : [v])
                .Select(Normalize)
                .OfType<string>()
                .Where(v => v.Length > 0)
                .ToList();
            var any = wanted.Any(v => v.Split(';').All(selected.Contains));
            return includes.Excludes ? !any : any;
        }

        // As in Salesforce (verified against an org): a null matches a null among the inner query's values, so a null
        // lookup is NOT IN a query of Ids, and the inner query's nulls don't empty a NOT IN as they would in SQL.
        private bool SemiJoin(SoqlSemiJoin semiJoin, SoqlExpression soql, Record? row)
        {
            var outer = Value(semiJoin.Field, soql, row, null);
            var child = semiJoin.Subquery;
            return Filter(org.RecordsOf(child.ObjectName, false), child)
                .Any(r => Value(child.Projection[0], child, r, null) is var inner && (IsId(semiJoin.Field) ? SameId(outer, inner) : AreEqual(outer, inner)));
        }

        // Type = T AND filter, or (for a filter a null satisfies) Type != T OR filter.
        private bool? Polymorphic(SoqlPolymorphicComparison comparison, SoqlExpression soql, Record? row, List<Record>? group)
        {
            var parent = row == null ? null : Follow(row, comparison.Path.Split('.'), soql.EntityType.Model);
            var matches = comparison.RecordTypes != null
                ? parent != null && RecordTypeName(parent) is { } name && comparison.RecordTypes.Contains(name, StringComparer.OrdinalIgnoreCase)
                : parent != null && string.Equals(parent.ObjectName, comparison.Type, StringComparison.OrdinalIgnoreCase);
            return matches
                ? Test(comparison.Comparison, soql, row, group)
                : Compare(comparison.Comparison.Operator, null, Operand(comparison.Value), IsText((SoqlField)comparison.Comparison.Left, comparison.Value));
        }

        // --- Date literals: TODAY, THIS_MONTH, LAST_N_DAYS:30, ... (UTC, from the org's clock) ---

        private (DateTime Start, DateTime End) Literal(SoqlDateLiteral literal)
        {
            var text = (string)SalesforceQuerySqlGenerator.ResolveValue(new SoqlValue(literal.Literal, null), parameters)!;
            var parts = text.ToUpperInvariant().Split(':');
            var today = DateTime.SpecifyKind(org.Now.Date, DateTimeKind.Utc);
            var n = parts.Length > 1 ? int.Parse(parts[1], CultureInfo.InvariantCulture) : 0;
            var week = today.AddDays(-(int)today.DayOfWeek);
            var month = new DateTime(today.Year, today.Month, 1, 0, 0, 0, DateTimeKind.Utc);
            var quarter = new DateTime(today.Year, (today.Month - 1) / 3 * 3 + 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var year = new DateTime(today.Year, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            return parts[0] switch
            {
                "TODAY" => (today, today.AddDays(1)),
                "YESTERDAY" => (today.AddDays(-1), today),
                "TOMORROW" => (today.AddDays(1), today.AddDays(2)),
                "THIS_WEEK" => (week, week.AddDays(7)),
                "LAST_WEEK" => (week.AddDays(-7), week),
                "NEXT_WEEK" => (week.AddDays(7), week.AddDays(14)),
                "THIS_MONTH" => (month, month.AddMonths(1)),
                "LAST_MONTH" => (month.AddMonths(-1), month),
                "NEXT_MONTH" => (month.AddMonths(1), month.AddMonths(2)),
                "THIS_QUARTER" => (quarter, quarter.AddMonths(3)),
                "LAST_QUARTER" => (quarter.AddMonths(-3), quarter),
                "NEXT_QUARTER" => (quarter.AddMonths(3), quarter.AddMonths(6)),
                "THIS_YEAR" => (year, year.AddYears(1)),
                "LAST_YEAR" => (year.AddYears(-1), year),
                "NEXT_YEAR" => (year.AddYears(1), year.AddYears(2)),
                "LAST_N_DAYS" => (today.AddDays(-n), today.AddDays(1)),
                "NEXT_N_DAYS" => (today.AddDays(1), today.AddDays(n + 1)),
                "N_DAYS_AGO" => (today.AddDays(-n), today.AddDays(-n + 1)),
                "LAST_N_MONTHS" => (month.AddMonths(-n), month),
                "NEXT_N_MONTHS" => (month.AddMonths(1), month.AddMonths(n + 1)),
                "LAST_N_YEARS" => (year.AddYears(-n), year),
                "NEXT_N_YEARS" => (year.AddYears(1), year.AddYears(n + 1)),
                _ => throw new NotSupportedException($"The in-memory org doesn't evaluate the date literal {text}.")
            };
        }

        private static bool? DateCompare(string op, object? value, (DateTime Start, DateTime End) range)
        {
            if (value == null)
            {
                // As in Salesforce (checked in an org): = with a date literal is a range, unknown for a null; != has the nulls.
                return op == "!=" ? true : null;
            }

            var date = Date(value) ?? throw new NotSupportedException("The in-memory org compares date literals only with dates and times.");
            var within = date >= range.Start && date < range.End;
            return op switch
            {
                "=" => within,
                "!=" => !within,
                "<" => date < range.Start,
                "<=" => date < range.End,
                ">" => date >= range.End,
                ">=" => date >= range.Start,
                _ => throw new NotSupportedException(op)
            };
        }

        // --- Values ---

        /// <summary>A field of a row, read as its query type (null when the path's parent is missing or of another type).</summary>
        private object? Value(SoqlField field, SoqlExpression soql, Record? row, List<Record>? group)
        {
            if (field.IsAggregate)
            {
                // The values aggregated, as stored (an aggregate's own type, e.g. COUNT's, isn't its input's).
                var plain = field with { Function = null, IsAggregate = false, Alias = null, ProviderClrType = typeof(object) };
                var values = (group ?? []).Select(r => Value(plain, soql, r, null)).Where(v => v != null).ToList();
                return field.Function?.ToUpperInvariant() switch
                {
                    "GROUPING" => group is Subtotal subtotal && subtotal.RolledUp.Contains(plain.Expression) ? 1 : 0,
                    "COUNT" => values.Count,
                    // Text counted with case (checked in an org: COUNT_DISTINCT of Smith and SMITH is 2).
                    "COUNT_DISTINCT" => values.Distinct(new ValueComparer(StringComparer.Ordinal)).Count(),
                    "SUM" => values.Count == 0 ? null : values.Sum(v => Convert.ToDecimal(v, CultureInfo.InvariantCulture)),
                    "AVG" => values.Count == 0 ? null : values.Average(v => Convert.ToDecimal(v, CultureInfo.InvariantCulture)),
                    "MIN" => values.Count == 0 ? null : values.Min(Comparer<object?>.Create((a, b) => CompareValues(a!, b!))),
                    "MAX" => values.Count == 0 ? null : values.Max(Comparer<object?>.Create((a, b) => CompareValues(a!, b!))),
                    _ => throw new NotSupportedException($"The in-memory org doesn't evaluate {field.Function}().")
                };
            }

            if (row == null || field.Subquery != null || (group is Subtotal rolled && rolled.RolledUp.Contains(field.Expression)))
            {
                return null;
            }

            var node = Node(field, soql, row, out _);
            var function = field.Function?.ToUpperInvariant();
            if (function is "TOLABEL" or "FORMAT" or "CONVERTCURRENCY")
            {
                var raw = Read(node, typeof(object));
                return function == "FORMAT" && raw is IFormattable formattable ? formattable.ToString(null, CultureInfo.InvariantCulture) : raw;
            }

            var value = Read(node, function == null ? field.ProviderClrType : typeof(DateTime?));
            return function switch
            {
                null or "CONVERTTIMEZONE" => value,
                "CALENDAR_YEAR" or "FISCAL_YEAR" => Date(value)?.Year,
                "CALENDAR_MONTH" or "FISCAL_MONTH" => Date(value)?.Month,
                "CALENDAR_QUARTER" or "FISCAL_QUARTER" => Date(value) is { } q ? (q.Month - 1) / 3 + 1 : null,
                "DAY_IN_MONTH" => Date(value)?.Day,
                "DAY_IN_WEEK" => Date(value) is { } d ? (int)d.DayOfWeek + 1 : null,
                "DAY_IN_YEAR" => Date(value)?.DayOfYear,
                "WEEK_IN_YEAR" => Date(value) is { } w ? (w.DayOfYear - 1) / 7 + 1 : null,
                "WEEK_IN_MONTH" => Date(value) is { } wm ? (wm.Day - 1) / 7 + 1 : null,
                "HOUR_IN_DAY" => Date(value)?.Hour,
                "DAY_ONLY" => Date(value) is { } day ? DateOnly.FromDateTime(day) : null,
                _ => throw new NotSupportedException($"The in-memory org doesn't evaluate {field.Function}().")
            };
        }

        private static DateTime? Date(object? value)
            => value switch
            {
                DateTime dt => DateTime.SpecifyKind(dt, DateTimeKind.Utc),
                DateTimeOffset dto => dto.UtcDateTime,
                DateOnly d => d.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
                _ => null
            };

        /// <summary>A stored JSON value read as <paramref name="type"/>, as the provider would read it from a response.</summary>
        private static object? Read(JsonNode? node, Type type)
        {
            if (node == null)
            {
                return null;
            }

            var element = JsonSerializer.SerializeToElement(node);
            if (element.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            var target = Nullable.GetUnderlyingType(type) ?? type;
            if (target == typeof(object) || target.IsEnum || SalesforceMultiSelect.IsMultiSelect(target))
            {
                return element.ValueKind switch
                {
                    JsonValueKind.String => element.GetString(),
                    JsonValueKind.Number => element.GetDecimal(),
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => null
                };
            }

            return SalesforceValueReader.ReadValue(element, type);
        }

        /// <summary>The JSON value of a field (its path followed through parents), and the parents it was read through.</summary>
        private JsonNode? Node(SoqlField field, SoqlExpression soql, Record row, out List<Record?> parents)
        {
            var segments = field.Name.Split('.');
            parents = [];
            var current = (Record?)row;
            for (var i = 0; i < segments.Length - 1 && current != null; i++)
            {
                current = Parent(current, segments[i], soql.EntityType.Model);
                parents.Add(current);
            }

            if (current == null)
            {
                return null;
            }

            // A polymorphic parent's field (TYPEOF What WHEN Account): only for a parent of that type.
            if (field.PolymorphicType != null && !string.Equals(current.ObjectName, field.PolymorphicType, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            // A parent mapped to record types: only for one of them.
            if (field.RecordTypes != null && field.RecordTypePath != null
                && (Follow(row, field.RecordTypePath.Split('.'), soql.EntityType.Model) is not { } typed
                    || RecordTypeName(typed) is not { } name || !field.RecordTypes.Contains(name, StringComparer.OrdinalIgnoreCase)))
            {
                return null;
            }

            return current[segments[^1]];
        }

        private Record? Follow(Record row, string[] path, IReadOnlyModel model)
        {
            var current = (Record?)row;
            foreach (var segment in path)
            {
                current = current == null ? null : Parent(current, segment, model);
            }

            return current;
        }

        private string? RecordTypeName(Record record)
            => record["RecordTypeId"]?.GetValueKind() == JsonValueKind.String && org.FindRecord(record["RecordTypeId"]!.GetValue<string>()) is { } type
                ? type["DeveloperName"]?.GetValue<string>()
                : null;

        /// <summary>
        /// The parent a relationship (<c>Account</c>, <c>Parent__r</c>, <c>What</c>) points to: its foreign key field from the
        /// model (the relationship's configured name), else by Salesforce's naming (<c>AccountId</c>, <c>Parent__c</c>).
        /// </summary>
        private Record? Parent(Record row, string relationship, IReadOnlyModel model)
        {
            var foreignKey = model.GetEntityTypes()
                                 .Where(e => string.Equals(e.GetSalesforceObjectName(), row.ObjectName, StringComparison.OrdinalIgnoreCase))
                                 .SelectMany(e => e.GetForeignKeys())
                                 .FirstOrDefault(fk => string.Equals(SafeRelationshipName(fk), relationship, StringComparison.OrdinalIgnoreCase))
                                 ?.Properties[0].GetSalesforceFieldName()
                             ?? (relationship.EndsWith("__r", StringComparison.OrdinalIgnoreCase) ? relationship[..^3] + "__c" : relationship + "Id");
            return row[foreignKey]?.GetValueKind() == JsonValueKind.String && org.FindRecord(row[foreignKey]!.GetValue<string>()) is { IsDeleted: false } parent
                ? parent
                : null;
        }

        private static string? SafeChildRelationshipName(INavigation navigation)
        {
            try
            {
                return navigation.GetSalesforceChildRelationshipName();
            }
            catch (InvalidOperationException)
            {
                return navigation.Name;
            }
        }

        private static string? SafeRelationshipName(IReadOnlyForeignKey foreignKey)
        {
            try
            {
                return foreignKey.GetSalesforceParentRelationshipName();
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }

        // --- Results ---

        private JsonElement Serialize(SoqlExpression soql, Record? row, List<Record>? group)
            => InMemorySalesforceClient.Serialize(ToJson(soql, row, group));

        private JsonObject ToJson(SoqlExpression soql, Record? row, List<Record>? group)
        {
            var record = new JsonObject { ["attributes"] = new JsonObject { ["type"] = soql.IsAggregate ? "AggregateResult" : soql.ObjectName } };
            foreach (var field in soql.Projection)
            {
                if (field.Subquery != null)
                {
                    record[field.Name] = row == null ? null : Children(field.Subquery, soql, row);
                    continue;
                }

                if (field.IsAggregate || field.Function != null || row == null || group is Subtotal)
                {
                    var value = Value(field, soql, row, group);
                    Set(record, field.ResultName.Split('.'), [], value == null ? null : JsonValue.Create(Format(value)));
                    continue;
                }

                var node = Node(field, soql, row, out var parents);
                Set(record, field.ResultName.Split('.'), parents, node?.DeepClone());
            }

            return record;
        }

        /// <summary>
        /// A child relationship subquery (<c>(SELECT ... FROM Contacts)</c>): the children whose foreign key holds the parent's
        /// Id, found from the parent's collection navigation of that relationship name (or the child's key to the parent).
        /// </summary>
        private JsonObject? Children(SoqlExpression child, SoqlExpression parentQuery, Record parent)
        {
            var foreignKey = parentQuery.EntityType.GetNavigations()
                                 .Concat(parentQuery.EntityType.GetDerivedTypes().SelectMany(t => t.GetDeclaredNavigations()))
                                 .FirstOrDefault(n => n.IsCollection && string.Equals(SafeChildRelationshipName(n), child.FromRelationship, StringComparison.OrdinalIgnoreCase))
                                 ?.ForeignKey
                             ?? child.EntityType.GetForeignKeys().FirstOrDefault(fk => fk.PrincipalEntityType.IsAssignableFrom(parentQuery.EntityType))
                             ?? throw new NotSupportedException(
                                 $"The in-memory org can't tell which field of {child.ObjectName} relates it to {parentQuery.ObjectName} ({child.FromRelationship}).");
            var childField = foreignKey.Properties[0].GetSalesforceFieldName();
            var parentField = foreignKey.PrincipalKey.Properties[0].GetSalesforceFieldName();

            var parentValue = parent[parentField]?.ToString();
            var rows = Filter(org.RecordsOf(child.ObjectName, false), child)
                .Where(r => parentValue != null && string.Equals(r[childField]?.ToString(), parentValue, StringComparison.Ordinal))
                .ToList();
            if (rows.Count == 0)
            {
                return null;
            }

            var records = Shape(child, rows);
            return new JsonObject
            {
                ["totalSize"] = records.Count,
                ["done"] = true,
                ["records"] = new JsonArray(records.Select(r => JsonNode.Parse(r.GetRawText())).ToArray())
            };
        }

        /// <summary>Sets <c>Account.Owner.Name</c>: nested objects for the parents (with their type), or null for a missing parent.</summary>
        private static void Set(JsonObject record, string[] path, List<Record?> parents, JsonNode? value)
        {
            for (var i = 0; i < path.Length - 1; i++)
            {
                if (i < parents.Count && parents[i] == null)
                {
                    if (!record.ContainsKey(path[i]))
                    {
                        record[path[i]] = null;
                    }

                    return;
                }

                if (record[path[i]] is not JsonObject inner)
                {
                    inner = new JsonObject();
                    if (i < parents.Count && parents[i] is { } parent)
                    {
                        inner["attributes"] = new JsonObject { ["type"] = parent.ObjectName };
                    }

                    record[path[i]] = inner;
                }

                record = inner;
            }

            record[path[^1]] = value;
        }

        private static object Format(object value)
            => value switch
            {
                DateTime dt => InMemorySalesforceOrg.FormatTimestamp(DateTime.SpecifyKind(dt, DateTimeKind.Utc)),
                DateTimeOffset dto => InMemorySalesforceOrg.FormatTimestamp(dto.UtcDateTime),
                DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                TimeOnly t => SalesforceQuerySqlGenerator.FormatTime(t),
                TimeSpan ts => SalesforceQuerySqlGenerator.FormatTime(ts),
                Enum e => SalesforcePicklist.ToStoreValue(e) ?? "",
                _ => value
            };

        // --- Comparing values ---

        // Text as SOQL's = compares it: ignoring case with full case mapping (SalesforceCaseMapping).
        // That isn't how text is ordered (René = RENÉ, though É sorts before é).
        private static bool AreEqual(object? left, object? right)
            => left == null || right == null ? left == null && right == null : CompareValues(left, right, equality: true) == 0;

        private static int CompareValues(object left, object right, bool equality = false)
        {
            if (left is string l && right is string r)
            {
                return CompareText(l, r, equality);
            }

            if (IsNumber(left) && IsNumber(right))
            {
                return Convert.ToDecimal(left, CultureInfo.InvariantCulture).CompareTo(Convert.ToDecimal(right, CultureInfo.InvariantCulture));
            }

            if (Date(left) is { } leftDate && Date(right) is { } rightDate)
            {
                return leftDate.CompareTo(rightDate);
            }

            if (left is bool lb && right is bool rb)
            {
                return lb.CompareTo(rb);
            }

            return CompareText(Convert.ToString(Format(left), CultureInfo.InvariantCulture) ?? "", Convert.ToString(Format(right), CultureInfo.InvariantCulture) ?? "", equality);
        }

        // Equal as SOQL's = compares text (SalesforceCaseMapping) is 0; otherwise ordered as Salesforce orders text
        // (SalesforceCollation, checked in an org: ASCII first, its letters ignoring case, then other characters by code
        // point), which is also how its ranges (<, >=, ...) compare text (checked in an org).
        private static int CompareText(string left, string right, bool equality)
            => equality ? SalesforceCaseMapping.AreEqual(left, right) ? 0 : 1 : SalesforceCollation.Compare(left, right);

        // An ordering's values: an enum picklist's members in the enum's order, a listed string picklist's values in the
        // list's order (as SalesforcePicklistOrder orders it on the client), and values that match no member (or aren't
        // listed) after them, as Salesforce orders text (SalesforceCollation; descending reverses it all).
        private static int CompareOrderValues(object left, object right)
            => (left, right) switch
            {
                (Enum l, Enum r) => Comparer<object>.Default.Compare(l, r),
                (ListedValue l, ListedValue r) => l.Position.CompareTo(r.Position),
                (Enum or ListedValue, _) => -1,
                (_, Enum or ListedValue) => 1,
                _ => CompareValues(left, right)
            };

        /// <summary>A value of a string picklist the model lists, at its position in the list.</summary>
        private sealed record ListedValue(int Position);

        /// <summary>
        /// The enum a field's property maps to when the field is taken for a picklist, whose order is the picklist's as
        /// far as the model knows it: a non-[Flags] enum read as its picklist values (without a value converter; one with
        /// HasConversion&lt;string&gt;() stores the member names, sorted as text), unless it's marked as mapped to a text
        /// field (IsSalesforcePicklist(false)), which Salesforce sorts as text. The scaffolder maps only picklists to enums.
        /// </summary>
        private static Type? OrderedEnumType(IReadOnlyProperty? property)
            => property != null && property.GetValueConverter() == null && property.GetProviderClrType() == null
               && property.FindAnnotation(SalesforceAnnotationNames.Picklist)?.Value is not false
               && (Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType) is { IsEnum: true } type
               && !type.IsDefined(typeof(FlagsAttribute), false)
                ? type
                : null;

        private static bool IsNumber(object value)
            => value is byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal;

        // Values equal as AreEqual compares them, but text as textComparer does.
        private sealed class ValueComparer(IEqualityComparer<string?> textComparer) : IEqualityComparer<object?>
        {
            public new bool Equals(object? x, object? y) => x is string l && y is string r ? textComparer.Equals(l, r) : AreEqual(x, y);

            public int GetHashCode(object? obj)
                => obj switch
                {
                    null => 0,
                    string s => textComparer.GetHashCode(s),
                    _ when IsNumber(obj) => Convert.ToDecimal(obj, CultureInfo.InvariantCulture).GetHashCode(),
                    _ => Date(obj)?.GetHashCode() ?? obj.GetHashCode()
                };
        }

        private sealed class GroupKey(object?[] values)
        {
            private readonly object?[] _values = values;

            // Text as SOQL's GROUP BY groups it: ignoring the case of ASCII letters only (checked in an org).
            private static readonly ValueComparer Comparer = new(SalesforceCaseMapping.GroupKeyComparer);

            public override bool Equals(object? obj) => obj is GroupKey other && _values.Zip(other._values).All(p => Comparer.Equals(p.First, p.Second));

            public override int GetHashCode() => _values.Aggregate(0, (hash, v) => HashCode.Combine(hash, Comparer.GetHashCode(v)));
        }
    }
}
