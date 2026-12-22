using System.Collections;
using System.Globalization;
using System.Linq.Expressions;
using System.Text;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Sussman.EntityFrameworkCore.Salesforce.Query.Expressions;
using Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;
using Sussman.Salesforce;
using Microsoft.EntityFrameworkCore;

namespace Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

/// <summary>
/// Renders a <see cref="SoqlExpression"/> as SOQL text. When <c>parameterValues</c> is supplied (at execution time)
/// parameters are inlined as escaped literals; otherwise they render as <c>:name</c> placeholders (for
/// <c>ToQueryString()</c> and logging).
/// </summary>
public class SalesforceQuerySqlGenerator
{
    /// <summary>
    /// Longest URL-encoded SOQL text sent in one request. Salesforce limits request URIs to 16,384 characters; the rest
    /// leaves room for the host and path.
    /// </summary>
    public const int MaxEncodedQueryLength = 15_000;

    /// <summary>The longest SOQL statement Salesforce takes, in characters.</summary>
    internal const int MaxQueryLength = 100_000;

    /// <summary>Whether a query doesn't fit in a request's URL, and is sent in the body of a Composite request instead.</summary>
    internal static bool ExceedsUrl(string soql)
        => soql.Length > MaxEncodedQueryLength / 3 && EncodedLength(soql) > MaxEncodedQueryLength; // Encoded, a character is at least 1, and an ASCII one at most 3.

    public string Generate(SoqlExpression soql, IReadOnlyDictionary<string, object?>? parameterValues = null)
    {
        // As it's sent; without the values (ToQueryString, a log without sensitive data), a constant's ordering as it's sent,
        // a variable's as written (decided when the query runs).
        soql = AsSent(soql, parameterValues);

        if (soql.RawSoql is { } raw)
        {
            var text = GenerateRaw(raw, soql.RawArguments, parameterValues);
            return soql is { Predicate: null, Orderings.Count: 0, Limit: null, Offset: null, IsCount: false, UserMode: false }
                ? text
                : ComposeRaw(text, soql, parameterValues);
        }

        if (soql.IsSearch)
        {
            return GenerateSearch(soql, parameterValues);
        }

        var builder = new StringBuilder("SELECT ");

        if (soql.IsCount)
        {
            builder.Append("COUNT()");
        }
        else
        {
            // SOQL rejects duplicate fields; the value buffer still reads each item by name.
            var items = GenerateSelectItems(soql, parameterValues).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            builder.AppendJoin(", ", items.Count > 0 ? items : ["Id"]);
        }

        builder.Append(" FROM ").Append(soql.FromRelationship ?? soql.ObjectName);

        if (soql.Predicate != null)
        {
            builder.Append(" WHERE ").Append(GenerateWhere(soql.Predicate, parameterValues));
        }

        if (soql.UserMode)
        {
            builder.Append(" WITH USER_MODE");
        }

        if (soql.GroupBy.Count > 0)
        {
            var fields = string.Join(", ", soql.GroupBy.Select(f => f.Expression).Distinct(StringComparer.OrdinalIgnoreCase));
            builder.Append(" GROUP BY ").Append(soql.GroupByModifier == null ? fields : $"{soql.GroupByModifier}({fields})");
        }

        // A HAVING that always holds is left out; one that never does counts the group's records below 0 (checked in an
        // org: no group).
        switch (soql.Having == null ? null : DecideHaving(soql.Having, parameterValues))
        {
            case null or SoqlBool { Value: true }:
                break;
            case SoqlBool:
                builder.Append(" HAVING COUNT(")
                    .Append(soql.EntityType.FindPrimaryKey()?.Properties[0].GetSalesforceFieldName() ?? "Id")
                    .Append(") < 0");
                break;
            case var having:
                builder.Append(" HAVING ").Append(GeneratePredicate(having, parameterValues));
                break;
        }

        if (soql.Orderings.Count > 0)
        {
            builder.Append(" ORDER BY ")
                .AppendJoin(", ", soql.Orderings.Select(o => OrderingText(o, soql, parameterValues)));
        }

        if (soql.Limit != null)
        {
            builder.Append(" LIMIT ").Append(GenerateInteger(soql.Limit, parameterValues));
        }

        if (soql.Offset != null)
        {
            builder.Append(" OFFSET ").Append(GenerateInteger(soql.Offset, parameterValues));
        }

        return builder.ToString();
    }

    /// <summary>
    /// A child subquery whose children are sorted on the client by a <c>??</c> (<see cref="SoqlOrdering.SortedOnClient"/>), as
    /// it's sent with this execution's values: each such ordering the field's, with its nulls first or last, when the
    /// fallback's value is below or above every value the field can hold (or null), so SOQL sorts and pages the children
    /// as LINQ would; otherwise left out, and the <c>LIMIT</c> too (the client sorts every child, then takes its page).
    /// Not the subqueries inside it (each is sent so as it's generated). The query itself when there's none. Without
    /// <paramref name="parameterValues"/>, only the orderings whose fallback is a constant (a variable's stays as written).
    /// </summary>
    public static SoqlExpression AsSent(SoqlExpression soql, IReadOnlyDictionary<string, object?>? parameterValues)
    {
        if (!soql.Orderings.Any(o => o.SortedOnClient))
        {
            return soql;
        }

        var orderings = new List<SoqlOrdering>();
        var sortedOnClient = false;
        foreach (var ordering in soql.Orderings)
        {
            if (!ordering.SortedOnClient || (parameterValues == null && ordering.Fallback is not ConstantExpression))
            {
                orderings.Add(ordering);
            }
            else if (ParameterValueExpression.Evaluate(ordering.Fallback!, parameterValues ?? new Dictionary<string, object?>()) is var value
                     && (value == null ? false : SoqlClientSort.IsBeyondValues(ordering.Field, value)) is { } above)
            {
                orderings.Add(new SoqlOrdering(ordering.Field, ordering.IsAscending) { NullsHigh = above });
            }
            else
            {
                sortedOnClient = true;
            }
        }

        // Left out, the orderings after a client one still order the rows the client's ties keep (see SoqlClientSort).
        var sent = soql.WithOrderings(orderings);
        return sortedOnClient ? sent.WithLimit(null) : sent;
    }

    /// <summary>
    /// An ordering as LINQ sorts nulls, lowest: first ascending and last descending. Salesforce sorts nulls first both
    /// ways by default (checked in an org for text, numbers, dates, parents' fields, date functions, aggregates and child
    /// subqueries; only Id and lookup fields put them last descending), so a descending ordering of a value that can be
    /// null (<see cref="SoqlTranslator.MayBeNull"/>) is sent with <c>NULLS LAST</c>. A SUM of a group whose values are all null is null too (0 in LINQ), so that
    /// puts it where 0 is unless a sum is negative.
    /// </summary>
    private static string OrderingText(SoqlOrdering ordering, SoqlExpression soql, IReadOnlyDictionary<string, object?>? parameterValues)
        => ordering switch
        {
            // A ?? whose fallback is a variable, in a query whose rows aren't sorted on the client (paged, nested, grouped): its
            // ordering decided with this execution's value, SOQL's when it's below or above every value the field can hold.
            // Without the values (a log without sensitive data, ToQueryString): the ?? as written, its variable as :name.
            { Fallback: { } fallback } when parameterValues == null
                => $"{FieldText(ordering.Field, null)} ?? {(fallback is Microsoft.EntityFrameworkCore.Query.QueryParameterExpression p ? ":" + p.Name : SoqlClientSort.Describe(fallback))} {(ordering.IsAscending ? "ASC" : "DESC")}",
            { Fallback: { } fallback } => ParameterValueExpression.Evaluate(fallback, parameterValues) is var value
                                          && (value == null ? false : SoqlClientSort.IsBeyondValues(ordering.Field, value)) is { } above
                ? OrderingText(new SoqlOrdering(ordering.Field, ordering.IsAscending) { NullsHigh = above }, soql, parameterValues)
                : throw new InvalidOperationException(
                    $"SOQL can't order by '{ordering.Field.Name} ?? {SoqlClientSort.Describe(fallback)}' with its value ({SoqlClientSort.DescribeValue(value)}): "
                    + "it orders by fields, with their nulls first or last, and the value may sort anywhere among the field's values. The rows are sorted on "
                    + "the client only when the client can compare the values (text with CompareTextOnClient()), and the query isn't grouped nor paged after "
                    + "the ordering (Skip, Take, First, Last, ElementAt; a child relationship's children are paged on the client too). Order by the field itself (nulls sort "
                    + "first ascending, last descending), use a value below or above every value (\"\", DateTime.MinValue, decimal.MaxValue), or sort on "
                    + "the client after AsEnumerable()."),
            { NullsHigh: true } => $"{FieldText(ordering.Field, parameterValues)} {(ordering.IsAscending ? "ASC NULLS LAST" : "DESC NULLS FIRST")}",
            _ => $"{FieldText(ordering.Field, parameterValues)} {(ordering.IsAscending ? "ASC" : SoqlTranslator.MayBeNull(ordering.Field, soql) ? "DESC NULLS LAST" : "DESC")}"
        };

    /// <summary>
    /// A SOSL search: <c>FIND {terms} IN ALL FIELDS RETURNING Object(fields WHERE ... ORDER BY ... LIMIT n OFFSET m)</c>.
    /// </summary>
    private string GenerateSearch(SoqlExpression soql, IReadOnlyDictionary<string, object?>? parameterValues)
    {
        var (find, returning) = GenerateSearchParts(soql, parameterValues);
        return find + " RETURNING " + returning + SearchOptions([soql]);
    }

    /// <summary>What follows a search's RETURNING clause: <c> WITH HIGHLIGHT</c> when a query highlights.</summary>
    internal static string SearchOptions(IEnumerable<SoqlExpression> searches)
        => searches.Any(s => s.Projection.Any(f => f.Function == "highlight")) ? " WITH HIGHLIGHT" : "";

    /// <summary>
    /// A SOSL search's parts: <c>FIND {terms} IN ALL FIELDS</c>, and the object's <c>RETURNING</c> item
    /// (<c>Account(Id, Name WHERE ...)</c>), which searches over several objects combine.
    /// </summary>
    internal (string Find, string Returning) GenerateSearchParts(SoqlExpression soql, IReadOnlyDictionary<string, object?>? parameterValues)
    {
        string? unsupported = soql switch
        {
            { IsCount: true } or { CountsRows: true } => "counted (use ToList().Count)",
            _ when soql.IsAggregate => "grouped or aggregated",
            _ when soql.Projection.Any(f => f.Subquery != null) => "combined with child relationships (Include of a collection, or a subquery in Select)",
            _ when soql.Projection.Any(f => f.PolymorphicType != null) => "combined with polymorphic parents (TYPEOF)",
            _ when soql.Predicate != null && ContainsSemiJoin(soql.Predicate) => "filtered by child records (Any) or by subqueries",
            _ => null
        };
        if (unsupported != null)
        {
            throw new InvalidOperationException($"A Search() query can't be {unsupported}: SOSL doesn't support it.");
        }

        var find = "FIND {" + GenerateSearchTerms(soql.SearchTerms!, parameterValues) + "} IN "
                   + soql.SearchScope switch
                   {
                       SalesforceSearchScope.NameFields => "NAME",
                       SalesforceSearchScope.EmailFields => "EMAIL",
                       SalesforceSearchScope.PhoneFields => "PHONE",
                       SalesforceSearchScope.SidebarFields => "SIDEBAR",
                       _ => "ALL"
                   }
                   + " FIELDS";
        var builder = new StringBuilder(soql.ObjectName).Append('(');

        var items = GenerateSelectItems(soql, parameterValues).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        builder.AppendJoin(", ", items.Count > 0 ? items : ["Id"]);

        if (soql.Predicate != null)
        {
            builder.Append(" WHERE ").Append(GeneratePredicate(soql.Predicate, parameterValues));
        }

        if (soql.Orderings.Count > 0)
        {
            builder.Append(" ORDER BY ")
                .AppendJoin(", ", soql.Orderings.Select(o => OrderingText(o, soql, parameterValues)));
        }

        if (soql.Limit != null)
        {
            builder.Append(" LIMIT ").Append(GenerateInteger(soql.Limit, parameterValues));
        }

        if (soql.Offset != null)
        {
            builder.Append(" OFFSET ").Append(GenerateInteger(soql.Offset, parameterValues));
        }

        return (find, builder.Append(')').ToString());
    }

    private static bool ContainsIncludes(SoqlNode node)
        => node switch
        {
            SoqlIncludes => true,
            SoqlBinary binary => ContainsIncludes(binary.Left) || ContainsIncludes(binary.Right),
            SoqlNot not => ContainsIncludes(not.Operand),
            _ => false
        };

    /// <summary>
    /// The WHERE clause. With a semi-join, its conditions joined with AND are written one after another
    /// (<c>(Name != 'x') AND Id IN (SELECT ...) AND (Type = 'y')</c>): Salesforce only allows semi-joins at the top level of
    /// the WHERE, and rejects one in a parenthesized group of conditions (verified against an org).
    /// </summary>
    private string GenerateWhere(SoqlNode predicate, IReadOnlyDictionary<string, object?>? parameterValues)
    {
        if (!ContainsSemiJoin(predicate))
        {
            return GeneratePredicate(predicate, parameterValues);
        }

        var conditions = new List<SoqlNode>();
        Flatten(predicate);
        return string.Join(" AND ", conditions.Select(c => GeneratePredicate(c, parameterValues)));

        void Flatten(SoqlNode node)
        {
            if (node is SoqlBinary { Operator: "AND" } and)
            {
                Flatten(and.Left);
                Flatten(and.Right);
            }
            else
            {
                conditions.Add(node);
            }
        }
    }

    private static bool ContainsSemiJoin(SoqlNode node)
        => node switch
        {
            SoqlSemiJoin => true,
            SoqlBinary binary => ContainsSemiJoin(binary.Left) || ContainsSemiJoin(binary.Right),
            SoqlNot not => ContainsSemiJoin(not.Operand),
            _ => false
        };

    /// <summary>
    /// The search terms, kept inside the braces: an unescaped brace and a trailing backslash (which would escape the
    /// closing brace) are escaped; everything else, wildcards and operators included, is passed as written.
    /// </summary>
    private static string GenerateSearchTerms(Expression terms, IReadOnlyDictionary<string, object?>? parameterValues)
    {
        if (Placeholder(terms, parameterValues) is { } placeholder)
        {
            return placeholder;
        }

        var text = ResolveRawValue(terms, parameterValues) as string;
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new InvalidOperationException("The terms of a Search() must not be null or blank.");
        }

        var builder = new StringBuilder(text.Length + 4);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\\')
            {
                // An escape sequence (\*, \{) is kept; a backslash at the end is escaped itself.
                builder.Append(c).Append(i + 1 < text.Length ? text[++i] : '\\');
            }
            else
            {
                if (c is '{' or '}')
                {
                    builder.Append('\\');
                }

                builder.Append(c);
            }
        }

        return builder.ToString();
    }

    /// <summary>Whether SOQL text has a subquery (<c>(SELECT ...</c>) outside its string literals.</summary>
    private static bool HasSubquery(string text)
        => System.Text.RegularExpressions.Regex.IsMatch(
            System.Text.RegularExpressions.Regex.Replace(text, @"'(?:[^'\\]|\\.)*'", "''"),
            @"\(\s*SELECT\s", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>LINQ operators composed onto FromSoql text: merged into its clauses (validated when translated).</summary>
    private string ComposeRaw(string text, SoqlExpression soql, IReadOnlyDictionary<string, object?>? parameterValues)
    {
        var clauses = SoqlClauses.Parse(text)
                      ?? throw new InvalidOperationException($"Can't compose a query onto the FromSoql text '{text}'.");

        if (soql.Predicate != null)
        {
            // As in GenerateWhere: a semi-join only at the WHERE's top level, not in a parenthesized group of conditions. The text's
            // own conditions stay in parentheses, unless they have a semi-join (and so, to be valid, are already ANDed at the top level).
            var predicate = GenerateWhere(soql.Predicate, parameterValues);
            var own = clauses.Where == null ? null
                : HasSubquery(clauses.Where) ? clauses.Where
                : $"({clauses.Where})";
            clauses = clauses with { Where = own == null ? predicate : $"{own} AND {predicate}" };
        }

        // WithUserMode() on FromSoql text: added unless the text already says so. Another WITH clause can't be combined
        // with it, and silently dropping user mode would skip the permission checks the caller asked for.
        if (soql.UserMode && !string.Equals(clauses.With?.Trim(), "USER_MODE", StringComparison.OrdinalIgnoreCase))
        {
            clauses = clauses.With == null
                ? clauses with { With = "USER_MODE" }
                : throw new InvalidOperationException(
                    $"WithUserMode() can't be added to this FromSoql query, which already has 'WITH {clauses.With}'. "
                    + "Write WITH USER_MODE in the SOQL instead, or remove the other WITH clause.");
        }

        if (soql.Orderings.Count > 0)
        {
            clauses = clauses with
            {
                OrderBy = string.Join(", ", soql.Orderings.Select(o => OrderingText(o, soql, parameterValues)))
            };
        }

        if (soql.Limit != null)
        {
            clauses = clauses with { Limit = GenerateInteger(soql.Limit, parameterValues) };
        }

        if (soql.Offset != null)
        {
            clauses = clauses with { Offset = GenerateInteger(soql.Offset, parameterValues) };
        }

        // COUNT() can't be ordered; FOR VIEW/REFERENCE/UPDATE can't be combined with it either.
        return soql.IsCount
            ? (clauses with { Select = "COUNT()", OrderBy = null, Tail = null }).ToString()
            : clauses.ToString();
    }

    /// <summary>
    /// FromSoql text with its arguments as escaped literals, or as <c>:p0</c> placeholders for logging.
    /// </summary>
    private static string GenerateRaw(string format, IReadOnlyList<Expression> arguments, IReadOnlyDictionary<string, object?>? parameterValues)
        => arguments.Count == 0
            ? format
            : string.Format(
                CultureInfo.InvariantCulture,
                format,
                arguments.Select((argument, i) => (object)(parameterValues != null
                    ? FormatLiteral(ResolveArgument(argument, parameterValues))
                    : ":p" + i)).ToArray());

    private static object? ResolveArgument(Expression argument, IReadOnlyDictionary<string, object?> parameterValues)
        => argument is ConstantExpression or QueryParameterExpression
            ? ResolveRawValue(argument, parameterValues)
            // Not extracted as a parameter (e.g. a query built without EF Core's parameter extraction): evaluate it.
            : Expression.Lambda<Func<object?>>(Expression.Convert(argument, typeof(object))).Compile(preferInterpretation: true)();

    /// <summary>
    /// Generates the SOQL to execute, split into several queries when a long <c>IN</c> list would exceed
    /// <paramref name="maxEncodedLength"/>. The results of the queries are concatenated (or, for counts, summed).
    /// </summary>
    public IReadOnlyList<SoqlBatch> GenerateBatches(
        SoqlExpression soql,
        IReadOnlyDictionary<string, object?> parameterValues,
        int maxEncodedLength = MaxEncodedQueryLength)
        => GenerateBatches(soql, parameterValues, out _, allowWide: false, maxEncodedLength);

    /// <summary>
    /// Like <see cref="GenerateBatches(SoqlExpression, IReadOnlyDictionary{string, object?}, int)"/>, but a query whose
    /// field list is too long (an object with hundreds of fields) is split by fields instead of failing: the returned
    /// batch selects the Id and the fields that fit, and <paramref name="wide"/> holds queries for the other fields,
    /// to run for each page's Ids and merge by Id.
    /// </summary>
    internal IReadOnlyList<SoqlBatch> GenerateBatches(
        SoqlExpression soql,
        IReadOnlyDictionary<string, object?> parameterValues,
        out SoqlWidePlan? wide,
        bool allowWide = true,
        int maxEncodedLength = MaxEncodedQueryLength)
    {
        wide = null;
        var text = Generate(soql, parameterValues);
        var length = EncodedLength(text);
        if (length <= maxEncodedLength)
        {
            return [new SoqlBatch(text, soql)];
        }

        // Splitting an IN list is only equivalent when every row matches at most one batch and nothing depends on
        // seeing all rows at once (ordering, paging, aggregates).
        if (soql is { IsRaw: false, IsSearch: false, Predicate: not null, Orderings.Count: 0, HasLimitOrOffset: false, IsAggregate: false }
            && FindLargestInList(soql.Predicate, parameterValues) is var (node, field, literals))
        {
            SoqlExpression WithLiterals(IReadOnlyList<string> batch)
                => soql.ReplacePredicate(ReplaceNode(soql.Predicate, node, new SoqlInLiterals(field, batch)));

            var separator = EncodedLength(", ");
            var budget = maxEncodedLength - (EncodedLength(Generate(WithLiterals(["X"]), parameterValues)) - 1);
            var batches = new List<List<string>>();
            var current = new List<string>();
            var used = 0;

            foreach (var literal in literals)
            {
                var size = EncodedLength(literal);
                if (size > budget)
                {
                    break;
                }

                var cost = size + (current.Count > 0 ? separator : 0);
                if (used + cost > budget)
                {
                    batches.Add(current);
                    current = [];
                    used = 0;
                    cost = size;
                }

                current.Add(literal);
                used += cost;
            }

            if (current.Count > 0)
            {
                batches.Add(current);
            }

            if (batches.Sum(b => b.Count) == literals.Count)
            {
                return batches
                    .Select(batch =>
                    {
                        var query = WithLiterals(batch);
                        return new SoqlBatch(Generate(query, parameterValues), query);
                    })
                    .ToList();
            }
        }

        if (allowWide && PlanWide(soql, parameterValues, maxEncodedLength) is { } plan)
        {
            wide = plan;
            return [new SoqlBatch(Generate(plan.First, parameterValues), plan.First)];
        }

        // Too long for a URL, and not split: sent in the body of a Composite request (SalesforceQueryExecutor), which takes
        // SOQL's own maximum length (checked in an org with 63,000 characters).
        if (!soql.IsSearch && text.Length <= MaxQueryLength)
        {
            return [new SoqlBatch(text, soql)];
        }

        throw new InvalidOperationException(
            (soql.IsSearch
                ? $"The SOSL search is {length:N0} characters long once URL-encoded, more than the {maxEncodedLength:N0} that fit in a Salesforce REST request. "
                : $"The SOQL query is {text.Length:N0} characters long, more than the {MaxQueryLength:N0} Salesforce allows. ")
            + "Select fewer fields (project the ones needed, also of the children: Include selects every field of an entity). Long Contains() "
            + "lists are split into several queries automatically, but only when the "
            + "query has no OrderBy, Take/Skip or aggregates, and the Contains() filter is combined with other filters using &&. "
            + "Otherwise, split the list and run several queries."
            + (soql.Predicate != null && ContainsIncludes(soql.Predicate)
                ? " A multi-select picklist's INCLUDES of many values can't be split (a record with several of them would be read twice): "
                  + "look for fewer values per query."
                : ""));
    }

    private static int EncodedLength(string text) => Uri.EscapeDataString(text).Length;

    /// <summary>
    /// Splits a query's plain fields over several queries. The first keeps everything that decides which rows are
    /// returned and how (filter, ordering, paging, subqueries, TYPEOF) and the fields that fit; the others select the
    /// remaining fields of given records by Id.
    /// </summary>
    private SoqlWidePlan? PlanWide(SoqlExpression soql, IReadOnlyDictionary<string, object?> parameterValues, int maxEncodedLength)
    {
        if (soql is { IsRaw: true } or { IsCount: true } or { CountsRows: true } || soql.IsAggregate
            || soql.EntityType.FindPrimaryKey() is not { Properties: [var keyProperty] })
        {
            return null;
        }

        var idField = SoqlExpression.CreateField(keyProperty);
        // Record-type-checked parent fields stay with their check in the first query.
        static bool IsSimple(SoqlField f)
            => f is { IsPlainField: true, Alias: null, PolymorphicType: null, Subquery: null, RecordTypePath: null }
               && (f.Property == null || !Metadata.Internal.SalesforceRecordTypes.IsDiscriminator(f.Property));

        var movable = soql.Projection.Where(IsSimple)
            .Where(f => !string.Equals(f.Name, idField.Name, StringComparison.OrdinalIgnoreCase))
            .DistinctBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var fixedFields = soql.Projection.Where(f => !IsSimple(f)).ToList();

        // The first query: Id, the fields that must stay, then as many others as fit.
        var first = new List<SoqlField> { idField };
        first.AddRange(fixedFields);
        var queue = new Queue<SoqlField>(movable);
        bool Fits(SoqlExpression query, int max) => EncodedLength(Generate(query, parameterValues)) <= max;
        if (!Fits(soql.WithProjection(first, soql.Blocks), maxEncodedLength))
        {
            return null;
        }

        while (queue.Count > 0 && Fits(soql.WithProjection([.. first, queue.Peek()], soql.Blocks), maxEncodedLength))
        {
            first.Add(queue.Dequeue());
        }

        // The others: by Id, leaving half the length for the Id list (split further by the IN-list batching).
        var byId = soql.AsSearch(null, default).WithOrderings([]).WithLimit(null).WithOffset(null)
            .ReplacePredicate(new SoqlIn(idField, [new SoqlValue(Expression.Constant("001000000000000AAA"), null)]));
        var rest = new List<SoqlExpression>();
        while (queue.Count > 0)
        {
            var chunk = new List<SoqlField> { idField, queue.Dequeue() };
            while (queue.Count > 0 && Fits(byId.WithProjection([.. chunk, queue.Peek()], []), maxEncodedLength / 2))
            {
                chunk.Add(queue.Dequeue());
            }

            rest.Add(byId.WithProjection(chunk, []));
        }

        return new SoqlWidePlan(soql.WithProjection(first, soql.Blocks), idField, rest);
    }

    /// <summary>The queries of a query split by fields; see <see cref="GenerateBatches(SoqlExpression, IReadOnlyDictionary{string, object?}, out SoqlWidePlan?, bool, int)"/>.</summary>
    internal sealed record SoqlWidePlan(SoqlExpression First, SoqlField IdField, IReadOnlyList<SoqlExpression> Rest)
    {
        /// <summary>A query for the given records, selecting the fields of one of <see cref="Rest"/>.</summary>
        public static SoqlExpression ForIds(SoqlExpression rest, SoqlField idField, IReadOnlyList<string> ids)
            => rest.ReplacePredicate(new SoqlIn(idField, ids.Select(id => new SoqlValue(Expression.Constant(id), null)).ToList()));
    }

    private static (SoqlNode Node, SoqlField Field, IReadOnlyList<string> Literals)? FindLargestInList(
        SoqlNode predicate,
        IReadOnlyDictionary<string, object?> parameterValues)
    {
        (SoqlNode, SoqlField, IReadOnlyList<string>)? largest = null;

        foreach (var conjunct in Conjuncts(predicate))
        {
            var (field, literals) = conjunct switch
            {
                SoqlIn @in => (@in.Field, ListValues(@in, parameterValues).Select(v => GenerateValue(v, parameterValues)).ToList()),
                SoqlInParameter inParameter => (inParameter.Field, FormatCollection(inParameter, parameterValues)),
                _ => ((SoqlField?)null, (IReadOnlyList<string>?)null)
            };

            if (field != null && literals != null && (largest == null || literals.Count > largest.Value.Item3.Count))
            {
                largest = (conjunct, field, literals.Distinct().ToList());
            }
        }

        return largest;
    }

    private static IEnumerable<SoqlNode> Conjuncts(SoqlNode node)
        => node is SoqlBinary { Operator: "AND" } and
            ? Conjuncts(and.Left).Concat(Conjuncts(and.Right))
            : [node];

    private static SoqlNode ReplaceNode(SoqlNode node, SoqlNode target, SoqlNode replacement)
        => ReferenceEquals(node, target)
            ? replacement
            : node is SoqlBinary { Operator: "AND" } and
                ? and with { Left = ReplaceNode(and.Left, target, replacement), Right = ReplaceNode(and.Right, target, replacement) }
                : node;

    /// <summary>
    /// The SELECT list. Fields of polymorphic parents are grouped into one
    /// <c>TYPEOF What WHEN Account THEN Id, Name WHEN Opportunity THEN Id, Amount END</c> per relationship.
    /// </summary>
    private IEnumerable<string> GenerateSelectItems(SoqlExpression soql, IReadOnlyDictionary<string, object?>? parameterValues)
    {
        var typeOfs = new Dictionary<string, Dictionary<string, List<string>>>(StringComparer.OrdinalIgnoreCase);
        var items = new List<(string? Text, string? TypeOfPath)>();

        foreach (var field in soql.Projection)
        {
            // Read from the query of the rows matching its condition (SoqlConditionalAggregates).
            if (field.Condition != null)
            {
                continue;
            }

            if (field is { PolymorphicType: { } type, PolymorphicPath: { } path, IsPlainField: true })
            {
                // TYPEOF can't select the parent's record type: it's loaded as the hierarchy's root type.
                if (field.Property != null && Metadata.Internal.SalesforceRecordTypes.IsDiscriminator(field.Property))
                {
                    continue;
                }

                if (!typeOfs.TryGetValue(path, out var byType))
                {
                    typeOfs[path] = byType = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                    items.Add((null, path));
                }

                if (!byType.TryGetValue(type, out var leaves))
                {
                    byType[type] = leaves = [];
                }

                if (!leaves.Contains(field.PolymorphicLeaf, StringComparer.OrdinalIgnoreCase))
                {
                    leaves.Add(field.PolymorphicLeaf);
                }
            }
            else
            {
                items.Add((GenerateSelectItem(field, parameterValues), null));
            }
        }

        return items.Select(item => item.Text
                                    ?? $"TYPEOF {item.TypeOfPath} "
                                    + string.Join(" ", typeOfs[item.TypeOfPath!].Select(t => $"WHEN {t.Key} THEN {string.Join(", ", t.Value)}"))
                                    + " END");
    }

    private string GenerateSelectItem(SoqlField field, IReadOnlyDictionary<string, object?>? parameterValues)
    {
        if (field.Subquery != null)
        {
            return "(" + Generate(field.Subquery, parameterValues) + ")";
        }

        // A highlighted field is selected as itself; Salesforce adds highlight.Name.
        if (field.Function == "highlight")
        {
            return field.Name;
        }

        return field.Alias == null ? FieldText(field, parameterValues) : $"{FieldText(field, parameterValues)} {field.Alias}";
    }

    /// <summary>A field as written in SOQL, with its arguments' values (<c>DISTANCE(Location__c, GEOLOCATION(1.5, 2.5), 'km')</c>).</summary>
    private static string FieldText(SoqlField field, IReadOnlyDictionary<string, object?>? parameterValues)
        => field.Condition != null
            ? throw new InvalidOperationException(
                $"The conditional aggregate {field.Expression} can't be sent in a query's clauses: it's read from another query of the groups.")
            : field.Arguments == null
            ? field.Expression
            : string.Format(CultureInfo.InvariantCulture, field.Expression, field.Arguments.Select(a => Argument(a, parameterValues)).ToArray<object?>());

    private static string Argument(SoqlValue argument, IReadOnlyDictionary<string, object?>? parameterValues)
    {
        if (Placeholder(argument.Value, parameterValues) is { } placeholder)
        {
            return placeholder;
        }

        return ResolveValue(argument, parameterValues) switch
        {
            SalesforceDistanceUnit.Kilometers => "'km'",
            SalesforceDistanceUnit.Miles => "'mi'",
            SalesforceDistanceUnit unit => throw new InvalidOperationException($"'{unit}' isn't a distance unit: use Kilometers or Miles."),
            null => throw new InvalidOperationException("EF.Functions.Distance's point and unit can't be null."),
            var value => FormatLiteral(value)
        };
    }

    private string GeneratePredicate(SoqlNode node, IReadOnlyDictionary<string, object?>? parameterValues)
        => node switch
        {
            // DISTANCE(...) < null: Salesforce would reject it; say why.
            SoqlBinary { Left: SoqlField { Function: "DISTANCE" }, Right: SoqlValue distance } when parameterValues != null
                                                                                                    && ResolveValue(distance, parameterValues) == null =>
                throw new InvalidOperationException("EF.Functions.Distance was compared with null: SOQL compares DISTANCE only with a number."),
            // A range with a null value (a variable that's null), false in LINQ for a number, date or date/time; text sorts
            // a null first. Salesforce isn't sent F > null.
            SoqlBinary { Operator: "<" or "<=" or ">" or ">=", Left: SoqlField field, Right: SoqlValue value } range
                when (parameterValues != null || value.Value is ConstantExpression) && ResolveValue(value, parameterValues) == null
                => GeneratePredicate(NullRange(range.Operator, field), parameterValues),
            // CreatedDate.Date compared with a value that has a time.
            SoqlBinary { Left: SoqlField, Right: SoqlValue } dated when WithinDay(dated, parameterValues) is { } comparison
                => GeneratePredicate(comparison, parameterValues),
            SoqlBinary binary =>
                $"({GeneratePredicate(binary.Left, parameterValues)} {binary.Operator} {GeneratePredicate(binary.Right, parameterValues)})",
            SoqlNot not => $"(NOT {GeneratePredicate(not.Operand, parameterValues)})",
            // Every record has an Id, so these are always true / always false.
            SoqlBool b => b.Value ? "(Id != null)" : "(Id = null)",
            SoqlBoolParameter p => parameterValues == null
                ? ":" + p.Parameter.Name
                : GeneratePredicate(new SoqlBool(ResolveRawValue(p.Parameter, parameterValues) is true), parameterValues),
            SoqlBoolValue v => parameterValues == null
                ? Placeholder(v.Value, null)!
                : GeneratePredicate(new SoqlBool(ResolveRawValue(v.Value, parameterValues) is true), parameterValues),
            SoqlField field => FieldText(field, parameterValues),
            SoqlValue value => GenerateValue(value, parameterValues),
            SoqlDateLiteral literal => GenerateDateLiteral(literal, parameterValues),
            SoqlCurrencyLiteral currency => GenerateCurrencyLiteral(currency, parameterValues),
            SoqlLike like => GenerateLike(like, parameterValues),
            SoqlIn @in => GenerateIn(@in.Field, ListValues(@in, parameterValues).Select(v => GenerateValue(v, parameterValues)).ToList()),
            SoqlInParameter inParameter => parameterValues == null
                ? $"{inParameter.Field.Expression} IN :{((QueryParameterExpression)inParameter.Collection.Value).Name}"
                : GenerateIn(inParameter.Field, FormatCollection(inParameter, parameterValues)),
            SoqlInLiterals literals => GenerateIn(literals.Field, literals.Literals),
            SoqlIncludes includes => GenerateIncludes(includes, parameterValues),
            SoqlPolymorphicComparison polymorphic => GeneratePredicate(ExpandPolymorphic(polymorphic, parameterValues), parameterValues),
            SoqlSumComparison sum => GeneratePredicate(ExpandSum(sum, parameterValues), parameterValues),
            SoqlSemiJoin semiJoin =>
                $"{semiJoin.Field.Expression} {(semiJoin.Negated ? "NOT IN" : "IN")} ({Generate(semiJoin.Subquery, parameterValues)})",
            _ => throw new NotSupportedException($"SOQL generation for '{node.GetType().Name}' is not supported.")
        };

    /// <summary>
    /// <c>field op null</c> as LINQ evaluates it: false for numbers, dates and date/times; for text (a null first, as
    /// <c>string.Compare</c>) <c>&gt;</c> holds for a non-null field, <c>&gt;=</c> always, <c>&lt;=</c> for a null one.
    /// </summary>
    internal static SoqlNode NullRange(string op, SoqlField field)
    {
        var type = Nullable.GetUnderlyingType(field.ProviderClrType) ?? field.ProviderClrType;
        if (type != typeof(string) && type != typeof(char) && type != typeof(Guid))
        {
            return new SoqlBool(false);
        }

        var isNull = new SoqlValue(System.Linq.Expressions.Expression.Constant(null), field.Property);
        return op switch
        {
            ">" => new SoqlBinary("!=", field, isNull),
            ">=" => new SoqlBool(true),
            "<=" => new SoqlBinary("=", field, isNull),
            _ => new SoqlBool(false)
        };
    }

    /// <summary>
    /// <c>SUM(field) op value</c> with a group whose values are all null (a null SUM, checked in an org) read as 0, as
    /// LINQ's <c>Sum</c>: when the comparison holds for 0, <c>op value OR SUM(field) = null</c> (Salesforce's <c>!=</c> has
    /// the null groups already); otherwise <c>!= 0</c> leaves them out, and <c>=</c> and ranges don't match them. A
    /// currency literal holds for 0 as its amount does. Compared with null, as LINQ's lifted comparisons: <c>!=</c> always
    /// holds, the others never (a constant condition). Without parameter values (<c>ToQueryString</c>), a parameter is
    /// assumed to be neither null nor 0, and the comparison is written as is.
    /// </summary>
    internal static SoqlNode ExpandSum(SoqlSumComparison node, IReadOnlyDictionary<string, object?>? parameterValues)
    {
        var comparison = node.Negated ? node.Comparison with { Operator = Opposite(node.Comparison.Operator) } : node.Comparison;
        var sum = (SoqlField)comparison.Left;
        var compared = comparison.Right switch
        {
            SoqlValue value => value.Value,
            SoqlCurrencyLiteral currency => currency.Amount,
            var other => throw new NotSupportedException($"SOQL generation for a SUM compared with '{other.GetType().Name}' is not supported.")
        };
        if (parameterValues == null && compared is not ConstantExpression)
        {
            return comparison;
        }

        var resolved = comparison.Right is SoqlValue soqlValue ? ResolveValue(soqlValue, parameterValues) : ResolveRawValue(compared, parameterValues);
        if (resolved == null)
        {
            // A currency literal of no amount is refused as it's written.
            return comparison.Right is SoqlCurrencyLiteral
                ? comparison
                : new SoqlBool((node.Comparison.Operator == "!=") != node.Negated);
        }

        var number = Convert.ToDouble(resolved, CultureInfo.InvariantCulture);
        var holdsForZero = comparison.Operator switch
        {
            "=" => 0 == number,
            "!=" => 0 != number,
            "<" => 0 < number,
            "<=" => 0 <= number,
            ">" => 0 > number,
            ">=" => 0 >= number,
            _ => throw new NotSupportedException(comparison.Operator)
        };

        var isNull = new SoqlBinary("=", sum, new SoqlValue(System.Linq.Expressions.Expression.Constant(null), null));
        return comparison.Operator == "!="
            ? holdsForZero ? comparison : new SoqlBinary("AND", comparison, isNull with { Operator = "!=" })
            : holdsForZero ? new SoqlBinary("OR", comparison, isNull) : comparison;
    }

    /// <summary>
    /// A HAVING condition with what's known when the query runs decided (conditions of parameters, a SUM's comparison,
    /// ranges with a null value), and constant parts folded away, so a constant condition is only ever the whole of it:
    /// HAVING can't hold the <c>Id</c> test a constant is written as elsewhere (checked in an org: "HAVING expression must
    /// be grouped or aggregated"). Folding keeps Salesforce's three-valued logic (unknown AND false is false, unknown OR
    /// true true).
    /// </summary>
    private static SoqlNode DecideHaving(SoqlNode node, IReadOnlyDictionary<string, object?>? parameterValues)
        => node switch
        {
            SoqlBoolParameter p when parameterValues != null => new SoqlBool(ResolveRawValue(p.Parameter, parameterValues) is true),
            SoqlBoolValue v when parameterValues != null => new SoqlBool(ResolveRawValue(v.Value, parameterValues) is true),
            SoqlSumComparison sum => ExpandSum(sum, parameterValues),
            SoqlBinary { Operator: "<" or "<=" or ">" or ">=", Left: SoqlField field, Right: SoqlValue value } range
                when (parameterValues != null || value.Value is ConstantExpression) && ResolveValue(value, parameterValues) == null
                => NullRange(range.Operator, field),
            SoqlBinary { Left: SoqlField, Right: SoqlValue } dated when WithinDay(dated, parameterValues) is { } comparison => comparison,
            SoqlBinary { Operator: "AND" or "OR" } logical => (DecideHaving(logical.Left, parameterValues), DecideHaving(logical.Right, parameterValues)) switch
            {
                (SoqlBool l, var r) => l.Value == (logical.Operator == "AND") ? r : l,
                (var l, SoqlBool r) => r.Value == (logical.Operator == "AND") ? l : r,
                var (l, r) => logical with { Left = l, Right = r }
            },
            SoqlNot not => DecideHaving(not.Operand, parameterValues) is var operand && operand is SoqlBool b ? new SoqlBool(!b.Value) : new SoqlNot(operand),
            _ => node
        };

    /// <summary>The comparison that holds exactly when <paramref name="op"/> doesn't, for values that aren't null.</summary>
    private static string Opposite(string op)
        => op switch
        {
            "=" => "!=",
            "!=" => "=",
            "<" => ">=",
            "<=" => ">",
            ">" => "<=",
            ">=" => "<",
            _ => throw new ArgumentOutOfRangeException(nameof(op), op, null)
        };

    /// <summary>
    /// <c>Type = T AND field op value</c>, or <c>Type != T OR field op value</c> when a null field satisfies the comparison
    /// (<c>= null</c>, or <c>!= x</c> for non-null x). Without parameter values (<c>ToQueryString</c>), a parameter is
    /// assumed non-null.
    /// </summary>
    private static SoqlNode ExpandPolymorphic(SoqlPolymorphicComparison node, IReadOnlyDictionary<string, object?>? parameterValues)
    {
        var isNull = parameterValues == null && node.Value.Value is not ConstantExpression
            ? false
            : ResolveValue(node.Value, parameterValues) == null;
        var nullMatches = node.Comparison.Operator == "=" ? isNull : !isNull;

        return nullMatches
            ? new SoqlBinary("OR", Check(equal: false), node.Comparison)
            : new SoqlBinary("AND", Check(equal: true), node.Comparison);

        SoqlNode Check(bool equal)
            => node.RecordTypes != null
                ? SoqlTranslator.RecordTypeCheck(node.Path + ".", node.RecordTypes, equal)
                : SoqlTranslator.PolymorphicTypeCheck(node.Path, node.Type, equal);
    }

    private static string GenerateValue(SoqlValue value, IReadOnlyDictionary<string, object?>? parameterValues)
    {
        if (Placeholder(value.Value, parameterValues) is { } placeholder)
        {
            return placeholder;
        }

        return FormatLiteral(ResolveValue(value, parameterValues));
    }

    private static string GenerateDateLiteral(SoqlDateLiteral literal, IReadOnlyDictionary<string, object?>? parameterValues)
    {
        if (Placeholder(literal.Literal, parameterValues) is { } placeholder)
        {
            return placeholder;
        }

        var text = ResolveRawValue(literal.Literal, parameterValues) as string;

        // Literals are inserted verbatim, so only the documented forms are accepted.
        return SalesforceDbFunctionsExtensions.IsValidDateLiteral(text)
            ? text!
            : throw new InvalidOperationException(
                $"'{text}' is not a valid SOQL date literal. Use values such as TODAY, THIS_MONTH, LAST_N_DAYS:30 or N_YEARS_AGO:2.");
    }

    private static string GenerateCurrencyLiteral(SoqlCurrencyLiteral literal, IReadOnlyDictionary<string, object?>? parameterValues)
    {
        if (parameterValues == null && (literal.IsoCode is not ConstantExpression || literal.Amount is not ConstantExpression))
        {
            return string.Join("", new[] { literal.IsoCode, literal.Amount }
                .Select(e => Placeholder(e, null) ?? FormatCurrencyPart(ResolveRawValue(e, null))));
        }

        var isoCode = ResolveRawValue(literal.IsoCode, parameterValues) as string;

        // The code is inserted verbatim, so only three capital letters are accepted.
        if (!SalesforceDbFunctionsExtensions.IsValidCurrencyCode(isoCode))
        {
            throw new InvalidOperationException($"'{isoCode}' is not a valid ISO currency code. Use three capital letters, e.g. USD or EUR.");
        }

        return isoCode + FormatCurrencyPart(ResolveRawValue(literal.Amount, parameterValues));
    }

    private static string FormatCurrencyPart(object? value)
        => value switch
        {
            null => throw new InvalidOperationException("A currency literal's amount can't be null."),
            string text => text,
            // The compiler's int/long/double → decimal conversion was stripped in translation.
            _ => Convert.ToDecimal(value, CultureInfo.InvariantCulture).ToString("0.############################", CultureInfo.InvariantCulture)
        };

    /// <summary>
    /// Without parameter values (logging without sensitive data, <c>ToQueryString</c>), a value that isn't a constant
    /// is shown as <c>:name</c> (several names for a value computed from several parameters).
    /// </summary>
    private static string? Placeholder(Expression expression, IReadOnlyDictionary<string, object?>? parameterValues)
        => parameterValues != null || expression is ConstantExpression
            ? null
            : expression is QueryParameterExpression parameter
                ? ":" + parameter.Name
                : ":" + string.Join("_", ParameterValueExpression.Parameters(expression).Select(p => p.Name).Distinct());

    private static string GenerateLike(SoqlLike like, IReadOnlyDictionary<string, object?>? parameterValues)
    {
        if (Placeholder(like.Pattern.Value, parameterValues) is { } placeholder)
        {
            return $"{like.Field.Expression} LIKE {placeholder}";
        }

        var value = ResolveValue(like.Pattern, parameterValues) as string
                    ?? throw new InvalidOperationException(
                        $"The value passed to {(like.Kind == SoqlLikeKind.Pattern ? "EF.Functions.Like" : $"string.{like.Kind}()")} for field '{like.Field.Name}' must not be null.");

        if (like.Kind == SoqlLikeKind.Pattern)
        {
            // The pattern as written, read left to right: its \%, \_ and \\ escapes stay, everything else (a lone
            // backslash too) is escaped as text.
            var written = string.Concat(System.Text.RegularExpressions.Regex.Matches(value, @"\\[%_\\]|[^\\]+|\\")
                .Select(m => m.Value is @"\%" or @"\_" or @"\\" ? m.Value : EscapeString(m.Value)));
            return $"{like.Field.Expression} LIKE '{written}'";
        }

        var escaped = EscapeString(value).Replace("%", "\\%").Replace("_", "\\_");
        var pattern = like.Kind switch
        {
            SoqlLikeKind.StartsWith => escaped + "%",
            SoqlLikeKind.EndsWith => "%" + escaped,
            _ => "%" + escaped + "%"
        };

        return $"{like.Field.Expression} LIKE '{pattern}'";
    }

    /// <summary>The provider values of a collection parameter used with Contains().</summary>
    public static IReadOnlyList<object?> ResolveCollection(SoqlInParameter inParameter, IReadOnlyDictionary<string, object?> parameterValues)
        => ResolveRawValue(inParameter.Collection.Value, parameterValues) is IEnumerable enumerable and not string
            ? enumerable.Cast<object?>().Where(v => !HasTime(v, inParameter.Collection.TargetType)).Select(v => ConvertToProvider(v, inParameter.Field.Property, inParameter.Collection.TargetType)).ToList()
            : throw new InvalidOperationException($"The collection used in Contains() for field '{inParameter.Field.Name}' is not enumerable.");

    private static IReadOnlyList<string> FormatCollection(SoqlInParameter inParameter, IReadOnlyDictionary<string, object?> parameterValues)
    {
        var collection = ResolveRawValue(inParameter.Collection.Value, parameterValues);
        return collection is IEnumerable enumerable and not string
            ? enumerable.Cast<object?>().Where(v => !HasTime(v, inParameter.Collection.TargetType)).Select(v => FormatLiteral(ConvertToProvider(v, inParameter.Field.Property, inParameter.Collection.TargetType))).ToList()
            : throw new InvalidOperationException($"The collection used in Contains() for field '{inParameter.Field.Name}' is not enumerable.");
    }

    private string GenerateIncludes(SoqlIncludes includes, IReadOnlyDictionary<string, object?>? parameterValues)
    {
        var values = new List<string>();
        foreach (var value in includes.Values)
        {
            if (Placeholder(value.Value, parameterValues) is { } placeholder)
            {
                values.Add(placeholder);
                continue;
            }

            // A collection (values.Any(v => c.Interests.Contains(v))) stands for each of its values; its null and empty
            // values can't match, so they're left out.
            var resolved = ResolveValue(value, parameterValues);
            var fromCollection = value.Value.Type != typeof(string) && typeof(System.Collections.IEnumerable).IsAssignableFrom(value.Value.Type);
            if (fromCollection && resolved == null)
            {
                throw new InvalidOperationException(
                    $"The collection whose values are looked for in the multi-select picklist '{includes.Field.Name}' (values.Any(...)) is null.");
            }

            foreach (var item in resolved is System.Collections.IEnumerable items and not string ? items.Cast<object?>() : [resolved])
            {
                switch (item)
                {
                    case null or "" when fromCollection:
                        continue;

                    // HasFlag(None) is true for every value, as in C#.
                    case Enum flags when SalesforcePicklist.ToStoreValue(flags) == null:
                        return GeneratePredicate(new SoqlBool(!includes.Excludes), parameterValues);

                    case null or "":
                        throw new InvalidOperationException(
                            $"The value looked for in the multi-select picklist '{includes.Field.Name}' must not be null or empty.");

                    // INCLUDES ('a;b') means both a and b, but no selected value of a collection can contain ';'.
                    case string text when text.Contains(';'):
                        throw new InvalidOperationException(
                            $"The value '{text}' looked for in the multi-select picklist '{includes.Field.Name}' contains a semicolon, "
                            + "which separates values. To require several values, combine them: Contains(\"a\") && Contains(\"b\").");

                    default:
                        values.Add(FormatLiteral(item));
                        break;
                }
            }
        }

        // No values (an empty collection): INCLUDES none is never true, EXCLUDES none always.
        return values.Count == 0
            ? GeneratePredicate(new SoqlBool(includes.Excludes), parameterValues)
            : $"{includes.Field.Expression} {(includes.Excludes ? "EXCLUDES" : "INCLUDES")} ({string.Join(", ", values)})";
    }

    private static string GenerateIn(SoqlField field, IReadOnlyList<string> literals)
    {
        // SOQL rejects "IN ()". No record has a null Id, so this is an always-false condition.
        if (literals.Count == 0)
        {
            return "(Id = null)";
        }

        // A null in the list of a date function: checked in an org, DAY_ONLY(CreatedDate) IN (2030-06-02, null) finds only
        // the nulls and HOUR_IN_DAY(CreatedDate) IN (10, null) fails (UNKNOWN_EXCEPTION), so it's compared apart.
        if (field is { Function: not null, IsAggregate: false } && literals.Contains("null"))
        {
            var isNull = $"{field.Expression} = null";
            var others = literals.Where(l => l != "null").ToList();
            return others.Count == 0 ? $"({isNull})" : $"({field.Expression} IN ({string.Join(", ", others)}) OR {isNull})";
        }

        return $"{field.Expression} IN ({string.Join(", ", literals)})";
    }

    /// <summary>The values of an IN list a field can be equal to: for a date (<c>CreatedDate.Date</c>), those without a time.</summary>
    public static IEnumerable<SoqlValue> ListValues(SoqlIn @in, IReadOnlyDictionary<string, object?>? parameterValues)
        => @in.Values.Where(v => !HasTime(v, parameterValues));

    /// <summary>
    /// <c>CreatedDate.Date op value</c> as a comparison of dates when the value has a time of day, which <c>DAY_ONLY</c>'s
    /// can't have: it's never equal to the date, and the date is before the value when it's that day or an earlier one.
    /// Null for any other comparison.
    /// </summary>
    public static SoqlNode? WithinDay(SoqlBinary comparison, IReadOnlyDictionary<string, object?>? parameterValues)
        => comparison is { Right: SoqlValue value } && HasTime(value, parameterValues)
            ? comparison.Operator switch
            {
                "=" => new SoqlBool(false),
                "!=" => new SoqlBool(true),
                var op => comparison with
                {
                    Operator = op is "<" or "<=" ? "<=" : ">",
                    Right = value with { Value = System.Linq.Expressions.Expression.Constant(ResolveValue(value, parameterValues)) }
                }
            }
            : null;

    private static bool HasTime(SoqlValue value, IReadOnlyDictionary<string, object?>? parameterValues)
        => IsDate(value.TargetType)
           && (parameterValues != null || value.Value is ConstantExpression)
           && HasTime(ResolveRawValue(value.Value, parameterValues), value.TargetType);

    private static bool HasTime(object? value, Type? targetType)
        => IsDate(targetType)
           && value switch
           {
               DateTime dateTime => dateTime.TimeOfDay != TimeSpan.Zero,
               DateTimeOffset dateTimeOffset => dateTimeOffset.TimeOfDay != TimeSpan.Zero,
               _ => false
           };

    private static bool IsDate(Type? type)
        => type != null && (Nullable.GetUnderlyingType(type) ?? type) == typeof(DateOnly);

    private static string GenerateInteger(Expression expression, IReadOnlyDictionary<string, object?>? parameterValues)
    {
        if (Placeholder(expression, parameterValues) is { } placeholder)
        {
            return placeholder;
        }

        var value = ResolveRawValue(expression, parameterValues);
        return Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>The provider value of a SOQL value at execution time (parameters resolved, conversions applied).</summary>
    public static object? ResolveValue(SoqlValue value, IReadOnlyDictionary<string, object?>? parameterValues)
        => ConvertToProvider(ResolveRawValue(value.Value, parameterValues), value.Property, value.TargetType);

    private static object? ResolveRawValue(Expression expression, IReadOnlyDictionary<string, object?>? parameterValues)
        => expression switch
        {
            ConstantExpression constant => constant.Value,
            QueryParameterExpression parameter when parameterValues != null
                => parameterValues.TryGetValue(parameter.Name, out var value)
                    ? value
                    : throw new InvalidOperationException($"No value was supplied for query parameter '{parameter.Name}'."),
            // A value computed from parameters, e.g. @id + "KI": evaluated with this execution's parameter values.
            _ when parameterValues != null && ParameterValueExpression.IsComputedValue(expression)
                => ParameterValueExpression.Evaluate(expression, parameterValues),
            _ => throw new NotSupportedException($"SOQL generation for '{expression}' is not supported.")
        };

    private static object? ConvertToProvider(object? value, IProperty? property, Type? targetType)
    {
        // DAY_ONLY(CreatedDate) is compared with a date literal.
        if (IsDate(targetType))
        {
            value = value switch
            {
                DateTime dt => DateOnly.FromDateTime(dt),
                DateTimeOffset dto => DateOnly.FromDateTime(dto.UtcDateTime),
                _ => value
            };
        }

        // DAY_IN_WEEK(CreatedDate) is 1 (Sunday) to 7 (Saturday), .NET's DayOfWeek 0 to 6. The value is the enum, or a number
        // compared with it cast to one ((int)c.CreatedDate.DayOfWeek < 3), sent as a whole number when it is one: SOQL takes
        // no other (checked in an org), as for the other parts of dates.
        if (value != null && targetType != null && (Nullable.GetUnderlyingType(targetType) ?? targetType) == typeof(DayOfWeek))
        {
            var day = Convert.ToDecimal(value is Enum ? Convert.ToInt64(value, CultureInfo.InvariantCulture) : value, CultureInfo.InvariantCulture) + 1;
            return day == Math.Truncate(day) && day is >= long.MinValue and <= long.MaxValue ? (long)day : day;
        }

        // EF Core compiles enum comparisons to their underlying integer type.
        var enumType = property == null ? null : Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
        if (value != null && enumType is { IsEnum: true } && value.GetType() != enumType && value.GetType().IsPrimitive)
        {
            value = Enum.ToObject(enumType, value);
        }

        var converter = property?.GetTypeMapping().Converter;
        return value != null && converter != null ? converter.ConvertToProvider(value) : value;
    }

    /// <summary>Formats a CLR value as a SOQL literal.</summary>
    public static string FormatLiteral(object? value)
        => value switch
        {
            null => "null",
            string s => $"'{EscapeString(s)}'",
            char c => $"'{EscapeString(c.ToString())}'",
            bool b => b ? "TRUE" : "FALSE",
            DateTime dt => ToUtc(dt).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            DateTimeOffset dto => dto.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            TimeOnly t => FormatTime(t),
            TimeSpan ts => FormatTime(ts),
            Guid g => $"'{g}'",
            Enum e => SalesforcePicklist.ToStoreValue(e) is { } picklist ? $"'{EscapeString(picklist)}'" : "null",
            // A multi-select picklist's values: 'Golf;Tennis'.
            IEnumerable<string?> values => SalesforceMultiSelect.Join(values) is { } joined ? $"'{EscapeString(joined)}'" : "null",
            float f => f.ToString("0.##########", CultureInfo.InvariantCulture),
            double d => d.ToString("0.###############", CultureInfo.InvariantCulture),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => throw new NotSupportedException($"Values of type '{value.GetType().Name}' cannot be used in SOQL.")
        };

    /// <summary>Formats a Salesforce Time value, e.g. <c>10:30:00.000Z</c>.</summary>
    public static string FormatTime(TimeOnly time) => time.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + "Z";

    /// <inheritdoc cref="FormatTime(TimeOnly)" />
    public static string FormatTime(TimeSpan time)
        => time >= TimeSpan.Zero && time < TimeSpan.FromDays(1)
            ? FormatTime(TimeOnly.FromTimeSpan(time))
            : throw new InvalidOperationException(
                $"The TimeSpan '{time}' can't be stored in a Salesforce Time field, which holds a time of day (00:00 to 23:59:59.999).");

    /// <summary>
    /// Escapes a string for use inside a single-quoted SOQL literal. Backslashes must be escaped first so that
    /// user input cannot terminate the literal.
    /// </summary>
    public static string EscapeString(string value)
    {
        var builder = new StringBuilder(value.Length + 8);
        foreach (var c in value)
        {
            builder.Append(c switch
            {
                '\\' => "\\\\",
                '\'' => "\\'",
                '"' => "\\\"",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                '\b' => "\\b",
                '\f' => "\\f",
                _ => c.ToString()
            });
        }

        return builder.ToString();
    }

    private static DateTime ToUtc(DateTime value)
        => value.Kind switch
        {
            DateTimeKind.Local => value.ToUniversalTime(),
            // Salesforce stores datetimes in UTC; unspecified values are assumed to already be UTC.
            DateTimeKind.Unspecified => DateTime.SpecifyKind(value, DateTimeKind.Utc),
            _ => value
        };
}
