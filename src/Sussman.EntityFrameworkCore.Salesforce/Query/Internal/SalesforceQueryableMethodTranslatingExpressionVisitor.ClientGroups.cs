using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Sussman.EntityFrameworkCore.Salesforce.Query.Expressions.Internal;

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
            // A filter on the key alone filters the rows in SOQL, before they're grouped.
            if (operation.Method == nameof(Queryable.Where) && FilterRowsByKey(rows, grouping, operation.Lambda) is { } filtered)
            {
                rows = filtered;
                continue;
            }

            if (PrepareGroupsLambda(operation.Method, operation.Lambda, grouping, rows) is not { } lambda)
            {
                return null;
            }

            result = operation.Method switch
            {
                nameof(Queryable.Where) => SalesforceClientGroups.Call(nameof(Enumerable.Where), result, lambda),
                nameof(Queryable.OrderBy) => SalesforceClientGroups.Ordering(
                    operation.Ascending ? nameof(Enumerable.OrderBy) : nameof(Enumerable.OrderByDescending), result, OrderingOfGroups(lambda, grouping, rows, out var picklist), picklist),
                _ => SalesforceClientGroups.Ordering(
                    operation.Ascending ? nameof(Enumerable.ThenBy) : nameof(Enumerable.ThenByDescending), result, OrderingOfGroups(lambda, grouping, rows, out var picklist), picklist)
            };
        }

        var plain = new SoqlGroupingExpression(grouping.KeySelector, grouping.ElementSelector, grouping.Type, rows: rows, isClientOnly: grouping.IsClientOnly);
        return new ShapedQueryExpression(
            ((SoqlExpression)rows.QueryExpression).WithClientOperation(new SoqlClientOperation(SoqlClientOperationKind.Groups)),
            new SoqlClientGroupsExpression(rows, plain, Expression.Lambda(result, groups)));
    }

    /// <summary>An operator's lambda over the groups, for LINQ to Objects, or null (with why) when it can't be evaluated there.</summary>
    private LambdaExpression? PrepareGroupsLambda(string method, LambdaExpression lambda, SoqlGroupingExpression grouping, ShapedQueryExpression rows)
    {
        if (SalesforceClientGroups.Prepare(lambda, QueryCompilationContext.Model, IsTextOfGroups(lambda, grouping, rows), out var problem) is { } prepared)
        {
            return prepared;
        }

        AddTranslationErrorDetails(
            $"{method} of the groups of a final GroupBy is evaluated on the client, over the rows read, but {problem}. Compute it "
            + "before GroupBy, follow GroupBy with a Select of the key and aggregates, or call AsEnumerable() before GroupBy.");
        return null;
    }

    /// <summary>
    /// Whether an operand of a lambda over the groups reads text compared as text (not an Id, a lookup or a picklist, as
    /// <c>SoqlClientFilter</c> takes them): a key (<see cref="GroupKeyProperty"/>), or an element's field.
    /// </summary>
    private Func<Expression, bool> IsTextOfGroups(LambdaExpression lambda, SoqlGroupingExpression grouping, ShapedQueryExpression rows)
        => operand =>
        {
            var property = GroupKeyProperty(Expression.Lambda(operand, lambda.Parameters[0]), grouping, rows)
                           ?? (operand is MemberExpression { Expression: { } instance, Member: var member }
                               ? QueryCompilationContext.Model.FindEntityType(instance.Type)?.FindProperty(member)
                               : null);
            return property != null && Unwrap(property.ClrType) == typeof(string) && property.GetTypeMapping().Converter == null
                   && !property.IsSalesforcePicklist() && !property.IsSalesforceReference();
        };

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
    {
        var groups = (SoqlClientGroupsExpression)source.ShaperExpression;
        if (PrepareGroupsLambda(method, lambda, groups.Grouping, groups.Rows) is not { } prepared)
        {
            return null;
        }

        if (method.StartsWith("OrderBy", StringComparison.Ordinal) || method.StartsWith("ThenBy", StringComparison.Ordinal))
        {
            var key = OrderingOfGroups(prepared, groups.Grouping, groups.Rows, out var picklist);
            return ComposeOnGroups(source, result => SalesforceClientGroups.Ordering(method, result, key, picklist));
        }

        return ComposeOnGroups(source, result => SalesforceClientGroups.Call(method, result, prepared));
    }

    /// <summary>
    /// An ordering of the groups (<paramref name="key"/>, prepared for LINQ to Objects): by an enum key mapped to a text
    /// field (<see cref="StoredAsTextKey"/>), the text stored for it (<see cref="SalesforceClientGroups.StoredText"/>), as
    /// Salesforce orders the field, not the enum's order; any other key as it is, with <paramref name="picklist"/> the
    /// order of a string picklist key whose values the model lists (<see cref="PicklistOrderOfKey"/>), or ordinal for an
    /// Id or lookup key.
    /// </summary>
    private LambdaExpression OrderingOfGroups(
        LambdaExpression key, SoqlGroupingExpression grouping, ShapedQueryExpression rows, out IComparer<string?>? picklist)
    {
        // An Id or lookup key case-sensitively, as Salesforce orders Ids (seen in an org: ...cZAAR before ...cfAAB), not as text.
        picklist = (IComparer<string?>?)PicklistOrderOfKey(key, grouping, rows)
                   ?? (key.ReturnType == typeof(string) && GroupKeyProperty(key, grouping, rows)?.IsSalesforceReference() == true ? StringComparer.Ordinal : null);
        return StoredAsTextKey(key, grouping, rows, out var converter)
            ? Expression.Lambda(
                Expression.Call(SalesforceClientGroups.StoredTextMethod, Expression.Convert(key.Body, typeof(object)), Expression.Constant(converter, typeof(ValueConverter))),
                key.Parameters)
            : key;
    }

    /// <summary>
    /// The order of a string picklist whose values the model lists (<c>IsSalesforcePicklist("Hot", ...)</c>) that
    /// <paramref name="selector"/> (over the groups) reads as a key (<see cref="GroupKeyProperty"/>), as Salesforce sorts
    /// it; null for anything else.
    /// </summary>
    private Storage.Internal.SalesforcePicklistOrder? PicklistOrderOfKey(LambdaExpression selector, SoqlGroupingExpression grouping, ShapedQueryExpression rows)
        => selector.ReturnType == typeof(string) && GroupKeyProperty(selector, grouping, rows)?.GetSalesforcePicklistValues() is { } values
            ? new Storage.Internal.SalesforcePicklistOrder(values)
            : null;

    /// <summary>
    /// Whether <paramref name="selector"/> (over the groups) reads an enum key mapped to a text field
    /// (<c>IsSalesforcePicklist(false)</c>, <see cref="GroupKeyProperty"/>), which Salesforce orders by the text stored for
    /// it: with <paramref name="converter"/>, the property's value converter to text (<c>HasConversion&lt;string&gt;()</c>),
    /// or null for its picklist value. False for a converter to anything but text.
    /// </summary>
    private bool StoredAsTextKey(LambdaExpression selector, SoqlGroupingExpression grouping, ShapedQueryExpression rows, out ValueConverter? converter)
    {
        converter = null;
        if (GroupKeyProperty(selector, grouping, rows) is not { } property
            || !property.IsSalesforceTextEnum()
            || (Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType) is not { IsEnum: true })
        {
            return false;
        }

        converter = property.GetValueConverter() ?? property.FindTypeMapping()?.Converter;
        if (converter != null && converter.ProviderClrType != typeof(string))
        {
            converter = null;
            return false;
        }

        return true;
    }

    /// <summary>
    /// The property a selector of the groups reads as it is: the key (<c>g =&gt; g.Key</c>) or a member of a composite key,
    /// also nested (<c>g.Key.Rating</c>, <c>g.Key.Inner.Rating</c>), whose value in the key selector is a property's field
    /// (not a function of it), with the property's type both in the key and in the selector (a nullable one alike, not cast
    /// to another type: <c>GroupBy(l =&gt; (int?)l.Rating)</c> or <c>OrderBy(g =&gt; (int)g.Key)</c> isn't the property's
    /// value). Null for anything else.
    /// </summary>
    private IProperty? GroupKeyProperty(LambdaExpression selector, SoqlGroupingExpression grouping, ShapedQueryExpression rows)
    {
        var group = selector.Parameters[0];
        if (group.Type != grouping.Type || rows.QueryExpression is not SoqlExpression soql)
        {
            return null;
        }

        // A conversion between the type and its nullable form only.
        var body = selector.Body is UnaryExpression { NodeType: ExpressionType.Convert } convert && Unwrap(convert.Operand.Type) == Unwrap(convert.Type)
            ? convert.Operand
            : selector.Body;

        // g.Key.Inner.Rating: the members read from the key, outermost first.
        var members = new Stack<string>();
        var node = body;
        while (node is MemberExpression { Expression: { } instance } member && !(member.Member.Name == nameof(IGrouping<object, object>.Key) && instance == group))
        {
            members.Push(member.Member.Name);
            node = instance;
        }

        if (node is not MemberExpression { Member.Name: nameof(IGrouping<object, object>.Key) })
        {
            return null;
        }

        var value = grouping.KeySelector;
        foreach (var name in members)
        {
            if (KeyMember(value, name) is not { } argument)
            {
                return null;
            }

            value = argument;
        }

        SoqlField? field;
        _quiet++;
        try
        {
            field = Translator(soql).TranslateField(value);
        }
        finally
        {
            _quiet--;
        }

        return field is { Function: null, IsAggregate: false, Property: IProperty property }
               && Unwrap(property.ClrType) == Unwrap(value.Type) && Unwrap(property.ClrType) == Unwrap(body.Type)
            ? property
            : null;

        static Type Unwrap(Type type) => Nullable.GetUnderlyingType(type) ?? type;

        // The argument of a composite key (new { a.Priority, a.Name }) for its member.
        static Expression? KeyMember(Expression composite, string name)
            => composite switch
            {
                NewExpression { Members: { } members } @new => members.Select((m, i) => (m, i)).Where(x => x.m.Name == name).Select(x => @new.Arguments[x.i]).FirstOrDefault(),
                MemberInitExpression init => init.Bindings.OfType<MemberAssignment>().FirstOrDefault(b => b.Member.Name == name)?.Expression,
                // A tuple's ItemN (not past the seventh, in Rest): new ValueTuple<...>(...) or ValueTuple.Create(...).
                NewExpression { Members: null } @new when IsTuple(@new.Type) => TupleItem(@new.Arguments, name),
                MethodCallExpression { Method: { Name: nameof(ValueTuple.Create), DeclaringType: var declaring } } create when declaring == typeof(ValueTuple)
                    => TupleItem(create.Arguments, name),
                _ => null
            };

        static bool IsTuple(Type type) => type.IsGenericType && type.FullName!.StartsWith("System.ValueTuple`", StringComparison.Ordinal);

        static Expression? TupleItem(IReadOnlyList<Expression> arguments, string name)
            => name.StartsWith("Item", StringComparison.Ordinal) && int.TryParse(name.AsSpan(4), out var item) && item >= 1 && item <= Math.Min(7, arguments.Count)
                ? arguments[item - 1]
                : null;
    }

    /// <summary>
    /// The rows of a final GroupBy filtered by a condition on the groups' key alone (<c>g =&gt; g.Key == "Tech"</c>), in
    /// SOQL: the condition over the key selector (<c>a.Industry == "Tech"</c>), when it translates (as a filter of the rows
    /// it has SOQL's semantics, with which the client compares the keys: text ignoring case). Null otherwise, without an
    /// error: the groups are then filtered on the client.
    /// </summary>
    private ShapedQueryExpression? FilterRowsByKey(ShapedQueryExpression rows, SoqlGroupingExpression grouping, LambdaExpression predicate)
    {
        if (!SalesforceClientGroups.ReadsOnlyKey(predicate, grouping.Type) || !SalesforceClientGroups.SameInSoql(predicate, IsTextOfGroups(predicate, grouping, rows)))
        {
            return null;
        }

        var body = SalesforceClientGroups.ReplaceKey(predicate, grouping.KeySelector);
        _quiet++;
        try
        {
            // The condition is already over the rows' shaper, so the lambda's parameter isn't used.
            return TranslateWhere(rows, Expression.Lambda(body, Expression.Parameter(rows.ShaperExpression.Type)));
        }
        finally
        {
            _quiet--;
        }
    }

    /// <summary>
    /// <c>Where</c> of the client groups: on the key alone, before anything but other filters and orderings of the groups,
    /// a filter of the rows in SOQL (see <see cref="FilterRowsByKey"/>); otherwise on the client.
    /// </summary>
    private ShapedQueryExpression? FilterGroups(ShapedQueryExpression source, LambdaExpression predicate)
    {
        var groups = (SoqlClientGroupsExpression)source.ShaperExpression;
        if (SalesforceClientGroups.OnlyFiltersAndOrders(groups.Result)
            && FilterRowsByKey(groups.Rows, groups.Grouping, predicate) is { QueryExpression: SoqlExpression soql } filtered)
        {
            var grouping = new SoqlGroupingExpression(
                groups.Grouping.KeySelector, groups.Grouping.ElementSelector, groups.Grouping.Type, rows: filtered, isClientOnly: groups.Grouping.IsClientOnly);
            return new ShapedQueryExpression(
                    soql.WithClientOperation(((SoqlExpression)source.QueryExpression).ClientOperation),
                    new SoqlClientGroupsExpression(filtered, grouping, groups.Result))
                .UpdateResultCardinality(source.ResultCardinality);
        }

        return ComposeOnGroups(source, nameof(Enumerable.Where), predicate);
    }

    /// <summary>Whether the client groups are in an order: ordered themselves, or their rows (in which order their keys first appear).</summary>
    private static bool GroupsOrdered(ShapedQueryExpression source)
        => source.ShaperExpression is SoqlClientGroupsExpression groups
           && (SalesforceClientGroups.Orders(groups.Result) || groups.Rows.QueryExpression is SoqlExpression { Orderings.Count: > 0 });

    /// <summary>
    /// <c>Last</c>/<c>LastOrDefault</c> of the client groups: the last one (of those matching the predicate). Like
    /// <c>Last</c> of rows, it needs an order.
    /// </summary>
    private ShapedQueryExpression? ComposeLastOnGroups(ShapedQueryExpression source, LambdaExpression? predicate, bool returnDefaultOnEmpty)
    {
        if (!GroupsOrdered(source))
        {
            AddTranslationErrorDetails(
                "Last of the groups of a final GroupBy needs an order: they're in the order their keys first appear in the rows, which "
                + "SOQL returns in no particular order. Order the groups (OrderBy(g => g.Key)) or the rows before GroupBy.");
            return null;
        }

        if (predicate != null && (source = FilterGroups(source, predicate)!) == null)
        {
            return null;
        }

        return ComposeOnGroups(
            source,
            result => SalesforceClientGroups.Call(nameof(Enumerable.TakeLast), result, Expression.Constant(1)),
            returnDefaultOnEmpty ? ResultCardinality.SingleOrDefault : ResultCardinality.Single);
    }

    /// <summary>
    /// <c>Sum</c>, <c>Average</c>, <c>Min</c> or <c>Max</c> of the client groups (<c>Take(5).Max(g =&gt; g.Count())</c>):
    /// one value, with LINQ to Objects' semantics.
    /// </summary>
    private ShapedQueryExpression? ComposeAggregateOnGroups(ShapedQueryExpression source, string method, LambdaExpression? selector, Type resultType)
    {
        LambdaExpression? prepared = null;
        var clientGroups = (SoqlClientGroupsExpression)source.ShaperExpression;
        if (selector != null && (prepared = PrepareGroupsLambda(method, selector, clientGroups.Grouping, clientGroups.Rows)) == null)
        {
            return null;
        }

        var groups = (SoqlClientGroupsExpression)source.ShaperExpression;
        if (SalesforceClientGroups.Aggregate(method, groups.Result.Body, prepared, resultType) == null)
        {
            AddTranslationErrorDetails(
                $"{method} of the groups of a final GroupBy is computed on the client, which can't compute it of "
                + $"{SalesforceClientGroups.DisplayName(prepared?.ReturnType ?? groups.Type)}: pass a selector of a number, date or text "
                + $"({method}(g => g.Count()), {method}(g => g.Key)).");
            return null;
        }

        // Min/Max of an enum key mapped to a text field: by the text stored for it, as Salesforce orders the field.
        if (method is nameof(Queryable.Min) or nameof(Queryable.Max) && prepared != null && StoredAsTextKey(prepared, groups.Grouping, groups.Rows, out var converter))
        {
            return ComposeOnGroups(
                source, result => SalesforceClientGroups.StoredTextAggregate(method, result, prepared, converter, resultType), ResultCardinality.Single);
        }

        return ComposeOnGroups(source, result => SalesforceClientGroups.Aggregate(method, result, prepared, resultType)!, ResultCardinality.Single);
    }

    /// <summary><c>Count</c>, <c>LongCount</c>, <c>Any</c> or <c>All</c> of the client groups: one value.</summary>
    private ShapedQueryExpression? ComposeScalarOnGroups(ShapedQueryExpression source, string method, LambdaExpression? predicate)
    {
        LambdaExpression? prepared = null;
        var clientGroups = (SoqlClientGroupsExpression)source.ShaperExpression;
        if (predicate != null && (prepared = PrepareGroupsLambda(method, predicate, clientGroups.Grouping, clientGroups.Rows)) == null)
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
        if (predicate != null && (source = FilterGroups(source, predicate)!) == null)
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
