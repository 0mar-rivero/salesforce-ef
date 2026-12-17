using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Query;
using Sussman.EntityFrameworkCore.Salesforce.Query.Expressions;

namespace Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

/// <summary>
/// Operators composed onto the groups of a final <c>GroupBy</c> (<c>GroupBy(a =&gt; a.Industry).Where(g =&gt; g.Count() &gt; 1)
/// .OrderBy(g =&gt; g.Key).Take(5)</c>): SOQL returns no groups of records, and a page of them can't be read (each group
/// spans rows), so the rows are read, grouped on the client as a final GroupBy's are, and the operators applied there with
/// LINQ to Objects (see <see cref="SalesforceClientGroups"/>). A <c>Select</c> of the key and aggregates directly after
/// the <c>GroupBy</c> and its filters and orderings is still a SOQL <c>GROUP BY</c>.
/// </summary>
public partial class SalesforceQueryableMethodTranslatingExpressionVisitor
{
    /// <summary>
    /// The groups of a final GroupBy in the form operators are composed onto on the client: as they are (after one of
    /// those operators), or, when <paramref name="convert"/>, a GroupBy's (with the filters and orderings deferred for a
    /// Select). Null for anything else.
    /// </summary>
    private ShapedQueryExpression? ClientGroups(ShapedQueryExpression source, bool convert)
    {
        if (_isSubquery)
        {
            return null;
        }

        if (source.ShaperExpression is SoqlClientGroupsExpression)
        {
            return source;
        }

        if (!convert
            || source.ShaperExpression is not SoqlGroupingExpression { Rows: { } rows } grouping
            || !CollectKeyValues(grouping.KeySelector, []))
        {
            return null;
        }

        var groups = Expression.Parameter(typeof(IEnumerable<>).MakeGenericType(grouping.Type), "groups");
        Expression result = groups;
        foreach (var operation in grouping.Operations)
        {
            if (PrepareGroupsLambda(operation.Method, operation.Lambda) is not { } lambda)
            {
                return null;
            }

            result = operation.Method switch
            {
                nameof(Queryable.Where) => SalesforceClientGroups.Call(nameof(Enumerable.Where), result, lambda),
                nameof(Queryable.OrderBy) => SalesforceClientGroups.Ordering(
                    operation.Ascending ? nameof(Enumerable.OrderBy) : nameof(Enumerable.OrderByDescending), result, lambda, ClientTextComparison),
                _ => SalesforceClientGroups.Ordering(
                    operation.Ascending ? nameof(Enumerable.ThenBy) : nameof(Enumerable.ThenByDescending), result, lambda, ClientTextComparison)
            };
        }

        var plain = new SoqlGroupingExpression(grouping.KeySelector, grouping.ElementSelector, grouping.Type, rows: rows, isClientOnly: grouping.IsClientOnly);
        return new ShapedQueryExpression(
            ((SoqlExpression)rows.QueryExpression).WithClientOperation(new SoqlClientOperation(SoqlClientOperationKind.Groups)),
            new SoqlClientGroupsExpression(rows, plain, Expression.Lambda(result, groups)));
    }

    /// <summary>An operator's lambda over the groups, for LINQ to Objects, or null (with why) when it can't be evaluated there.</summary>
    private LambdaExpression? PrepareGroupsLambda(string method, LambdaExpression lambda)
    {
        if (SalesforceClientGroups.Prepare(lambda, QueryCompilationContext.Model, out var problem, ClientTextComparison) is { } prepared)
        {
            return prepared;
        }

        AddTranslationErrorDetails(
            $"{method} of the groups of a final GroupBy is evaluated on the client, over the rows read, but {problem}. Compute it "
            + "before GroupBy, follow GroupBy with a Select of the key and aggregates, or call AsEnumerable() before GroupBy.");
        return null;
    }

    /// <summary>The client groups with <paramref name="compose"/> applied to what's computed from them.</summary>
    private static ShapedQueryExpression ComposeOnGroups(
        ShapedQueryExpression source, Func<Expression, Expression> compose, ResultCardinality cardinality = ResultCardinality.Enumerable)
    {
        var groups = (SoqlClientGroupsExpression)source.ShaperExpression;
        var result = Expression.Lambda(compose(groups.Result.Body), groups.Result.Parameters);
        return source.UpdateShaperExpression(new SoqlClientGroupsExpression(groups.Rows, groups.Grouping, result))
            .UpdateResultCardinality(cardinality);
    }

    /// <summary><c>Where</c>, <c>OrderBy</c>, <c>Select</c>, ... of the client groups: <c>Enumerable.<paramref name="method"/></c>.</summary>
    private ShapedQueryExpression? ComposeOnGroups(ShapedQueryExpression source, string method, LambdaExpression lambda)
        => PrepareGroupsLambda(method, lambda) is { } prepared
            ? ComposeOnGroups(source, result => method.StartsWith("OrderBy", StringComparison.Ordinal) || method.StartsWith("ThenBy", StringComparison.Ordinal)
                ? SalesforceClientGroups.Ordering(method, result, prepared, ClientTextComparison)
                : SalesforceClientGroups.Call(method, result, prepared))
            : null;

    /// <summary><c>Count</c>, <c>LongCount</c>, <c>Any</c> or <c>All</c> of the client groups: one value.</summary>
    private ShapedQueryExpression? ComposeScalarOnGroups(ShapedQueryExpression source, string method, LambdaExpression? predicate)
    {
        LambdaExpression? prepared = null;
        if (predicate != null && (prepared = PrepareGroupsLambda(method, predicate)) == null)
        {
            return null;
        }

        return ComposeOnGroups(
            source,
            result => SalesforceClientGroups.Single(prepared == null
                ? SalesforceClientGroups.Call(method, result)
                : SalesforceClientGroups.Call(method, result, prepared)),
            ResultCardinality.Single);
    }

    /// <summary>
    /// <c>First</c>, <c>FirstOrDefault</c>, <c>Single</c> or <c>SingleOrDefault</c> of the client groups: their first one or
    /// two, which EF Core checks as it does a query's rows.
    /// </summary>
    private ShapedQueryExpression? ComposeSingleOnGroups(ShapedQueryExpression source, LambdaExpression? predicate, bool returnDefaultOnEmpty, int limit)
    {
        if (predicate != null && (source = ComposeOnGroups(source, nameof(Enumerable.Where), predicate)!) == null)
        {
            return null;
        }

        return ComposeOnGroups(
            source,
            result => SalesforceClientGroups.Call(nameof(Enumerable.Take), result, Expression.Constant(limit)),
            returnDefaultOnEmpty ? ResultCardinality.SingleOrDefault : ResultCardinality.Single);
    }

    /// <summary>
    /// An operator of a GroupBy's groups with a SOQL translation (<c>Count</c> of the groups, as <c>GROUP BY</c>'s number
    /// of rows): that, and otherwise (or after another operator of the groups) on the client.
    /// </summary>
    private ShapedQueryExpression? OnGroups(
        ShapedQueryExpression source, Func<ShapedQueryExpression?> server, Func<ShapedQueryExpression, ShapedQueryExpression?> client)
    {
        if (ClientGroups(source, convert: false) is { } groups)
        {
            return client(groups);
        }

        if (source.ShaperExpression is not SoqlGroupingExpression)
        {
            return server();
        }

        return server() ?? (ClientGroups(source, convert: true) is { } converted ? client(converted) : null);
    }

    /// <summary>
    /// A query ending with operators of a final GroupBy's groups: its rows, read for the key and (when the result needs
    /// them) the elements, grouped on the client and computed from there. Null when it isn't one.
    /// </summary>
    private ShapedQueryExpression? TranslateClientGroups(ShapedQueryExpression translated)
    {
        // GroupBy(...).Where(g => ...) or OrderBy(...), without the Select they were kept for.
        if (translated.ShaperExpression is SoqlGroupingExpression { Operations.Count: > 0 }
            && ClientGroups(translated, convert: true) is { } converted)
        {
            translated = converted.UpdateResultCardinality(translated.ResultCardinality);
        }

        if (translated.ShaperExpression is not SoqlClientGroupsExpression { Grouping: var grouping, Result: var result } groups)
        {
            return null;
        }

        // Only the key's fields are read when the result doesn't read the elements (Count(), Where(g => g.Key != null)).
        if (!SalesforceClientGroups.ReadsElements(result, grouping.Type))
        {
            grouping = new SoqlGroupingExpression(
                grouping.KeySelector, Expression.Default(grouping.ElementSelector.Type), grouping.Type, rows: grouping.Rows, isClientOnly: grouping.IsClientOnly);
        }

        if (TranslateFinalGroupBy(groups.Rows, grouping) is not { QueryExpression: SoqlExpression soql } rows)
        {
            return null;
        }

        return rows.UpdateQueryExpression(soql.WithClientOperation(soql.ClientOperation! with { GroupsResult = result }))
            .UpdateResultCardinality(translated.ResultCardinality);
    }
}
