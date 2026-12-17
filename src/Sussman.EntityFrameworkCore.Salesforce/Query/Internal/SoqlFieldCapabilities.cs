using Microsoft.EntityFrameworkCore;
using Sussman.EntityFrameworkCore.Salesforce.Query.Expressions;

namespace Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

/// <summary>
/// Fields Salesforce can't filter on or sort by (<c>IsSalesforceFilterable(false)</c>, <c>IsSalesforceSortable(false)</c>):
/// what refuses their conditions and orderings before a query is sent. Salesforce rejects them ("field 'Description' can
/// not be filtered in a query call", "can not be sorted"), in a child subquery only when there are parent records, and an
/// ordering in a search only when it finds records (checked in an org), so a query that works on an empty org would fail
/// later.
/// </summary>
internal static class SoqlFieldCapabilities
{
    /// <summary>
    /// The first field of a condition (<c>WHERE</c>, <c>HAVING</c>, also inside a semi-join's subquery) Salesforce can't
    /// filter on, or null. Functions of a field (<c>DISTANCE</c>, <c>CALENDAR_YEAR</c>) and aggregates aren't the field.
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

    private static bool IsNotFilterable(SoqlField field)
        => field is { Function: null, IsAggregate: false, Subquery: null, Property: { } property } && !property.IsSalesforceFilterable();

    /// <summary>Why a condition on <paramref name="field"/> is refused, and what to write instead.</summary>
    public static string NotFilterableMessage(SoqlField field, string clause = "WHERE")
        => $"Salesforce can't filter on the field '{field.Name}' (marked with IsSalesforceFilterable(false), as the org describes it: long "
           + $"text areas such as Description and some computed fields can't be filtered), and the condition is sent in SOQL's {clause}, which "
           + $"fails with \"field '{Leaf(field)}' can not be filtered in a query call\". Filter on the client after the query, e.g. "
           + ".AsEnumerable().Where(...), or on a field Salesforce can filter.";

    /// <summary>Why an ordering by <paramref name="field"/> is refused, or null when Salesforce can sort by it.</summary>
    public static string? NotSortable(SoqlField field)
        => field is { Function: null, IsAggregate: false, Subquery: null, Property: { } property } && !property.IsSalesforceSortable()
            ? $"Salesforce can't sort by the field '{field.Name}' (marked with IsSalesforceSortable(false), as the org describes it: most long "
              + $"text areas such as Description and some computed fields can't be sorted), and the ordering is sent as SOQL's ORDER BY {field.Name}, "
              + $"which fails with \"field '{Leaf(field)}' can not be sorted in a query call\". Sort on the client after the query, e.g. "
              + ".AsEnumerable().OrderBy(...) (with any Skip/Take after it, there too), or by a field Salesforce can sort."
            : null;

    /// <summary>
    /// Throws when the query, or one of its subqueries, would send a condition or an ordering Salesforce rejects: what the
    /// translation of <c>Where</c> and <c>OrderBy</c> refuses, checked again on the final query for those built otherwise.
    /// </summary>
    public static void Check(SoqlExpression soql)
    {
        // (A FromSoql query's own text is the user's: its Predicate and Orderings are only what's composed onto it. A SOSL
        // search's RETURNING item is refused alike.)
        if (soql.Predicate is { } predicate && FindNotFilterable(predicate) is { } field)
        {
            throw new InvalidOperationException(NotFilterableMessage(field));
        }

        if (soql.Having is { } having && FindNotFilterable(having) is { } grouped)
        {
            throw new InvalidOperationException(NotFilterableMessage(grouped, "HAVING"));
        }

        if (soql.Orderings.Select(o => NotSortable(o.Field)).FirstOrDefault(m => m != null) is { } unsortable)
        {
            throw new InvalidOperationException(unsortable);
        }

        foreach (var subquery in soql.Projection.Select(f => f.Subquery).OfType<SoqlExpression>())
        {
            Check(subquery);
        }

        if (soql.ClientOperation?.CountQuery is { } count)
        {
            Check(count);
        }
    }

    // As Salesforce names it in its error: the field, without the relationship path (Account.Description).
    private static string Leaf(SoqlField field) => field.Name[(field.Name.LastIndexOf('.') + 1)..];
}
