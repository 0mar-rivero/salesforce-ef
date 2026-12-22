using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Sussman.EntityFrameworkCore.Salesforce.Query.Expressions.Internal;

namespace Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

/// <summary>
/// Fields Salesforce can't filter on or sort by (<c>IsSalesforceFilterable(false)</c>, <c>IsSalesforceSortable(false)</c>):
/// what refuses their conditions and orderings before a query is sent. Salesforce rejects them ("field 'Description' can
/// not be filtered in a query call", "can not be sorted"), in a child subquery only when there are parent records, and an
/// ordering in a search only when it finds records (checked in an org), so a query that works on an empty org would fail
/// later. Also used by the in-memory executors, which reject what Salesforce rejects.
/// </summary>
public static class SoqlFieldCapabilities
{
    /// <summary>
    /// The first field of a condition (<c>WHERE</c>, <c>HAVING</c>, also inside a semi-join's subquery) Salesforce can't
    /// filter on, or null.
    /// </summary>
    public static SoqlField? FindNotFilterable(SoqlNode node)
        => node switch
        {
            SoqlSemiJoin semiJoin => IsNotFilterable(semiJoin.Field) ? semiJoin.Field
                : semiJoin.Subquery.Predicate is { } inner ? FindNotFilterable(inner) : null,
            SoqlBinary binary => FindNotFilterable(binary.Left) ?? FindNotFilterable(binary.Right),
            SoqlNot not => FindNotFilterable(not.Operand),
            SoqlPolymorphicComparison polymorphic => FindNotFilterable(polymorphic.Comparison),
            SoqlSumComparison sum => FindNotFilterable(sum.Comparison),
            _ => SoqlTranslator.Fields(node).FirstOrDefault(IsNotFilterable)
        };

    // Functions of such a field are refused too: checked in an org, CALENDAR_YEAR(CreatedDate) and DAY_ONLY(CreatedDate)
    // of a CreatedDate that can't be filtered (ActivityFieldHistory) fail as the field does. Only DISTANCE of a location,
    // whose compound field can't be filtered, is filtered (checked in an org); aggregates and other functions of a marked
    // field are refused, as unverified.
    private static IProperty? Marked(SoqlField field)
        => field is { Subquery: null } && field.Function != "DISTANCE" ? field.Property ?? field.FunctionOf : null;

    private static bool IsNotFilterable(SoqlField field) => Marked(field) is { } property && !property.IsSalesforceFilterable();

    private static bool IsNotSortable(SoqlField field) => Marked(field) is { } property && !property.IsSalesforceSortable();

    /// <summary>Why a condition on <paramref name="field"/> is refused, and what to write instead.</summary>
    public static string NotFilterableMessage(SoqlField field, string clause = "WHERE")
        => $"Salesforce can't filter on the field '{field.Name}' (marked with IsSalesforceFilterable(false), as the org describes it: long "
           + $"text areas such as Description and some computed fields can't be filtered), and the condition {On(field)}is sent in SOQL's {clause}, "
           + $"which fails with \"{FilterError(field)}\". Filter on the client after the query, e.g. .AsEnumerable().Where(...), or on a field "
           + "Salesforce can filter.";

    /// <summary>Why an ordering by <paramref name="field"/> is refused, or null when Salesforce can sort by it.</summary>
    public static string? NotSortable(SoqlField field)
        => IsNotSortable(field)
            ? $"Salesforce can't sort by the field '{field.Name}' (marked with IsSalesforceSortable(false), as the org describes it: most long "
              + $"text areas such as Description and some computed fields can't be sorted), and the ordering is sent as SOQL's ORDER BY {field.Expression}, "
              + $"which fails with \"{SortError(field)}\". Sort on the client after the query, e.g. .AsEnumerable().OrderBy(...) (with any "
              + "Skip/Take after it, there too), or by a field Salesforce can sort."
            : null;

    /// <summary>
    /// Throws when the query, or one of its subqueries, would send a condition or an ordering Salesforce rejects: what the
    /// translation of <c>Where</c> and <c>OrderBy</c> refuses, checked again on the final query for those built otherwise.
    /// </summary>
    public static void Check(SoqlExpression soql)
    {
        if (Find(soql) is var (field, kind))
        {
            throw new InvalidOperationException(kind == "sorted" ? NotSortable(field)! : NotFilterableMessage(field, kind));
        }
    }

    /// <summary>
    /// Salesforce's error for the query, or one of its subqueries, when it has a condition or an ordering on a field marked
    /// as not filterable or sortable (<c>field 'Description' can not be filtered in a query call</c>), or null.
    /// (A FromSoql query's own text is the user's: its Predicate and Orderings are only what's composed onto it.)
    /// </summary>
    public static string? SalesforceError(SoqlExpression soql)
        => Find(soql) is var (field, kind) ? kind == "sorted" ? SortError(field) : FilterError(field) : null;

    private static (SoqlField Field, string Kind)? Find(SoqlExpression soql)
    {
        if (soql.Predicate is { } predicate && FindNotFilterable(predicate) is { } field)
        {
            return (field, "WHERE");
        }

        if (soql.Having is { } having && FindNotFilterable(having) is { } grouped)
        {
            return (grouped, "HAVING");
        }

        if (soql.Orderings.FirstOrDefault(o => IsNotSortable(o.Field)) is { } ordering)
        {
            return (ordering.Field, "sorted");
        }

        foreach (var subquery in soql.Projection.Select(f => f.Subquery).OfType<SoqlExpression>())
        {
            if (Find(subquery) is { } inner)
            {
                return inner;
            }
        }

        return soql.ClientOperation?.CountQuery is { } count ? Find(count) : null;
    }

    private static string FilterError(SoqlField field) => $"field '{Leaf(field)}' can not be filtered in a query call";

    private static string SortError(SoqlField field) => $"field '{Leaf(field)}' can not be sorted in a query call";

    private static string On(SoqlField field) => field.Function == null ? "" : $"on {field.Expression} ";

    // As Salesforce names it in its error: the field, without the relationship path (Account.Description).
    private static string Leaf(SoqlField field) => field.Name[(field.Name.LastIndexOf('.') + 1)..];
}
