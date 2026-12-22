using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Query;
using Sussman.EntityFrameworkCore.Salesforce.Query.Expressions.Internal;

namespace Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

/// <summary>
/// Filters, orderings and pages of groups by their conditional aggregates (<c>Where(x =&gt; x.Won &gt; 2)</c>,
/// <c>OrderByDescending(x =&gt; x.Won).Take(5)</c> after <c>Select(g =&gt; new { g.Key, Won = g.Count(o =&gt; o.IsWon) })</c>),
/// which are read from other queries of the groups (see <see cref="SoqlConditionalAggregates"/>), so SOQL's <c>HAVING</c>
/// and <c>ORDER BY</c> can't use them: every group is read, and they're filtered, sorted and paged on the client
/// (<see cref="SoqlClientOperationKind.ConditionalGroups"/>), by counts and sums (as LINQ reads them: a sum of nulls is
/// 0). Filters and orderings of the key and the other aggregates stay in SOQL, and so does a page when nothing is done on
/// the client before it. Only <c>Where</c>, <c>OrderBy</c>/<c>ThenBy</c>, <c>Skip</c>/<c>Take</c>, <c>First</c>/<c>Single</c>
/// and <c>Select</c> can follow.
/// </summary>
public partial class SalesforceQueryableMethodTranslatingExpressionVisitor
{
    private const string ConditionalGroupsInstead =
        "or project the aggregates and continue on the client after AsEnumerable() "
        + "(.Select(g => new { g.Key, Won = g.Count(o => o.IsWon) }).AsEnumerable().Where(x => x.Won > 2)...)";

    private static SoqlClientOperation? ConditionalGroupsOf(ShapedQueryExpression source)
        => source.QueryExpression is SoqlExpression { ClientOperation: { Kind: SoqlClientOperationKind.ConditionalGroups } operation } ? operation : null;

    /// <summary>Why only Where, OrderBy/ThenBy, Skip/Take, First/Single and Select can follow groups filtered or ordered on the client.</summary>
    private void ReportAfterConditionalGroups()
        => AddTranslationErrorDetails(
            "Groups filtered or ordered by a conditional aggregate (g.Count(o => o.IsWon)), which is read from another query of the groups, are "
            + "filtered, sorted and paged on the client after every group is read, so only Where, OrderBy/ThenBy, Skip/Take, First/Single and Select "
            + "can follow: a count, an aggregate of the groups, Distinct or another query can't. Filter or order by the key and the other aggregates, "
            + ConditionalGroupsInstead + ".");

    /// <summary>The source without its client operation (to compose onto in SOQL), or with <paramref name="operation"/>.</summary>
    private static ShapedQueryExpression WithConditionalGroups(ShapedQueryExpression source, SoqlClientOperation? operation)
        => source.UpdateQueryExpression(((SoqlExpression)source.QueryExpression).WithClientOperation(
            operation is { GroupFilters.Count: 0, GroupOrderings.Count: 0, GroupOffset: null, GroupLimits.Count: 0 } ? null : operation));

    /// <summary>A condition of the groups that reads a conditional aggregate.</summary>
    private static bool ReadsConditionalAggregate(SoqlNode node) => SoqlTranslator.Fields(node).Any(f => f.Condition != null);

    /// <summary>
    /// <c>Where</c> of groups by a condition reading a conditional aggregate: its parts that read one evaluated on the
    /// client, the others sent as <c>HAVING</c>.
    /// </summary>
    private ShapedQueryExpression? FilterConditionalGroups(ShapedQueryExpression source, SoqlExpression soql, SoqlNode condition)
    {
        var client = new List<SoqlNode>();
        var server = new List<SoqlNode>();
        foreach (var part in Conjuncts(condition))
        {
            (ReadsConditionalAggregate(part) ? client : server).Add(part);
        }

        if (client.Select(SoqlConditionalAggregates.Blocker).FirstOrDefault(b => b != null) is { } blocker)
        {
            AddTranslationErrorDetails(
                "A filter of groups by a conditional aggregate (g.Count(o => o.IsWon)), which is read from another query of the groups, is evaluated on "
                + "the client, which compares counts and sums (a sum of nulls as 0) with values, combined with &&, || and !: not "
                + $"'{blocker}' (a minimum, maximum or average, the key, or another aggregate in the same || or !). Filter by the key and the "
                + "other aggregates in another Where, " + ConditionalGroupsInstead + ".");
            return null;
        }

        foreach (var part in server)
        {
            soql = soql.WithHaving(part);
        }

        var operation = soql.ClientOperation ?? new SoqlClientOperation(SoqlClientOperationKind.ConditionalGroups);
        return source.UpdateQueryExpression(soql.WithClientOperation(operation with { GroupFilters = [..operation.GroupFilters, ..client] }));

        static IEnumerable<SoqlNode> Conjuncts(SoqlNode node)
            => node is SoqlBinary { Operator: "AND" } and ? Conjuncts(and.Left).Concat(Conjuncts(and.Right)) : [node];
    }

    /// <summary>
    /// An ordering of groups that's sorted on the client: by a conditional aggregate, or (in a <c>ThenBy</c>) by a count or
    /// a sum after one. Orderings of counts and sums before it are sorted with it; orderings after it are sent as SOQL's
    /// <c>ORDER BY</c>, which the client's stable sort keeps among ties. Null when the ordering is SOQL's.
    /// </summary>
    private ShapedQueryExpression? OrderConditionalGroups(
        ShapedQueryExpression source, SoqlExpression soql, SoqlField field, bool ascending, bool thenBy, out bool refused)
    {
        refused = false;
        var operation = soql.ClientOperation;
        var client = thenBy ? operation?.GroupOrderings ?? [] : [];
        var sent = thenBy ? soql.Orderings : [];
        if (field.Condition == null && !(client.Count > 0 && sent.Count == 0 && SoqlConditionalAggregates.IsNumber(field)))
        {
            return null;
        }

        if (!SoqlConditionalAggregates.IsNumber(field))
        {
            AddTranslationErrorDetails(
                $"An ordering of groups by a conditional aggregate, which is read from another query of the groups, is sorted on the client, by counts and "
                + $"sums (a sum of nulls as 0): not by {field.Function}, whose nulls and text would need Salesforce's ordering. Order by a count or a sum, "
                + ConditionalGroupsInstead + ".");
            refused = true;
            return null;
        }

        // OrderBy(x => x.Total).ThenBy(x => x.Won): the orderings before it are sorted on the client too, when they're of counts and sums.
        if (sent.Count > 0)
        {
            if (sent.Any(o => !SoqlConditionalAggregates.IsNumber(o.Field) || o.Fallback != null))
            {
                AddTranslationErrorDetails(
                    "An ordering of groups by a conditional aggregate, which is read from another query of the groups, is sorted on the client, so it "
                    + "comes first, or after orderings of counts and sums (sorted with it): not after an ordering by the key or another value, which "
                    + "the client would have to sort as Salesforce does. Order by the conditional aggregate first, " + ConditionalGroupsInstead + ".");
                refused = true;
                return null;
            }

            client = [..client, ..sent];
            sent = [];
        }

        operation ??= new SoqlClientOperation(SoqlClientOperationKind.ConditionalGroups);
        return source.UpdateQueryExpression(soql.WithOrderings(sent)
            .WithClientOperation(operation with { GroupOrderings = [..client, new SoqlOrdering(field, ascending)] }));
    }

    /// <summary>Refuses (null) composing onto groups paged on the client; otherwise the source.</summary>
    private ShapedQueryExpression? NotAfterConditionalGroupsPage(ShapedQueryExpression source)
    {
        if (ConditionalGroupsOf(source) is { GroupOffset: null, GroupLimits.Count: 0 } or null)
        {
            return source;
        }

        AddTranslationErrorDetails(
            "A page (Skip, Take) of groups filtered or ordered by a conditional aggregate is taken on the client, so only Select can follow it: "
            + "filter and order before Skip/Take, " + ConditionalGroupsInstead + ".");
        return null;
    }

    /// <summary>
    /// <c>Skip</c>/<c>Take</c>/<c>First</c> of groups filtered or ordered on the client: on the client. Takes after takes
    /// keep the fewest groups (<c>Take(5).First()</c>); a <c>Skip</c> after a <c>Take</c> or another <c>Skip</c> is refused.
    /// </summary>
    private ShapedQueryExpression? PageConditionalGroups(ShapedQueryExpression source, SoqlClientOperation operation, Expression count, bool skip)
    {
        if (!IsValue(count) || (skip && (operation.GroupLimits.Count > 0 || operation.GroupOffset != null)))
        {
            AddTranslationErrorDetails(
                "A page of groups filtered or ordered by a conditional aggregate is taken on the client, with one Skip, then Take or First, of a constant "
                + "or a variable: " + ConditionalGroupsInstead + ".");
            return null;
        }

        return WithConditionalGroups(source, skip ? operation with { GroupOffset = count } : operation with { GroupLimits = [..operation.GroupLimits, count] });
    }
}
