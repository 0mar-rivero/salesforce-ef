using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Storage;
using Sussman.EntityFrameworkCore.Salesforce.Infrastructure.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Metadata.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Query.Expressions.Internal;

namespace Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

/// <summary>
/// Translates LINQ operators into a <see cref="SoqlExpression"/>. Operators that SOQL cannot express faithfully
/// return <c>null</c>, which surfaces as EF Core's "could not be translated" error rather than returning wrong results.
/// </summary>
/// <remarks>
/// The value buffer holds the queried object's fields, then each joined parent's fields (one block per entity), then
/// child relationship subquery columns. Scalar projections read from it by index; unused items are removed when the
/// query is compiled.
/// </remarks>
public partial class SalesforceQueryableMethodTranslatingExpressionVisitor : QueryableMethodTranslatingExpressionVisitor
{
    private readonly bool _isSubquery;

    // While above 0, translation errors aren't reported: a translation is only tried (see FilterRowsByKey).
    private int _quiet;

    // While a filter's counts compared with 0 or 1 are tried as Any (see TranslateWhere).
    private bool _countsRewritten;

    public SalesforceQueryableMethodTranslatingExpressionVisitor(
        QueryableMethodTranslatingExpressionVisitorDependencies dependencies,
        QueryCompilationContext queryCompilationContext)
        : base(dependencies, queryCompilationContext, subquery: false)
    {
    }

    protected SalesforceQueryableMethodTranslatingExpressionVisitor(
        SalesforceQueryableMethodTranslatingExpressionVisitor parentVisitor)
        : base(parentVisitor.Dependencies, parentVisitor.QueryCompilationContext, subquery: true)
    {
        _isSubquery = true;
    }

    /// <summary>
    /// A query whose ordering by a <c>??</c> with a constant is sorted on the client (<see cref="SoqlOrdering.Fallback"/>),
    /// when an operator after it (<c>Distinct</c>, <c>DefaultIfEmpty</c>, a final <c>GroupBy</c>, an aggregate) leaves rows
    /// the client can't sort (<see cref="SoqlClientSort.SortsOnClient"/>): refused as it's translated, rather than when
    /// it runs. (A variable's is decided when the query runs.) Returns <paramref name="translated"/>.
    /// </summary>
    private static Expression RefuseUnsortedOrderings(Expression expression, Expression translated)
    {
        if (translated is ShapedQueryExpression { QueryExpression: SoqlExpression soql }
            && soql.Orderings.FirstOrDefault(o => o.Fallback is ConstantExpression) is { } client
            && !SoqlClientSort.SortsOnClient(soql))
        {
            throw new InvalidOperationException(Microsoft.EntityFrameworkCore.Diagnostics.CoreStrings.TranslationFailedWithDetails(
                expression.Print(),
                $"SOQL can't order by '{client.Field.Name} ?? {SoqlClientSort.Describe(client.Fallback!)}': it orders by fields, with their nulls first or last, "
                + "and the fallback may sort anywhere among the field's values. Such rows are sorted on the client, which can't be done when Distinct, "
                + "DefaultIfEmpty, a final GroupBy or an aggregate follows the ordering. Order by the field itself (nulls sort first ascending, last "
                + "descending), use a fallback below or above every value (?? \"\" for text, ?? DateTime.MinValue, ?? decimal.MaxValue), or sort on the "
                + "client after AsEnumerable()."));
        }

        return translated;
    }

    /// <summary>
    /// A subquery ordered by a <c>??</c> with a constant that the client doesn't sort (<see cref="SoqlOrdering.Fallback"/>
    /// without <see cref="SoqlOrdering.SortedOnClient"/>): only a child relationship's children are sorted (and paged) on the
    /// client, so in another subquery (a semi-join, a query of another object in a projection or a <c>SelectMany</c>) the
    /// ordering, and a page after it (which a subquery doesn't refuse as it's translated, see <see cref="PagesClientOrdering"/>),
    /// can't be sent. Refused as it's translated, rather than when it runs.
    /// </summary>
    private static void RefuseUnsortedSubqueries(Expression expression, ShapedQueryExpression shaped)
    {
        if (shaped.QueryExpression is not SoqlExpression soql || Unsorted(soql, nested: false) is not { } client)
        {
            return;
        }

        throw new InvalidOperationException(Microsoft.EntityFrameworkCore.Diagnostics.CoreStrings.TranslationFailedWithDetails(
            expression.Print(),
            $"SOQL can't order by '{client.Field.Name} ?? {SoqlClientSort.Describe(client.Fallback!)}': it orders by fields, with their nulls first or last, "
            + "and the fallback may sort anywhere among the field's values. Such rows are sorted on the client only at the top level (not paged) "
            + "and as a child relationship's children, not in this subquery. Order by the field itself (nulls sort first ascending, last "
            + "descending), use a fallback below or above every value (?? \"\" for text, ?? DateTime.MinValue, ?? decimal.MaxValue), or sort "
            + "on the client after AsEnumerable()."));

        // The first such ordering of the query's subqueries (the query's own, top-level, see RefuseUnsortedOrderings), or null.
        static SoqlOrdering? Unsorted(SoqlExpression query, bool nested)
            => (nested && query.Orderings.FirstOrDefault(o => o is { Fallback: ConstantExpression, SortedOnClient: false }) is { } own ? own : null)
               ?? query.Projection.Where(f => f.Subquery != null).Select(f => Unsorted(f.Subquery!, nested: true)).FirstOrDefault(o => o != null)
               ?? InNode(query.Predicate) ?? InNode(query.Having);

        static SoqlOrdering? InNode(SoqlNode? node)
            => node switch
            {
                SoqlSemiJoin semiJoin => Unsorted(semiJoin.Subquery, nested: true),
                SoqlBinary binary => InNode(binary.Left) ?? InNode(binary.Right),
                SoqlNot not => InNode(not.Operand),
                _ => null
            };
    }

    protected override void AddTranslationErrorDetails(string details)
    {
        if (_quiet == 0)
        {
            base.AddTranslationErrorDetails(details);
        }
    }

    protected override QueryableMethodTranslatingExpressionVisitor CreateSubqueryVisitor()
        => new SalesforceQueryableMethodTranslatingExpressionVisitor(this);

    /// <summary>
    /// A query ending with <c>GroupBy</c> returns the groups: its rows, grouped on the client; one ending with operators of
    /// the groups (other than a Select of the key and aggregates) computes them from there.
    /// </summary>
    public override Expression Translate(Expression expression)
    {
        var translated = base.Translate(expression);
        if (_isSubquery || translated is not ShapedQueryExpression shaped)
        {
            return translated;
        }

        RefuseUnsortedSubqueries(expression, shaped);

        if (shaped.ShaperExpression is SoqlGroupingExpression { Operations.Count: 0, Rows: { } rows } grouping
            && TranslateFinalGroupBy(rows, grouping) is { } groups)
        {
            return RefuseUnsortedOrderings(expression, groups);
        }

        if (TranslateClientGroups(shaped) is { } computed)
        {
            return RefuseUnsortedOrderings(expression, computed);
        }

        RefuseUnsortedOrderings(expression, shaped);

        // Groups returned after an operator of them that couldn't be applied on the client (its lambda reads a navigation,
        // ...): why, rather than that SOQL can't return groups.
        if (shaped.ShaperExpression is SoqlGroupingExpression { Operations.Count: > 0 } or SoqlClientGroupsExpression
            && TranslationErrorDetails != null)
        {
            throw new InvalidOperationException(
                Microsoft.EntityFrameworkCore.Diagnostics.CoreStrings.TranslationFailedWithDetails(expression.Print(), TranslationErrorDetails));
        }

        return translated;
    }

    protected override ShapedQueryExpression CreateShapedQueryExpression(IEntityType entityType)
    {
        var soql = new SoqlExpression(entityType);
        if (QueryCompilationContext.Tags.Contains(SalesforceQueryableExtensions.IncludeDeletedTag))
        {
            soql = soql.WithIncludeDeleted();
        }

        if (!_isSubquery && QueryCompilationContext.Tags.Contains(SalesforceQueryableExtensions.UserModeTag))
        {
            soql = soql.WithUserMode();
        }

        // Reads go through a query job (ExecuteUpdate/ExecuteDelete use the same tag for an ingest job).
        if (!_isSubquery && UsesBulkApi)
        {
            soql = soql.WithBulkApi();
        }

        // HasSalesforceRecordType, or a type of a record type hierarchy: only the records of its record types.
        if (SalesforceRecordTypes.Filter(entityType) is { } recordTypes)
        {
            soql = soql.WithPredicate(SoqlTranslator.RecordTypeCheck("", recordTypes, equal: true));
        }

        return new ShapedQueryExpression(
            soql,
            new StructuralTypeShaperExpression(entityType, Binding(soql, 0), nullable: false));
    }

    protected override Expression VisitExtension(Expression extensionExpression)
    {
        if (extensionExpression is SoslQueryRootExpression search)
        {
            var shaped = CreateShapedQueryExpression(search.EntityType);
            var soql = (SoqlExpression)shaped.QueryExpression;
            if (soql.UserMode || soql.IncludeDeleted || soql.UsesBulkApi)
            {
                throw new InvalidOperationException(
                    $"Search() can't be combined with {(soql.UserMode ? "WithUserMode()" : soql.IncludeDeleted ? "IncludeDeleted()" : "WithBulkApi()")}: SOSL searches don't support it.");
            }

            return shaped.UpdateQueryExpression(soql.AsSearch(search.Terms, search.Scope));
        }

        if (extensionExpression is FromSoqlQueryRootExpression fromSoql)
        {
            // The SOQL text is used as written: it isn't filtered by the entity's record type.
            var shaped = CreateShapedQueryExpression(fromSoql.EntityType);
            return shaped.UpdateQueryExpression(((SoqlExpression)shaped.QueryExpression).ReplacePredicate(null).AsRaw(fromSoql.Format, fromSoql.Arguments));
        }

        return base.VisitExtension(extensionExpression);
    }

    /// <summary>Whether a query's whole predicate is its entity's record type filter (added when the query was created).</summary>
    private static bool IsRecordTypeFilter(SoqlNode predicate, IEntityType entityType)
    {
        var values = predicate switch
        {
            SoqlBinary { Operator: "=", Left: SoqlField { Name: SalesforceRecordTypes.DiscriminatorField }, Right: SoqlValue { Value: ConstantExpression { Value: string name } } }
                => [name],
            SoqlIn { Field.Name: SalesforceRecordTypes.DiscriminatorField } @in
                => @in.Values.Select(v => (v.Value as ConstantExpression)?.Value as string).ToList(),
            _ => null
        };

        return values != null && SalesforceRecordTypes.Filter(entityType) is { } expected && values.SequenceEqual(expected);
    }

    /// <summary>A reference to the value buffer, starting at <paramref name="offset"/> (0 for the whole buffer).</summary>
    internal static ProjectionBindingExpression Binding(SoqlExpression soql, int offset)
        => new(soql, offset, typeof(ValueBuffer));

    private SoqlTranslator Translator(SoqlExpression soql) => new(soql, TranslateSubquery, AddTranslationErrorDetails);

    private static Expression Body(LambdaExpression lambda, Expression shaper)
        => ReplacingExpressionVisitor.Replace(lambda.Parameters[0], shaper, lambda.Body);

    /// <summary>A query whose rows are entities or projections, onto which filters and orderings can be composed.</summary>
    private bool TryGetComposable(ShapedQueryExpression source, out SoqlExpression soql, bool allowConditionalGroups = false)
    {
        if (ChildAggregatesOf(source) != null)
        {
            ReportAfterChildAggregates();
        }

        if (ConditionalGroupsOf(source) != null && !allowConditionalGroups)
        {
            ReportAfterConditionalGroups();
        }

        if (source.QueryExpression is SoqlExpression { IsCount: false, IsRaw: false } soqlExpression
            && (soqlExpression.ClientOperation == null || (allowConditionalGroups && ConditionalGroupsOf(source) != null))
            && source.ShaperExpression is not SoqlGroupingExpression
            && (soqlExpression.GroupBy.Count > 0 || !soqlExpression.IsAggregate))
        {
            soql = soqlExpression;
            return true;
        }

        soql = null!;
        return false;
    }

    /// <summary>
    /// A FromSoql query onto which an operator can be composed: <paramref name="allowed"/> decides from the SOQL's own
    /// clauses (e.g. a filter can't be added after its LIMIT). Otherwise explains why not.
    /// </summary>
    private bool TryGetComposableRaw(
        ShapedQueryExpression source, string operation, Func<SoqlClauses, SoqlExpression, bool> allowed, out SoqlExpression soql)
    {
        soql = null!;
        if (source.QueryExpression is not SoqlExpression { IsRaw: true, IsCount: false } raw)
        {
            return false;
        }

        var clauses = SoqlClauses.Parse(raw.RawSoql!);
        if (clauses == null || !allowed(clauses, raw))
        {
            AddTranslationErrorDetails(
                $"{operation} can't be composed onto this FromSoql query (after its GROUP BY, LIMIT or OFFSET, or onto "
                + "text that isn't SELECT ... FROM ...): put it in the SOQL, or call AsEnumerable() first.");
            return false;
        }

        soql = raw;
        return true;
    }

    #region Filtering, ordering and paging

    protected override ShapedQueryExpression? TranslateWhere(ShapedQueryExpression source, LambdaExpression predicate)
    {
        // Of the groups after another operator of them (Take(5).Where(...)), or of an entity's (GroupBy(c => c.Account)).
        if (ClientGroups(source, convert: source.ShaperExpression is SoqlGroupingExpression { IsClientOnly: true }) is { } groups)
        {
            return FilterGroups(groups, predicate);
        }

        // GroupBy(...).Where(g => g.Count() > 1): HAVING, translated with the Select of the groups.
        if (DeferGroupOperation(source, new SoqlGroupOperation(nameof(Queryable.Where), predicate)) is { } deferred)
        {
            return deferred;
        }

        if (source.QueryExpression is SoqlExpression { ClientOperation.Kind: SoqlClientOperationKind.DefaultIfEmpty })
        {
            return FilterDefaultIfEmpty(source, predicate);
        }

        if (NotAfterConditionalGroupsPage(source) == null)
        {
            return null;
        }

        // a.Contacts.Count > 0: Any, a semi-join, when it translates (not when the children are compared with the row's fields,
        // c.OwnerId != a.OwnerId, which a semi-join can't). Other aggregates of the children, and those: on the client.
        if (!_isSubquery && source.ShaperExpression is not (SoqlGroupingExpression or SoqlClientGroupsExpression))
        {
            if (!_countsRewritten && CountsAsAny(predicate.Body, predicate.Parameters[0]) is var any && any != predicate.Body)
            {
                ShapedQueryExpression? semiJoin;
                _quiet++;
                _countsRewritten = true;
                try
                {
                    semiJoin = TranslateWhere(source, Expression.Lambda(any, predicate.Parameters));
                }
                finally
                {
                    _quiet--;
                    _countsRewritten = false;
                }

                if (semiJoin != null)
                {
                    return semiJoin;
                }
            }

            if (TryFilterByChildAggregates(source, predicate, out var filteredOnClient))
            {
                return filteredOnClient;
            }
        }

        // FromSoql: combined with the SOQL's own WHERE.
        if (source.QueryExpression is SoqlExpression { IsRaw: true })
        {
            if (!TryGetComposableRaw(source, "A filter",
                    (c, raw) => c is { GroupBy: null, Limit: null, Offset: null } && !raw.HasLimitOrOffset, out _))
            {
                return null;
            }
        }
        else if (!TryGetComposable(source, out _, allowConditionalGroups: true) || ((SoqlExpression)source.QueryExpression).HasLimitOrOffset)
        {
            return null;
        }

        var soql = (SoqlExpression)source.QueryExpression;

        var translator = Translator(soql);
        var body = Body(predicate, source.ShaperExpression);
        var translated = translator.TranslatePredicate(body);
        if (translated == null)
        {
            translator.ReportUnmappedMembers(body);
            return null;
        }

        // Salesforce formats values only in the SELECT list (verified against an org: any filter with FORMAT is rejected).
        if (SoqlTranslator.Fields(translated).Any(f => f.Function == "FORMAT"))
        {
            AddTranslationErrorDetails("EF.Functions.Format (FORMAT) can only be selected: SOQL doesn't filter by formatted values. Filter by the field itself.");
            return null;
        }

        // Long text areas, some computed fields: refused by Salesforce (IsSalesforceFilterable(false)). A Where of a final
        // GroupBy's groups on such a key stays on the client (FilterRowsByKey).
        if (SoqlFieldCapabilities.FindNotFilterable(translated) is { } notFilterable)
        {
            AddTranslationErrorDetails(SoqlFieldCapabilities.NotFilterableMessage(notFilterable, soql.GroupBy.Count > 0 ? "HAVING" : "WHERE"));
            return null;
        }

        if (SemiJoinProblem(soql.Predicate is { } existing && soql.GroupBy.Count == 0 ? new SoqlBinary("AND", existing, translated) : translated) is { } problem)
        {
            AddTranslationErrorDetails(problem);
            return null;
        }

        if (translator.Correlation is var (outer, inner))
        {
            // Correlation to an enclosing query only exists in subqueries (child relationships, semi-joins).
            if (!_isSubquery || soql.Correlation != null)
            {
                // c.LastName == a.Name after the relationship's correlation: a comparison with the enclosing row's field.
                if (soql.Correlation != null && soql.Correlation != translator.Correlation)
                {
                    translator.ReportEnclosingComparison((outer, inner), soql.Correlation);
                }

                return null;
            }

            soql = soql.WithCorrelation(outer, inner);
        }

        // Where(x => x.Won > 2) of conditional aggregates, read from other queries: on the client.
        if (soql.GroupBy.Count > 0 && ReadsConditionalAggregate(translated))
        {
            return FilterConditionalGroups(source, soql, translated);
        }

        return translated switch
        {
            SoqlBool { Value: true } => source.UpdateQueryExpression(soql),
            // Filters after GroupBy(...).Select(...) apply to groups.
            _ when soql.GroupBy.Count > 0 => source.UpdateQueryExpression(soql.WithHaving(translated)),
            _ => source.UpdateQueryExpression(soql.WithPredicate(translated))
        };
    }

    /// <summary>
    /// A <c>Where</c> after a top-level <c>DefaultIfEmpty()</c> (<c>.DefaultIfEmpty().Where(c =&gt; c.Title != null)</c>):
    /// the rows filtered in SOQL, or, when the query has no rows, the default row (a null entity) when the condition
    /// holds for it. As on EF Core's relational providers, which filter the row of nulls their <c>LEFT JOIN</c> makes,
    /// the condition is tested as on a record whose fields are all null (<see cref="SoqlClientFilter.HoldsForNulls"/>:
    /// <c>c.Title == null</c> holds, <c>c.Title != null</c> doesn't), where LINQ to Objects would read a member of null.
    /// Whether the query has rows is read only when none match and the condition holds for the default row: a second
    /// query, of the rows before the condition (<c>SELECT Id ... LIMIT 1</c>).
    /// </summary>
    private ShapedQueryExpression? FilterDefaultIfEmpty(ShapedQueryExpression source, LambdaExpression predicate)
    {
        var soql = (SoqlExpression)source.QueryExpression;
        var defaultIfEmpty = soql.ClientOperation!;
        if (_isSubquery || source.ShaperExpression is not StructuralTypeShaperExpression || defaultIfEmpty is not { DefaultRow: DefaultExpression, RowsResult: null }
            || soql.HasLimitOrOffset || soql.IsAggregate || soql.EntityType.FindPrimaryKey() is not { Properties: [var key] })
        {
            AddTranslationErrorDetails(
                "After DefaultIfEmpty(), a Where can filter the rows of a query (without Skip/Take, GroupBy or Distinct) and its default row, the "
                + "null entity, before a Select: filter before DefaultIfEmpty(), or call AsEnumerable() first.");
            return null;
        }

        // The condition alone, then combined with the query's own.
        var unfiltered = soql.WithClientOperation(null);
        if (TranslateOperatorPredicate(source.UpdateQueryExpression(unfiltered.ReplacePredicate(null)), predicate, "a Where after DefaultIfEmpty()") is not { QueryExpression: SoqlExpression filtered })
        {
            return null;
        }

        // A condition of the row that folds to a constant (c is Contact, c.GetType() == typeof(Contact), always true of a row)
        // isn't what it is for the null default row (a type check of null is false): refused. One that doesn't depend on the
        // row (Where(c => true)) holds for the default row as for any.
        var independent = ParameterValueExpression.IsQueryIndependent(predicate.Body);
        if (!independent && (filtered.Predicate == null || HasConstant(filtered.Predicate)))
        {
            AddTranslationErrorDetails(
                "After DefaultIfEmpty(), a Where whose condition of the row is always true or always false (a type check, a key compared "
                + "with null) isn't translated: what it is for the default row, the null entity, differs (a type check of null is false). "
                + "Filter before DefaultIfEmpty(), or call AsEnumerable() first.");
            return null;
        }

        if (filtered.Predicate is not { } condition)
        {
            return source;
        }

        if (SoqlClientFilter.NullsBlocker(condition) != null)
        {
            AddTranslationErrorDetails(
                "After DefaultIfEmpty(), a Where is tested on the default row as on a record whose fields are all null, as relational providers "
                + "test their row of nulls, which the provider does for null checks, ==, !=, Contains of a list, StartsWith/EndsWith/Contains and "
                + "ranges of numbers, dates, date/times and text (a null text sorts first), not picklist or Id ranges, functions of fields, multi-select picklists or "
                + "subqueries: filter before DefaultIfEmpty(), or call AsEnumerable() first.");
            return null;
        }

        var combined = defaultIfEmpty.Condition is { } previous ? new SoqlBinary("AND", previous, condition) : condition;
        // The rows before the first condition: whether there are any.
        var exists = defaultIfEmpty.ExistsQuery
                     ?? unfiltered.WithProjection([SoqlExpression.CreateField(key)], []).WithOrderings([]).WithLimit(Expression.Constant(1)).WithoutBulkApi();
        return source.UpdateQueryExpression(
            filtered.ReplacePredicate(unfiltered.Predicate is { } own ? new SoqlBinary("AND", own, condition) : condition)
                .WithClientOperation(defaultIfEmpty with { Condition = combined, ExistsQuery = exists }));
    }

    // Whether a condition has a constant part (SoqlBool), as a condition of the row that folded does.
    private static bool HasConstant(SoqlNode node)
        => node switch
        {
            SoqlBool => true,
            SoqlBinary { Operator: "AND" or "OR" } logical => HasConstant(logical.Left) || HasConstant(logical.Right),
            SoqlNot not => HasConstant(not.Operand),
            _ => false
        };

    protected override ShapedQueryExpression? TranslateOrderBy(ShapedQueryExpression source, LambdaExpression keySelector, bool ascending)
        => TranslateOrdering(source, keySelector, ascending, thenBy: false);

    protected override ShapedQueryExpression? TranslateThenBy(ShapedQueryExpression source, LambdaExpression keySelector, bool ascending)
        => TranslateOrdering(source, keySelector, ascending, thenBy: true);

    private ShapedQueryExpression? TranslateOrdering(ShapedQueryExpression source, LambdaExpression keySelector, bool ascending, bool thenBy)
    {
        if (ClientGroups(source, convert: source.ShaperExpression is SoqlGroupingExpression { IsClientOnly: true }) is { } groups)
        {
            return ComposeOnGroups(
                groups,
                thenBy
                    ? ascending ? nameof(Enumerable.ThenBy) : nameof(Enumerable.ThenByDescending)
                    : ascending ? nameof(Enumerable.OrderBy) : nameof(Enumerable.OrderByDescending),
                keySelector);
        }

        // GroupBy(...).OrderBy(g => g.Key): ordered with the Select of the groups.
        if (DeferGroupOperation(source, new SoqlGroupOperation(thenBy ? nameof(Queryable.ThenBy) : nameof(Queryable.OrderBy), keySelector, ascending)) is { } deferred)
        {
            return deferred;
        }

        if (NotAfterConditionalGroupsPage(source) == null)
        {
            return null;
        }

        // An OrderBy of groups ordered on the client replaces their orderings there too.
        var conditionalGroups = ConditionalGroupsOf(source);
        if (conditionalGroups != null && !thenBy)
        {
            source = WithConditionalGroups(source, conditionalGroups with { GroupOrderings = [] });
            conditionalGroups = ConditionalGroupsOf(source);
        }

        // OrderByDescending(a => a.Contacts.Count): sorted on the client.
        if (!_isSubquery && source.ShaperExpression is not SoqlGroupingExpression
            && TryOrderByChildAggregates(source, keySelector, ascending, thenBy, out var orderedOnClient))
        {
            return orderedOnClient;
        }

        SoqlExpression soql;
        if (source.QueryExpression is SoqlExpression { IsRaw: true })
        {
            // FromSoql: replaces the SOQL's ORDER BY.
            if (!TryGetComposableRaw(source, "An ordering",
                    (c, raw) => c is { Limit: null, Offset: null, GroupBy: null } && !raw.HasLimitOrOffset, out soql)
                || (thenBy && soql.Orderings.Count == 0 && !soql.IsOrderedByConstant))
            {
                return null;
            }
        }
        else if (!TryGetComposable(source, out soql, allowConditionalGroups: true) || soql.HasLimitOrOffset
                 || (thenBy && soql.Orderings.Count == 0 && !soql.IsOrderedByConstant && conditionalGroups is not { GroupOrderings.Count: > 0 }))
        {
            return null;
        }

        // OrderBy(c => 3), OrderBy(c => variable): every row has the same key, so it doesn't order (EF Core's relational
        // providers order by a constant too). The query is unordered for Last and ElementAt; a ThenBy after it orders.
        if (ParameterValueExpression.IsQueryIndependent(keySelector.Body))
        {
            return thenBy ? source : source.UpdateQueryExpression(soql.WithConstantOrdering());
        }

        var translator = Translator(soql);
        var key = Body(keySelector, source.ShaperExpression);
        // (A ?? of a default expression is a projected read the shaper defaults, which is the field.)
        if (SoqlTranslator.StripConvert(key) is BinaryExpression { NodeType: ExpressionType.Coalesce, Conversion: null, Right: not DefaultExpression } coalesce)
        {
            return TranslateCoalesceOrdering(source, soql, translator, coalesce, ascending, thenBy);
        }

        // OrderBy(c => c.Birthdate.GetValueOrDefault().Year): SOQL orders rows by fields, not by functions of them
        // (CALENDAR_YEAR), and has no fallback for the nulls.
        if (SoqlTranslator.CoalesceOf(key) is { } memberOf && memberOf != SoqlTranslator.StripConvert(key))
        {
            // Only a date's year and date order as the date itself does (months, days and hours of different dates interleave).
            var ordersAsTheDate = SoqlTranslator.StripConvert(key) is MemberExpression { Member.Name: nameof(DateTime.Year) or nameof(DateTime.Date) };
            AddTranslationErrorDetails(
                "SOQL can't order by a member of a ?? of a field (c.Birthdate.GetValueOrDefault().Year): it orders rows by fields, not by their parts (a date's Year, Month, Day), "
                + "and has no fallback for a null field. "
                + (ordersAsTheDate
                    ? "Order by the ?? itself (OrderBy(c => c.Birthdate ?? cutoff), whose order is also an order by its year and date), or sort on the client after AsEnumerable()."
                    : "Sort on the client after AsEnumerable()."));
            return null;
        }

        var field = translator.TranslateField(key);

        // Ordering by a polymorphic parent's field (t.WhatAccount.Name) would sort records whose parent is of another type
        // by that parent's name, while in EF Core their value is null.
        if (field?.PolymorphicType != null)
        {
            AddTranslationErrorDetails(
                $"Ordering by a field of the polymorphic relationship '{field.PolymorphicPath}' isn't supported: SOQL would order "
                + $"records whose parent isn't a {field.PolymorphicType} by that parent's value. Order on the client after AsEnumerable().");
            return null;
        }

        if (field?.ProviderClrType == typeof(byte[]))
        {
            AddTranslationErrorDetails($"SOQL can't order by the binary field '{field.Name}'.");
            return null;
        }

        // Long text areas, some computed fields: refused by Salesforce (IsSalesforceSortable(false)).
        if (field != null && SoqlFieldCapabilities.NotSortable(field) is { } notSortable)
        {
            AddTranslationErrorDetails(notSortable);
            return null;
        }

        if (field?.Function is "toLabel" or "FORMAT")
        {
            AddTranslationErrorDetails($"SOQL can't sort by {field.Function}({field.Name}): sort by the field itself (its API value), or on the client after AsEnumerable().");
            return null;
        }

        // Functions (aggregates, date functions) can only be ordered by in grouped queries; DISTANCE in any.
        if (field == null || field.Subquery != null || (field.Function is not (null or "DISTANCE") && soql.GroupBy.Count == 0))
        {
            // OrderByDescending(a => a.Contacts.Count): SOQL orders by fields only.
            if ((key is UnaryExpression { NodeType: ExpressionType.Convert } convert ? convert.Operand : key) is MethodCallExpression
                {
                    Method.Name: nameof(Queryable.Count) or nameof(Queryable.LongCount) or nameof(Queryable.Sum) or nameof(Queryable.Max)
                        or nameof(Queryable.Min) or nameof(Queryable.Average),
                    Arguments: [var aggregated, ..]
                } && typeof(IQueryable).IsAssignableFrom(aggregated.Type))
            {
                AddTranslationErrorDetails(
                    "SOQL can't order rows by an aggregate of their children or of another query's records: add a roll-up summary field "
                    + "(of a master-detail relationship) and order by it, project the aggregate and order on the client after AsEnumerable() "
                    + "(Select(a => new { a.Name, Contacts = a.Contacts.Count() })), or group the children instead "
                    + "(context.Contacts.GroupBy(c => c.AccountId).Select(g => new { g.Key, Count = g.Count() }).OrderByDescending(x => x.Count)).");
            }

            // OrderBy(a => a.Name.ToLower()): Salesforce orders text ignoring the case of ASCII letters already, but not of
            // others, which it sorts by code point (checked in an org), so ordering by the field isn't ordering by it lowered.
            if (SoqlTranslator.CaseConversion(key) is ({ } converted, _, var conversion) && translator.TranslateField(converted) is { } convertedField)
            {
                AddTranslationErrorDetails(
                    $"SOQL can't order by {conversion}() of a field. Salesforce orders text ignoring the case of ASCII letters already "
                    + $"('Acme' and 'ACME' tie): order by the field itself (ORDER BY {convertedField.Name}), which orders as {conversion}() "
                    + "would for ASCII text, but not for other letters, which Salesforce sorts by code point with case ('É' before 'é', "
                    + "both after 'z'); or order on the client after AsEnumerable().");
                return null;
            }

            // OrderBy(c => c.Priority == "High" ? 0 : 1): SOQL has no CASE.
            if (SoqlTranslator.StripConvert(key) is ConditionalExpression)
            {
                AddTranslationErrorDetails(
                    "SOQL orders rows by fields, not by a ?: (it has no CASE). A picklist already sorts in the order of its values' definition, not "
                    + "alphabetically (OrderBy(c => c.Priority)); for another order, order by a formula field that computes it, or on the client after AsEnumerable().");
                return null;
            }

            translator.ReportUnmappedMembers(key);
            return null;
        }

        // By a conditional aggregate, read from other queries: on the client.
        if (soql.GroupBy.Count > 0 && OrderConditionalGroups(source, soql, field, ascending, thenBy, out var refused) is var onClient && (onClient != null || refused))
        {
            return onClient;
        }

        var ordering = new SoqlOrdering(field, ascending);
        return source.UpdateQueryExpression(soql.WithOrderings(thenBy ? [..soql.Orderings, ordering] : [ordering]));
    }

    /// <summary>
    /// <c>OrderBy(a =&gt; a.AnnualRevenue ?? 0)</c> (also <c>GetValueOrDefault()</c>, and in a <c>ThenBy</c>): SOQL orders
    /// by fields, with their nulls first or last, so the coalesce is the field's ordering when the fallback sorts below
    /// every value the field can hold (nulls first ascending, as sent by default) or above them (<c>NULLS LAST</c>
    /// ascending; <see cref="SoqlClientSort.IsBeyondValues"/>), or when the field is never null. Otherwise the fallback (a constant or a
    /// variable) may sort anywhere among the values, so the rows are sorted on the client
    /// (<see cref="SoqlOrdering.Fallback"/>, <see cref="SoqlClientSort"/>), and a page of them can't follow.
    /// </summary>
    private ShapedQueryExpression? TranslateCoalesceOrdering(
        ShapedQueryExpression source, SoqlExpression soql, SoqlTranslator translator, BinaryExpression coalesce, bool ascending, bool thenBy)
    {
        var fallback = coalesce.Right;
        if (!ParameterValueExpression.IsQueryIndependent(fallback))
        {
            AddTranslationErrorDetails(
                $"SOQL orders by fields, not by a ?? of a field with another field or a computed value ('{coalesce}'): order by a formula field "
                + "that applies the fallback (BLANKVALUE(Field, OtherField)), or sort on the client after AsEnumerable().");
            return null;
        }

        var field = translator.TranslateField(coalesce.Left);
        if (field is not { IsPlainField: true, Arguments: null, Function: null, IsAggregate: false, Subquery: null, PolymorphicType: null }
            || field.ProviderClrType == typeof(byte[]))
        {
            if (field?.PolymorphicType != null)
            {
                AddTranslationErrorDetails(
                    $"Ordering by a field of the polymorphic relationship '{field.PolymorphicPath}' isn't supported: SOQL would order "
                    + $"records whose parent isn't a {field.PolymorphicType} by that parent's value. Order on the client after AsEnumerable().");
            }
            else
            {
                translator.ReportUnmappedMembers(coalesce.Left);
            }

            return null;
        }

        // Long text areas, some computed fields: refused as an ordering by the field is (IsSalesforceSortable(false)).
        if (SoqlFieldCapabilities.NotSortable(field) is { } notSortable)
        {
            AddTranslationErrorDetails(notSortable);
            return null;
        }

        // The field's own ordering when it's the same: SOQL sends it.
        SoqlOrdering? ordering = !SoqlTranslator.MayBeNull(field, soql) || fallback is ConstantExpression { Value: null }
            ? new SoqlOrdering(field, ascending)
            : fallback is ConstantExpression { Value: { } value } && SoqlClientSort.IsBeyondValues(field, value) is { } above
                ? new SoqlOrdering(field, ascending) { NullsHigh = above }
                : null;

        // A constant that may sort among the values: sorted on the client, so refused where the client can't sort. A variable
        // (also DateTime.MinValue, new DateOnly(...), string.Empty: EF Core makes them query parameters) is sorted on the
        // client where it can, otherwise decided when the query runs (SalesforceQuerySqlGenerator): SOQL's ordering if
        // its value is below or above every value, refused if not.
        if (ordering == null && fallback is ConstantExpression && (soql.GroupBy.Count > 0 || soql.IsRaw || soql.IsSearch))
        {
            AddTranslationErrorDetails(
                $"SOQL can't order by '{field.Name} ?? {SoqlClientSort.Describe(fallback)}': it orders by fields, with their nulls first or last, and the fallback may "
                + "sort anywhere among the field's values. The rows of a query that's grouped, a FromSoql query or a search aren't sorted on the client: "
                + "order by the field itself (nulls sort first ascending, last descending), or sort on the client after AsEnumerable().");
            return null;
        }

        ordering ??= new SoqlOrdering(field, ascending) { Fallback = fallback };
        var orderings = thenBy ? [..soql.Orderings, ordering] : new List<SoqlOrdering> { ordering };
        if (orderings.Any(o => o.Fallback is ConstantExpression) && SoqlClientSort.Blocker(orderings, ComparesTextOnClient) is { } problem)
        {
            AddTranslationErrorDetails(
                $"SOQL can't order by a ?? of a field ('{(orderings.First(o => o.Fallback is ConstantExpression) is var client ? $"{client.Field.Name} ?? {SoqlClientSort.Describe(client.Fallback!)}" : "")}'): "
                + "it orders by fields, with their nulls first or last, and the fallback may sort anywhere among the field's values, so the rows are sorted "
                + $"on the client, which can't be done here: {problem}. Order by the field itself (nulls sort first ascending, last descending), use a "
                + "fallback below or above every value (?? \"\" for text, ?? DateTime.MinValue, ?? decimal.MaxValue), or sort on the client after AsEnumerable().");
            return null;
        }

        return source.UpdateQueryExpression(soql.WithOrderings(orderings));
    }

    /// <summary>
    /// Why a page (Skip, Take, First, Last, ElementAt) can't follow an ordering sorted on the client, or null. Of a
    /// subquery, the page is taken where it's used: of children sorted on the client, by the client too (see
    /// TranslateCollection); elsewhere (a semi-join) the subquery's own rules refuse a page.
    /// </summary>
    private string? PagesClientOrdering(SoqlExpression soql)
        => !_isSubquery && soql.Orderings.FirstOrDefault(o => o.Fallback is ConstantExpression) is { } client
            ? $"SOQL can't order by '{client.Field.Name} ?? {SoqlClientSort.Describe(client.Fallback!)}': it orders by fields, with their nulls first or last, and the fallback may "
              + "sort anywhere among the field's values. Such rows are sorted on the client, so Skip, Take, First, Last or ElementAt can't follow "
              + "(Salesforce would take the page in another order). Order by the field itself (nulls sort first ascending, last descending), use a "
              + "fallback below or above every value (?? \"\" for text, ?? DateTime.MinValue, ?? decimal.MaxValue), order by a formula field "
              + "that applies the fallback (BLANKVALUE(Field, 0)), or page on the client after AsEnumerable()."
            : null;

    protected override ShapedQueryExpression? TranslateTake(ShapedQueryExpression source, Expression count)
    {
        // Of groups: a group spans rows, so the page of them is taken on the client.
        if (ClientGroups(source, convert: true) is { } groups)
        {
            return IsValue(count) ? ComposeOnGroups(groups, result => SalesforceClientGroups.Call(nameof(Enumerable.Take), result, count)) : null;
        }

        if (ConditionalGroupsOf(source) is { } conditionalGroups)
        {
            return PageConditionalGroups(source, conditionalGroups, count, skip: false);
        }

        // Of rows filtered or ordered by their children's aggregates: on the client, after them.
        if (ChildAggregatesOf(source) is { } aggregates)
        {
            return PageChildAggregates(source, aggregates, nameof(Queryable.Take), count);
        }

        if (source.QueryExpression is SoqlExpression paged && PagesClientOrdering(paged) is { } pagesClient)
        {
            AddTranslationErrorDetails(pagesClient);
            return null;
        }

        // Take after Take would need min(a, b); not worth emulating.
        if (!IsValue(count)
            || (TryGetComposable(source, out var soql)
                ? soql.Limit != null
                : !TryGetComposableRaw(source, "Take", (c, raw) => c.Limit == null && raw.Limit == null, out soql)))
        {
            return null;
        }

        return source.UpdateQueryExpression(soql.WithLimit(count));
    }

    protected override ShapedQueryExpression? TranslateSkip(ShapedQueryExpression source, Expression count)
    {
        if (ClientGroups(source, convert: true) is { } groups)
        {
            return IsValue(count) ? ComposeOnGroups(groups, result => SalesforceClientGroups.Call(nameof(Enumerable.Skip), result, count)) : null;
        }

        if (ConditionalGroupsOf(source) is { } conditionalGroups)
        {
            return PageConditionalGroups(source, conditionalGroups, count, skip: true);
        }

        if (ChildAggregatesOf(source) is { } aggregates)
        {
            return PageChildAggregates(source, aggregates, nameof(Queryable.Skip), count);
        }

        if (source.QueryExpression is SoqlExpression paged && PagesClientOrdering(paged) is { } pagesClient)
        {
            AddTranslationErrorDetails(pagesClient);
            return null;
        }

        // SOQL applies OFFSET before LIMIT, so Take(n).Skip(m) can't be expressed.
        if (!IsValue(count)
            || (TryGetComposable(source, out var soql)
                ? soql.HasLimitOrOffset
                : !TryGetComposableRaw(source, "Skip",
                    (c, raw) => c is { Limit: null, Offset: null } && !raw.HasLimitOrOffset, out soql)))
        {
            return null;
        }

        return source.UpdateQueryExpression(soql.WithOffset(count));
    }

    #endregion

    #region Projection and relationships

    protected override ShapedQueryExpression TranslateSelect(ShapedQueryExpression source, LambdaExpression selector)
    {
        // Of the groups after another operator of them (Take(5).Select(g => new { g.Key, Count = g.Count() })).
        if (ClientGroups(source, convert: false) is { } groups)
        {
            return ComposeOnGroups(groups, nameof(Enumerable.Select), selector)!;
        }

        // EF Core reports a translation failure for a null result.
        if (source.QueryExpression is not SoqlExpression { IsCount: false } soql)
        {
            return null!;
        }

        if (source.ShaperExpression is SoqlGroupingExpression grouping)
        {
            if (grouping.IsClientOnly)
            {
                // GroupBy(c => 1).Select(g => new { ... }): the idiom for several aggregates of all the rows in one query.
                if (ParameterValueExpression.IsQueryIndependent(grouping.KeySelector))
                {
                    AddTranslationErrorDetails(
                        "SOQL can't group by a constant: compute each aggregate of all the rows with its own query (query.Count(), query.Max(c => c.CreatedDate)), "
                        + "or group by a field with few values (GroupBy(c => c.IsClosed)) and combine the groups on the client.");
                }

                return null!;
            }

            // A Select reading the groups' elements (not only their key and aggregates), which GROUP BY can't compute,
            // after the groups' Where or OrderBy is applied on the client with them, as it is after Take. Without those,
            // or reading only aggregates, it's GROUP BY's (and refused when that can't compute it).
            // (Conditional aggregates, g.Where(o => o.IsWon).Count(), are GROUP BY's too, from other queries of the groups.)
            if (grouping.Operations.Count > 0 && SalesforceClientGroups.ReadsElementsBeyondAggregates(selector))
            {
                ShapedQueryExpression? grouped;
                _quiet++;
                try
                {
                    grouped = TranslateGroupSelect(soql, grouping, Body(selector, grouping));
                }
                finally
                {
                    _quiet--;
                }

                if (grouped != null)
                {
                    return grouped;
                }

                if (ClientGroups(source, convert: true) is { } converted)
                {
                    return ComposeOnGroups(converted, nameof(Enumerable.Select), selector)!;
                }
            }

            return TranslateGroupSelect(soql, grouping, Body(selector, grouping))!;
        }

        if (selector.Body == selector.Parameters[0])
        {
            return source;
        }

        // After DefaultIfEmpty, a value that doesn't depend on the row (Select(_ => "Foo")) is the default row's too; one that
        // does is the projection of a row of nulls (Select(e => e.Name) is null, as on relational providers, and a value
        // type's default), the entity null and its child relationships empty.
        var defaultIfEmpty = soql.ClientOperation is { Kind: SoqlClientOperationKind.DefaultIfEmpty } operation ? operation : null;
        if (defaultIfEmpty != null && ParameterValueExpression.IsQueryIndependent(selector.Body))
        {
            return source.UpdateQueryExpression(soql.WithClientOperation(defaultIfEmpty with { DefaultRow = selector.Body }))
                .UpdateShaperExpression(selector.Body);
        }

        if (defaultIfEmpty is { DefaultRow: not (null or DefaultExpression) })
        {
            AddTranslationErrorDetails(
                "After DefaultIfEmpty() and a Select of a value that doesn't depend on the row, Select can't project the row: "
                + "project it before, or call AsEnumerable() first.");
            return null!;
        }

        // DefaultIfEmpty() of values projected before it (Select(o => o.Amount + 1).DefaultIfEmpty()): the default row is the
        // values' default, not a row of nulls, so the selector is applied to it: a value type's (x * 2 of 0, of a null int?
        // null), and a reference type's null is refused (LINQ's selector would read a member of null).
        if (defaultIfEmpty is { DefaultRow: DefaultExpression defaultValue } && source.ShaperExpression is not StructuralTypeShaperExpression)
        {
            if (!defaultValue.Type.IsValueType)
            {
                AddTranslationErrorDetails(
                    "After a Select and DefaultIfEmpty(), whose default is null, another Select can't project it: project once, after "
                    + "DefaultIfEmpty() (.DefaultIfEmpty().Select(o => new { o.Name })), or call AsEnumerable() first.");
                return null!;
            }

            var valuesRewriter = new ProjectionRewriter(this, soql);
            var valuesBody = valuesRewriter.Visit(Body(selector, source.ShaperExpression))!;
            if (valuesRewriter.Failed || HasSubquery(valuesBody))
            {
                return null!;
            }

            return source.UpdateQueryExpression(valuesRewriter.Soql.WithClientOperation(defaultIfEmpty with { DefaultRow = Body(selector, defaultValue) }))
                .UpdateShaperExpression(valuesBody);
        }

        var shaper = defaultIfEmpty != null ? new NullableEntities().Visit(source.ShaperExpression) : source.ShaperExpression;
        var rewriter = new ProjectionRewriter(this, soql);
        var body = rewriter.Visit(Body(selector, shaper))!;

        if (rewriter.Failed || HasSubquery(body))
        {
            if (defaultIfEmpty != null)
            {
                AddTranslationErrorDetails(
                    "After DefaultIfEmpty(), Select can project the row's fields (null for the default row) and child relationships (none), "
                    + "but not another query: project before DefaultIfEmpty(), or call AsEnumerable() first.");
            }

            return null!;
        }

        return source.UpdateQueryExpression(defaultIfEmpty != null ? rewriter.Soql.WithClientOperation(defaultIfEmpty with { DefaultRow = null }) : rewriter.Soql)
            .UpdateShaperExpression(body);
    }

    /// <summary>The entities of a shaper as nullable: after DefaultIfEmpty(), the default row's are null.</summary>
    private sealed class NullableEntities : ExpressionVisitor
    {
        protected override Expression VisitExtension(Expression node)
            => node is StructuralTypeShaperExpression entity ? entity.MakeNullable() : base.VisitExtension(node);
    }

    /// <summary>
    /// Replaces field accesses with value-buffer reads, and translates collection navigations into child
    /// relationship subqueries.
    /// </summary>
    private sealed class ProjectionRewriter(SalesforceQueryableMethodTranslatingExpressionVisitor visitor, SoqlExpression soql)
        : ExpressionVisitor
    {
        public SoqlExpression Soql { get; private set; } = soql;
        public bool Failed { get; private set; }

        public override Expression? Visit(Expression? node)
        {
            if (node == null || Failed || node is StructuralTypeShaperExpression or SoqlCollectionShaperExpression)
            {
                return node;
            }

            var resolved = new SoqlTranslator(Soql).Resolve(node);
            if (resolved is { IsOuter: false, Index: >= 0, Field.IsPlainField: true } reference)
            {
                return ServerValue(CreateRead(Soql, reference.Field, reference.Index, node.Type));
            }

            // A polymorphic parent's field ((t.What.Value as Account).Name): selected inside TYPEOF What WHEN Account, and
            // null when the parent is of another type (or there's none).
            if (resolved is { IsOuter: false, Field: { IsPlainField: true, PolymorphicType: not null } polymorphic })
            {
                // TYPEOF can't select the record type a parent's class is chosen by.
                if (polymorphic.Property is { } discriminator && Metadata.Internal.SalesforceRecordTypes.IsDiscriminator(discriminator))
                {
                    visitor.AddTranslationErrorDetails(
                        $"A polymorphic parent's record type ('{discriminator.Name}') can't be projected through TYPEOF. Project a field of the parent instead.");
                    Failed = true;
                    return node;
                }

                var existing = Soql.Projection.ToList().FindIndex(f =>
                    f is { IsPlainField: true, Alias: null }
                    && string.Equals(f.Name, polymorphic.Name, StringComparison.OrdinalIgnoreCase) && f.PolymorphicType == polymorphic.PolymorphicType);
                if (existing < 0)
                {
                    existing = Soql.Projection.Count;
                    Soql = Soql.WithProjection([..Soql.Projection, polymorphic], Soql.Blocks);
                }

                // Other parent types are routine here: a non-nullable member reads as its default for them.
                var read = CreateRead(Soql, Soql.Projection[existing], existing, MakeNullable(node.Type));
                return ServerValue(read.Type == node.Type ? read : Expression.Coalesce(read, Expression.Default(node.Type)));
            }

            // What, or What.Value, left for the client: in a projection, the parent is never loaded (Include doesn't apply), so it'd be empty.
            if (PolymorphicLookup(node) is var (lookupOwner, union))
            {
                var lookup = union.Property;
                var alternatives = union.Types.Select(t => $"(x.{lookup.Name}.Value as {t.Name}).Name").Take(2).ToList();
                visitor.AddTranslationErrorDetails(
                    $"The polymorphic lookup '{lookupOwner.DisplayName()}.{lookup.Name}' can't be read or tested in a projection: its parent isn't loaded there. "
                    + $"Project the parent's fields ({string.Join(" ?? ", alternatives)}: null when the parent is of another type), its Id "
                    + $"(x.{union.ForeignKeyPropertyName}), or load the entities with Include(x => x.{lookup.Name}) and use {lookup.Name}.Value afterwards.");
                Failed = true;
                return node;
            }

            // c.Account == null: the parent's Id, rather than every field of the parent.
            if (node is BinaryExpression { NodeType: ExpressionType.Equal or ExpressionType.NotEqual } nullCheck
                && (SoqlTranslator.StripConvert(nullCheck.Right) is ConstantExpression { Value: null } ? nullCheck.Left
                    : SoqlTranslator.StripConvert(nullCheck.Left) is ConstantExpression { Value: null } ? nullCheck.Right : null) is { } tested
                && SoqlTranslator.StripConvert(tested) is StructuralTypeShaperExpression { IsNullable: true, StructuralType: IEntityType parentType } parentShaper
                && parentType.FindPrimaryKey()?.Properties is [{ PropertyInfo: { } keyInfo } keyProperty]
                && !keyProperty.ClrType.IsValueType
                && new SoqlTranslator(Soql).Resolve(Expression.Property(parentShaper, keyInfo))
                    is { IsOuter: false, Index: >= 0, Field: { IsPlainField: true, RecordTypes: null, PolymorphicType: null } } parentKey)
            {
                return Expression.MakeBinary(
                    nullCheck.NodeType,
                    CreateRead(Soql, parentKey.Field, parentKey.Index, keyProperty.ClrType),
                    Expression.Constant(null, keyProperty.ClrType));
            }

            // EF.Functions.Highlight(a.Name) in a search: Name, read from highlight.Name (WITH HIGHLIGHT)
            if (node is MethodCallExpression { Method.Name: nameof(SalesforceDbFunctionsExtensions.Highlight) } highlightCall
                && highlightCall.Method.DeclaringType == typeof(SalesforceDbFunctionsExtensions))
            {
                if (!Soql.IsSearch)
                {
                    visitor.AddTranslationErrorDetails("EF.Functions.Highlight can only be used in a Search() query: highlights are SOSL's.");
                    Failed = true;
                    return node;
                }

                if (visitor.Translator(Soql).TranslateField(highlightCall.Arguments[1]) is not { IsPlainField: true } text
                    || text.Name.Contains('.', StringComparison.Ordinal) || text.ProviderClrType != typeof(string))
                {
                    visitor.AddTranslationErrorDetails(
                        $"EF.Functions.Highlight needs a text field of the searched object, not '{highlightCall.Arguments[1]}'.");
                    Failed = true;
                    return node;
                }

                var index = Soql.Projection.Count;
                var item = text with { Function = "highlight", Property = null, IsOptional = true };
                Soql = Soql.WithProjection([..Soql.Projection, item], Soql.Blocks);
                return ServerValue(CreateRead(Soql, item, index, node.Type));
            }

            // EF.Functions.Distance(s.Location, lat, lon, unit) => DISTANCE(...) d0 in the SELECT list
            if (node is MethodCallExpression { Method.Name: nameof(SalesforceDbFunctionsExtensions.Distance) } distanceCall
                && distanceCall.Method.DeclaringType == typeof(SalesforceDbFunctionsExtensions))
            {
                if (visitor.Translator(Soql).TranslateField(distanceCall) is not { Function: "DISTANCE" } distance)
                {
                    Failed = true;
                    return node;
                }

                var index = Soql.Projection.Count;
                var item = distance with { Alias = "d" + Soql.Projection.Count(f => f.Function == "DISTANCE") };
                Soql = Soql.WithProjection([..Soql.Projection, item], Soql.Blocks);
                return ServerValue(CreateRead(Soql, item, index, node.Type));
            }

            // Rollup/Cube/Grouping outside of a GroupBy key or its Select: the translator says where they go.
            if (node is MethodCallExpression { Method.Name: nameof(SalesforceDbFunctionsExtensions.Rollup) or nameof(SalesforceDbFunctionsExtensions.Cube) or nameof(SalesforceDbFunctionsExtensions.Grouping) } subtotals
                && subtotals.Method.DeclaringType == typeof(SalesforceDbFunctionsExtensions))
            {
                visitor.Translator(Soql).TranslateField(subtotals);
                Failed = true;
                return node;
            }

            // EF.Functions.ToLabel(a.Industry) => toLabel(Industry) tl0, EF.Functions.Format(a.AnnualRevenue) => FORMAT(AnnualRevenue) fm0
            if (node is MethodCallExpression { Method.Name: nameof(SalesforceDbFunctionsExtensions.ToLabel) or nameof(SalesforceDbFunctionsExtensions.Format) } labelCall
                && labelCall.Method.DeclaringType == typeof(SalesforceDbFunctionsExtensions))
            {
                if (visitor.Translator(Soql).TranslateField(labelCall) is not { Function: "toLabel" or "FORMAT" } labeled)
                {
                    Failed = true;
                    return node;
                }

                var prefix = labeled.Function == "toLabel" ? "tl" : "fm";
                var index = Soql.Projection.Count;
                var item = labeled with { Alias = prefix + Soql.Projection.Count(f => f.Function == labeled.Function) };
                Soql = Soql.WithProjection([..Soql.Projection, item], Soql.Blocks);
                return ServerValue(CreateRead(Soql, item, index, node.Type));
            }

            // EF.Functions.ConvertCurrency(o.Amount) => convertCurrency(Amount) in the SELECT list
            if (node is MethodCallExpression { Method.Name: nameof(SalesforceDbFunctionsExtensions.ConvertCurrency) } call
                && call.Method.DeclaringType == typeof(SalesforceDbFunctionsExtensions))
            {
                if (new SoqlTranslator(Soql).TranslateField(call.Arguments[1]) is not { IsPlainField: true } currencyField)
                {
                    Failed = true;
                    return node;
                }

                if (currencyField.PolymorphicType != null)
                {
                    visitor.AddTranslationErrorDetails(PolymorphicFunction("convertCurrency", currencyField));
                    Failed = true;
                    return node;
                }

                var index = Soql.Projection.Count;
                var item = currencyField with
                {
                    Function = "convertCurrency",
                    Alias = "cc" + Soql.Projection.Count(f => f.Function == "convertCurrency"),
                    Property = null,
                    FunctionOf = currencyField.Property,
                    ProviderClrType = typeof(decimal),
                    IsOptional = true
                };
                Soql = Soql.WithProjection([..Soql.Projection, item], Soql.Blocks);
                return ServerValue(CreateRead(Soql, item, index, node.Type));
            }

            return PropagateNull(base.Visit(node)!);
        }

        /// <summary>
        /// The polymorphic lookup an expression reads (<c>t.What</c>, <c>EF.Property(t, "What")</c>), whatever gives the entity
        /// (<c>(c.Parent ?? c).Owner</c>): found by the entity's CLR type, not by the expression's kind.
        /// </summary>
        private (IEntityType Owner, Metadata.Internal.SalesforcePolymorphicProperty Union)? PolymorphicLookup(Expression node)
        {
            var (owner, name) = node switch
            {
                MemberExpression { Expression: { } instance, Member.Name: var member } => (instance, member),
                MethodCallExpression call when call.TryGetEFPropertyArguments(out var instance, out var property) => (instance, property),
                _ => (null, null)
            };

            if (owner == null || !Metadata.Internal.SalesforcePolymorphicProperty.IsUnionType(node.Type))
            {
                return null;
            }

            var entity = SoqlTranslator.StripConvert(owner);
            var candidates = entity is StructuralTypeShaperExpression { StructuralType: IEntityType known }
                ? [known]
                : visitor.QueryCompilationContext.Model.GetEntityTypes().Where(e => entity.Type.IsAssignableFrom(e.ClrType));
            foreach (var candidate in candidates)
            {
                if (Metadata.Internal.SalesforcePolymorphicProperty.For(candidate).FirstOrDefault(p => p.Property.Name == name) is { } union)
                {
                    return (candidate, union);
                }
            }

            return null;
        }

        // Values read from the server (fields, and values computed from the children), and those computed from them on
        // the client with null propagated (see PropagateNull).
        private readonly HashSet<Expression> _serverValues = new(ReferenceEqualityComparer.Instance);

        private Expression ServerValue(Expression value)
        {
            _serverValues.Add(value);
            return value;
        }

        /// <summary>
        /// A member or instance method of a value read from the server, evaluated on the client (<c>c.Region.Length</c>,
        /// <c>c.Region.IndexOf("")</c>): null when the value is null, as EF Core's relational providers return it (the
        /// expression is SQL's there, and null propagates), instead of a <see cref="NullReferenceException"/>. A
        /// non-nullable result of a null value throws "Nullable object must have a value", as it does there; cast to a
        /// nullable type (<c>(int?)c.Region.Length</c>), it's null. Only values from the server: the user's own objects
        /// (and LINQ after AsEnumerable) keep C#'s semantics.
        /// </summary>
        private Expression PropagateNull(Expression node)
        {
            switch (node)
            {
                case MemberExpression { Expression: { Type.IsValueType: false } instance } member when _serverValues.Contains(instance):
                    return NullSafe(instance, value => member.Update(value));

                case MethodCallExpression { Object: { Type.IsValueType: false } instance } call when _serverValues.Contains(instance):
                    return NullSafe(instance, value => call.Update(value, call.Arguments));

                // (int?)(int)value, for (int?)c.Region.Length (and EF Core's (int?)c.Orders.Select(o => (int?)o.Name.Length)
                // .FirstOrDefault() for (int?)c.Orders.FirstOrDefault().Name.Length): the nullable value, as SQL reads it.
                case UnaryExpression { NodeType: ExpressionType.Convert, Operand: UnaryExpression { NodeType: ExpressionType.Convert, Operand: var value } inner } outer
                    when _serverValues.Contains(inner) && value.Type == outer.Type && Nullable.GetUnderlyingType(outer.Type) == inner.Type:
                    return value;

                case UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.TypeAs, Operand: var operand } when _serverValues.Contains(operand):
                    return ServerValue(node);

                default:
                    return node;
            }
        }

        private Expression NullSafe(Expression instance, Func<Expression, Expression> access)
        {
            var value = Expression.Variable(instance.Type, "value");
            var accessed = access(value);
            var resultType = MakeNullable(accessed.Type);
            var nullable = ServerValue(Expression.Block(
                [value],
                Expression.Assign(value, instance),
                Expression.Condition(
                    Expression.ReferenceEqual(value, Expression.Constant(null, instance.Type)),
                    Expression.Default(resultType),
                    accessed.Type == resultType ? accessed : Expression.Convert(accessed, resultType))));
            return nullable.Type == accessed.Type ? nullable : ServerValue(Expression.Convert(nullable, accessed.Type));
        }

        protected override Expression VisitExtension(Expression node)
        {
            switch (node)
            {
                case IncludeExpression include:
                {
                    var entity = Visit(include.EntityExpression)!;
                    var navigation = include.NavigationExpression is MaterializeCollectionNavigationExpression collection
                        ? TranslateCollection(collection.Subquery, include.Navigation, include.NavigationExpression.Type, forInclude: true)
                        : Visit(include.NavigationExpression)!;
                    return include.Update(entity, navigation);
                }

                case MaterializeCollectionNavigationExpression collection:
                    return TranslateCollection(collection.Subquery, collection.Navigation, node.Type, forInclude: false);

                // a.Contacts.GroupBy(c => c.LastName): the groups of a GroupBy left in a projection, in EF Core's own (private)
                // node (was an ArgumentException, "must be reducible node").
                case not null when node.GetType().Name == "GroupByNavigationExpansionExpression":
                    visitor.AddTranslationErrorDetails(GroupedQuery(node));
                    Failed = true;
                    return node;

                default:
                    return base.VisitExtension(node);
            }
        }

        /// <summary>
        /// Why the groups of a GroupBy in a projection can't be read: of a child relationship's records, or of a query
        /// of another object (from the node's <c>Source</c>, the query up to its GroupBy).
        /// </summary>
        private string GroupedQuery(Expression groups)
        {
            var source = groups.GetType().GetProperty("Source")?.GetValue(groups) as Expression;
            var grouped = source is MethodCallExpression { Method.Name: nameof(Queryable.GroupBy), Arguments: [var ungrouped, ..] } ? ungrouped : null;
            // EF Core leaves the enclosing row's parameter in the node (it isn't translated), so a query of a child object
            // that reads it is the child relationship's.
            return grouped != null && StartsFromChildObject(grouped) && FreeParameters.Any(grouped)
                ? GroupedChildren
                : "SOQL nests only child relationship subqueries in a SELECT, and can't return groups of records: run the grouped "
                  + "query separately, with a Select of the key and aggregates after GroupBy.";
        }

        /// <summary>Whether an expression reads a parameter its own lambdas don't declare (an enclosing query's row).</summary>
        private sealed class FreeParameters : ExpressionVisitor
        {
            private readonly HashSet<ParameterExpression> _declared = [];
            private bool _found;

            public static bool Any(Expression expression)
            {
                var finder = new FreeParameters();
                finder.Visit(expression);
                return finder._found;
            }

            protected override Expression VisitLambda<T>(Expression<T> node)
            {
                _declared.UnionWith(node.Parameters);
                return base.VisitLambda(node);
            }

            protected override Expression VisitParameter(ParameterExpression node)
            {
                _found |= !_declared.Contains(node);
                return node;
            }
        }

        private const string GroupedChildren =
            "SOQL can't group records in a SELECT: a child relationship subquery has no GROUP BY. Read the children "
            + "(a.Contacts.ToList()) and group them on the client, or query the child object grouped by its lookup and the key "
            + "(context.Contacts.GroupBy(c => new { c.AccountId, c.LastName }).Select(g => new { g.Key, Count = g.Count() })).";

        private static readonly HashSet<string> ChildElements =
        [
            nameof(Queryable.First), nameof(Queryable.FirstOrDefault), nameof(Queryable.Single), nameof(Queryable.SingleOrDefault),
            nameof(Queryable.Last), nameof(Queryable.LastOrDefault), nameof(Queryable.ElementAt), nameof(Queryable.ElementAtOrDefault)
        ];

        private static readonly HashSet<string> ChildAggregates =
        [
            nameof(Queryable.Count), nameof(Queryable.LongCount), nameof(Queryable.Any),
            nameof(Queryable.Sum), nameof(Queryable.Min), nameof(Queryable.Max), nameof(Queryable.Average)
        ];

        /// <summary>
        /// Children projected as a sequence without <c>ToList()</c> (<c>new { Orders = c.Orders.Where(o =&gt; ...) }</c>,
        /// a member of type <c>IEnumerable&lt;Order&gt;</c>): a child relationship subquery, as with <c>ToList()</c>.
        /// </summary>
        protected override Expression VisitNew(NewExpression node)
        {
            if (node.Constructor == null)
            {
                return base.VisitNew(node);
            }

            var parameters = node.Constructor.GetParameters();
            var arguments = node.Arguments
                .Select((a, i) => TryTranslateChildSequence(a, parameters[i].ParameterType) ?? Visit(a)!)
                .ToList();
            return Failed ? node : node.Update(arguments);
        }

        protected override MemberAssignment VisitMemberAssignment(MemberAssignment node)
        {
            var memberType = node.Member is System.Reflection.PropertyInfo property ? property.PropertyType : ((System.Reflection.FieldInfo)node.Member).FieldType;
            return TryTranslateChildSequence(node.Expression, memberType) is { } rows && !Failed
                ? node.Update(rows)
                : base.VisitMemberAssignment(node);
        }

        private Expression? TryTranslateChildSequence(Expression node, Type targetType)
        {
            if (node is not MethodCallExpression { Method.IsGenericMethod: true } call
                || call.Method.DeclaringType != typeof(Queryable)
                || !call.Type.IsGenericType
                || call.Type.GetGenericArguments() is not [var elementType]
                || !typeof(IQueryable<>).MakeGenericType(elementType).IsAssignableFrom(call.Type))
            {
                return null;
            }

            var sequenceType = typeof(IEnumerable<>).MakeGenericType(elementType);
            if (targetType.IsAssignableFrom(sequenceType)
                && TranslateCorrelatedChildren(Expression.Call(
                    typeof(Enumerable).GetMethod(nameof(Enumerable.AsEnumerable))!.MakeGenericMethod(elementType), call)) is { } correlated)
            {
                return correlated;
            }

            if (!targetType.IsAssignableFrom(sequenceType) || !StartsFromChildObject(call) || FindChildNavigation(call) is not var (navigation, translated))
            {
                return null;
            }

            return TranslateCollection(call, navigation, sequenceType, forInclude: false, elementType, translated);
        }

        /// <summary>
        /// Whether a query in a projection starts from an object of one of the queried object's child relationships (as
        /// <c>c.Orders.Where(...)</c> does once EF Core expands it), so it may be one: other queries aren't translated.
        /// </summary>
        private bool StartsFromChildObject(Expression query)
        {
            while (query is MethodCallExpression { Arguments.Count: > 0 } call && call.Method.DeclaringType == typeof(Queryable))
            {
                query = call.Arguments[0];
            }

            return query is EntityQueryRootExpression { EntityType: var root }
                   && Soql.EntityType.GetDerivedTypesInclusive().SelectMany(t => t.GetNavigations())
                       .Any(n => n.IsCollection && n.TargetEntityType.IsAssignableFrom(root));
        }

        /// <summary>
        /// <c>(double?)c.Orders.Average(o =&gt; o.Amount)</c> (also <c>Min</c>, <c>Max</c>): null when there are no children,
        /// as EF Core's relational providers return it (the aggregate over no rows is null), where the aggregate alone
        /// throws as LINQ does.
        /// </summary>
        protected override Expression VisitUnary(UnaryExpression node)
        {
            // (IEnumerable<int>)c.Orders.Select(o => o.OrderID): the children as a sequence, as in a member of that type.
            if (node.NodeType == ExpressionType.Convert && TryTranslateChildSequence(node.Operand, node.Type) is { } sequence)
            {
                return Failed ? node : sequence.Type == node.Type ? sequence : Expression.Convert(sequence, node.Type);
            }

            if (node is { NodeType: ExpressionType.Convert, Operand: MethodCallExpression { Method.Name: nameof(Queryable.Min) or nameof(Queryable.Max) or nameof(Queryable.Average) } call }
                && Nullable.GetUnderlyingType(node.Type) == call.Type)
            {
                var translated = Visit(call);
                if (!Failed && (translated is UnaryExpression { NodeType: ExpressionType.Convert, Operand: var inner } ? inner : translated)
                        is MethodCallExpression { Arguments: [var values] } aggregate
                    && aggregate.Method.DeclaringType == typeof(Enumerable)
                    && values.Type.IsGenericType
                    && values.Type.GetGenericTypeDefinition() == typeof(IEnumerable<>))
                {
                    // The children are read once: rows = values.ToList(); rows.Count > 0 ? (T?)Aggregate(rows) : null
                    var valueType = values.Type.GetGenericArguments()[0];
                    var rows = Expression.Variable(typeof(List<>).MakeGenericType(valueType), "rows");
                    var toList = typeof(Enumerable).GetMethod(nameof(Enumerable.ToList))!.MakeGenericMethod(valueType);
                    var overRows = new ReplacingExpressionVisitor([values], [Expression.Convert(rows, values.Type)]).Visit(translated);
                    return Expression.Block(
                        [rows],
                        Expression.Assign(rows, Expression.Call(toList, values)),
                        Expression.Condition(
                            Expression.GreaterThan(Expression.Property(rows, nameof(List<object>.Count)), Expression.Constant(0)),
                            Expression.Convert(overRows, node.Type),
                            Expression.Constant(null, node.Type)));
                }

                return node.Update(translated);
            }

            return base.VisitUnary(node);
        }

        /// <summary>
        /// <c>a.Contacts.Count()</c>, <c>a.Opportunities.Sum(o =&gt; o.Amount)</c>, ...: SOQL can't aggregate in a child
        /// subquery, so the subquery selects the aggregated value of each child row (just the Id for Count and Any),
        /// and the aggregate is computed when the row is read.
        /// </summary>
        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            // a.Contacts.Count(c => c.CreatedDate > a.CreatedDate): the parts that read the enclosing row are applied to the
            // children on the client (see SoqlCorrelatedChildren).
            if (TranslateCorrelatedChildren(node) is { } correlated)
            {
                return correlated;
            }

            // c.Orders.OrderBy(o => o.OrderDate).FirstOrDefault(): one child, from a child relationship subquery.
            if (ChildElements.Contains(node.Method.Name)
                && node.Method is { IsGenericMethod: true }
                && node.Method.DeclaringType == typeof(Queryable)
                && typeof(IQueryable).IsAssignableFrom(node.Arguments[0].Type)
                && StartsFromChildObject(node.Arguments[0]))
            {
                return TranslateChildElement(node);
            }

            // a.Contacts.Select(c => new { c.LastName }).ToList(): the children, shaped, from a child relationship subquery.
            if (node.Method is { IsGenericMethod: true, Name: nameof(Enumerable.ToList) or nameof(Enumerable.ToArray) or nameof(Enumerable.AsEnumerable) }
                && node.Method.DeclaringType == typeof(Enumerable)
                && node.Arguments is [var children]
                && typeof(IQueryable).IsAssignableFrom(children.Type)
                && FindChildNavigation(children) is var (childNavigation, translatedChildren))
            {
                var elementType = node.Method.GetGenericArguments()[0];
                var rows = TranslateCollection(
                    children, childNavigation, typeof(IEnumerable<>).MakeGenericType(elementType), forInclude: false, elementType, translatedChildren);
                if (Failed)
                {
                    return node;
                }

                return node.Method.Name == nameof(Enumerable.AsEnumerable)
                    ? rows
                    : Expression.Call(typeof(Enumerable).GetMethod(node.Method.Name)!.MakeGenericMethod(elementType), rows);
            }

            // a.Contacts.All(c => pred): !a.Contacts.Any(c => !pred), the children that don't match read by a child subquery.
            if (node.Method is { IsGenericMethod: true, Name: nameof(Queryable.All) }
                && node.Method.DeclaringType == typeof(Queryable)
                && node.Arguments is [var allSource, UnaryExpression { NodeType: ExpressionType.Quote, Operand: LambdaExpression allPredicate }]
                && StartsFromChildObject(allSource))
            {
                var elementType = node.Method.GetGenericArguments()[0];
                var failing = Expression.Lambda(Expression.Not(allPredicate.Body), allPredicate.Parameters);
                return Visit(Expression.Not(Expression.Call(
                    QueryableMethods.AnyWithPredicate.MakeGenericMethod(elementType), allSource, Expression.Quote(failing))));
            }

            if (!ChildAggregates.Contains(node.Method.Name)
                || (node.Method.DeclaringType != typeof(Queryable) && node.Method.DeclaringType != typeof(Enumerable))
                || !node.Method.IsGenericMethod
                || !typeof(IQueryable).IsAssignableFrom(node.Arguments[0].Type))
            {
                return base.VisitMethodCall(node);
            }

            var childType = node.Method.GetGenericArguments()[0];
            var source = node.Arguments[0];
            var lambda = node.Arguments.Count == 2
                ? node.Arguments[1] is UnaryExpression { NodeType: ExpressionType.Quote, Operand: LambdaExpression quoted } ? quoted : node.Arguments[1] as LambdaExpression
                : null;
            var isCount = node.Method.Name is nameof(Queryable.Count) or nameof(Queryable.LongCount) or nameof(Queryable.Any);

            // Count(predicate) and Any(predicate) filter the children; Sum(selector) and the others project them.
            if (isCount && lambda != null)
            {
                source = Expression.Call(QueryableMethods.Where.MakeGenericMethod(childType), source, Expression.Quote(lambda));
                lambda = null;
            }

            var parameter = Expression.Parameter(childType, "child");
            var selector = lambda ?? (isCount
                ? Expression.Lambda(Expression.Constant(true), parameter)
                : Expression.Lambda(parameter, parameter));
            var valueType = selector.ReturnType;
            source = Expression.Call(QueryableMethods.Select.MakeGenericMethod(childType, valueType), source, Expression.Quote(selector));

            if (FindChildNavigation(source) is not var (navigation, translatedSource))
            {
                return base.VisitMethodCall(node);
            }

            var values = TranslateCollection(
                source, navigation, typeof(IEnumerable<>).MakeGenericType(valueType), forInclude: false, valueType, translatedSource);
            if (Failed)
            {
                return node;
            }

            var aggregate = node.Method.Name switch
            {
                nameof(Queryable.Min) or nameof(Queryable.Max) => EnumerableMethod(node.Method.Name, valueType, generic: true),
                nameof(Queryable.Count) or nameof(Queryable.LongCount) or nameof(Queryable.Any) => EnumerableMethod(node.Method.Name, valueType, generic: true),
                _ => EnumerableMethod(node.Method.Name, valueType, generic: false)
            };

            var result = Expression.Call(aggregate, values);
            return ServerValue(result.Type == node.Type ? result : Expression.Convert(result, node.Type));
        }

        private Expression? TranslateCorrelatedChildren(MethodCallExpression node)
        {
            if (SoqlCorrelatedChildren.Rewrite(
                    node, Soql.EntityType, StartsFromChildObject,
                    visitor.ComparesTextOnClient) is not { } correlated)
            {
                return null;
            }

            if (correlated.Error != null)
            {
                visitor.AddTranslationErrorDetails(correlated.Error);
                Failed = true;
                return node;
            }

            var translated = Visit(correlated.Rewritten)!;
            return Failed ? node : translated;
        }

        private static System.Reflection.MethodInfo EnumerableMethod(string name, Type valueType, bool generic)
        {
            var enumerableType = typeof(IEnumerable<>).MakeGenericType(valueType);
            return generic
                ? typeof(Enumerable).GetMethods()
                    .Single(m => m.Name == name && m.GetParameters().Length == 1 && m.GetGenericArguments().Length == 1)
                    .MakeGenericMethod(valueType)
                : typeof(Enumerable).GetMethods()
                    .Single(m => m.Name == name && !m.IsGenericMethodDefinition && m.GetParameters() is [var p] && p.ParameterType == enumerableType);
        }

        /// <summary>
        /// The collection navigation a correlated child query (<c>DbSet&lt;Contact&gt;().Where(c =&gt; a.Id == c.AccountId)</c>)
        /// follows, and the query's translation (passed on to <see cref="TranslateCollection"/>, so it's translated once).
        /// </summary>
        private (INavigation Navigation, ShapedQueryExpression Translated)? FindChildNavigation(Expression source)
            => visitor.TranslateSubquery(source) is { QueryExpression: SoqlExpression { Correlation: var (_, inner) } } translated
               && inner.Property is { } foreignKeyProperty
               && foreignKeyProperty.GetContainingForeignKeys()
                       .Where(fk => fk.PrincipalEntityType.IsAssignableFrom(Soql.EntityType))
                       .Select(fk => fk.PrincipalToDependent)
                       .FirstOrDefault(n => n is { IsCollection: true }) is { } navigation
                ? (navigation, translated)
                : null;

        private Expression TranslateCollection(
            Expression subquery, INavigationBase navigation, Type type, bool forInclude, Type? elementType = null, ShapedQueryExpression? translatedSubquery = null)
        {
            // Only the queried object (not joined parents) can have child relationship subqueries, and a FromSoql
            // query's text can't be extended with one.
            if (Soql.IsRaw
                || navigation is not INavigation { IsCollection: true, ForeignKey: var foreignKey }
                || (translatedSubquery ?? visitor.TranslateSubquery(subquery)) is not { QueryExpression: SoqlExpression child } translated
                || child is { IsCount: true } or { IsAggregate: true, GroupBy.Count: 0 }
                || child.Correlation is not var (outer, inner)
                || outer.Name.Contains('.')
                || inner.Property == null
                || !foreignKey.Properties.Contains(inner.Property))
            {
                Failed = true;
                return Expression.Constant(null, type);
            }

            // a.Contacts.GroupBy(c => c.LastName): a child subquery has no GROUP BY (was an ArgumentException, "must be
            // reducible node", for the groups themselves).
            if (translated.ShaperExpression is SoqlGroupingExpression || child.GroupBy.Count > 0)
            {
                visitor.AddTranslationErrorDetails(GroupedChildren);
                Failed = true;
                return Expression.Constant(null, type);
            }

            // context.Contacts.Where(c => c.AccountId == a.ParentId): the lookup compared with another field than the one
            // it holds, so not the relationship's children.
            if (outer.Property == null || !foreignKey.PrincipalKey.Properties.Contains(outer.Property))
            {
                visitor.AddTranslationErrorDetails(
                    $"The query of {child.EntityType.DisplayName()} matches {inner.Property.Name} to {Soql.EntityType.DisplayName()}'s {outer.Property?.Name ?? outer.Name}, "
                    + $"not to the {string.Join(", ", foreignKey.PrincipalKey.Properties.Select(p => p.Name))} the lookup holds, so it isn't the child relationship "
                    + $"{navigation.GetSalesforceChildRelationshipName()}: SOQL nests only a relationship's children. Query {child.EntityType.DisplayName()} separately.");
                Failed = true;
                return Expression.Constant(null, type);
            }

            // a.Contacts.Select(c => a), or a.Contacts.Select(c => c.Cases.Select(x => a.Name)): a child subquery selects only
            // the children's fields, so an enclosing query's entity (or its fields) would be read from the children's.
            var childQuery = child.QueryId;
            var readsEnclosing = new BindingFinder(b => b.QueryExpression is not SoqlExpression { QueryId: var id } || id != childQuery);
            readsEnclosing.Visit(translated.ShaperExpression);
            if (readsEnclosing.Found)
            {
                visitor.AddTranslationErrorDetails(
                    $"A child relationship subquery ({navigation.GetSalesforceChildRelationshipName()}) selects only the children's fields, "
                    + "so its rows can't project an enclosing query's records or fields (here of "
                    + $"{Soql.EntityType.DisplayName()} or its parents): select those values outside it.");
                Failed = true;
                return Expression.Constant(null, type);
            }

            // a.Contacts.OrderBy(c => c.Birthdate ?? cutoff): SOQL orders by fields, so the children are sorted on the client
            // (each parent's, stably as LINQ sorts), their page taken there too (see SalesforceQuerySqlGenerator.AsSent: a
            // fallback below or above every value is sent as the field's ordering with its nulls first or last, LIMIT
            // included). Where the client can't sort them, a constant was refused as the ordering was translated; a variable is
            // decided when the query runs.
            SoqlClientOrdering? clientOrdering = null;
            if (child.Orderings.Any(o => o.Fallback != null))
            {
                var compareText = visitor.ComparesTextOnClient;
                if (SoqlClientSort.Blocker(child.Orderings, compareText) == null)
                {
                    child = child.WithOrderings(child.Orderings.Select(o => o.Fallback != null ? o with { SortedOnClient = true } : o).ToList());
                    clientOrdering = SoqlClientOrdering.OfCoalesces(child.Orderings, child, compareText, inOrder: true);
                }
            }

            // Skip and Take of the children are applied to the rows on the client: Salesforce allows OFFSET in a child
            // subquery only when the query returns one record (checked in an org), so the subquery reads the rows up
            // to the window's end (LIMIT offset + limit). Take alone stays the subquery's LIMIT, and is applied again
            // to the rows in case the subquery is merged with another read of the relationship that reads more.
            // A negative Skip or Take (a variable's value) counts as 0, as in LINQ.
            var (clientOffset, clientLimit) = (child.Offset, child.Limit);
            child = child.WithOffset(null).WithLimit(
                child.Limit == null ? null : RowCount(SalesforceShaperMethods.RowsThroughMethod, child.Offset ?? Expression.Constant(0), child.Limit));

            child = child.AsChildSubquery(navigation.GetSalesforceChildRelationshipName());
            Soql = Soql.AddSubquery(child, out var index);

            return new SoqlCollectionShaperExpression(
                index,
                translated.ShaperExpression,
                child,
                forInclude ? navigation : null,
                elementType ?? navigation.TargetEntityType.ClrType,
                type,
                clientOffset,
                clientLimit,
                clientOrdering: clientOrdering);
        }

        /// <summary>
        /// One child of a relationship (<c>c.Orders.OrderBy(o =&gt; o.OrderDate).FirstOrDefault()</c>, also <c>First</c>,
        /// <c>Single</c>, <c>Last</c> and <c>ElementAt</c>, and their <c>OrDefault</c> forms): the child subquery limited to
        /// the rows needed (<c>LIMIT 1</c>, <c>LIMIT 2</c> for <c>Single</c> to tell more than one, <c>LIMIT n + 1</c> for
        /// <c>ElementAt(n)</c>), the element chosen on the client. As with EF Core's relational providers, no child is
        /// null (or the default of a non-nullable value type for the <c>OrDefault</c> forms), also for <c>First</c>, so a
        /// member of it (<c>c.Orders.FirstOrDefault().OrderDate</c>, which EF Core reads as nullable) is null.
        /// </summary>
        private Expression TranslateChildElement(MethodCallExpression node)
        {
            var method = node.Method.Name;
            var kind = method.EndsWith("OrDefault", StringComparison.Ordinal) ? method[..^"OrDefault".Length] : method;
            var elementType = node.Method.GetGenericArguments()[0];
            var source = node.Arguments[0];
            if (kind != nameof(Queryable.ElementAt) && node.Arguments.Count == 2)
            {
                source = Expression.Call(QueryableMethods.Where.MakeGenericMethod(elementType), source, node.Arguments[1]);
            }

            if (FindChildNavigation(source) is not var (navigation, translated)
                || translated.QueryExpression is not SoqlExpression { IsCount: false, IsAggregate: false } child)
            {
                return base.VisitMethodCall(node);
            }

            var relationship = navigation.GetSalesforceChildRelationshipName();
            string? problem = null;
            Expression? position = null;
            Expression offset = child.Offset ?? Expression.Constant(0);
            Expression limit;
            switch (kind)
            {
                case nameof(Queryable.Last):
                    problem = ReverseForLast(ref child, method, relationship);
                    limit = Expression.Constant(1);
                    break;

                case nameof(Queryable.ElementAt):
                    position = node.Arguments[1];
                    if (position.Type == typeof(Index))
                    {
                        // ElementAt(^n): ElementAt(n - 1) in the reversed order; ElementAt(new Index(n)) is ElementAt(n).
                        // new Index(1, true) is left as it's written (^1 can't be in an expression tree).
                        if (position is not ConstantExpression && ParameterValueExpression.IsQueryIndependent(position)
                            && !ParameterValueExpression.Parameters(position).Any())
                        {
                            position = Expression.Constant(Expression.Lambda<Func<Index>>(position).Compile(preferInterpretation: true)());
                        }

                        if (position is not ConstantExpression { Value: Index index })
                        {
                            problem = $"{method} of the children ({relationship}) with an Index needs a constant one (^1, not a variable): "
                                      + "whether it counts from the end decides the order. Pass an int, or use Last.";
                            limit = Expression.Constant(0);
                            break;
                        }

                        if (index.IsFromEnd)
                        {
                            problem = ReverseForLast(ref child, method, relationship);
                        }

                        position = Expression.Constant(index.IsFromEnd ? index.Value - 1 : index.Value);
                    }

                    if (child.Orderings.Count == 0)
                    {
                        problem ??= $"{method} of the children ({relationship}) needs an order: SOQL returns rows in no particular order otherwise. Add OrderBy(...).";
                    }
                    else if (!IsValue(position))
                    {
                        problem ??= $"{method} of the children ({relationship}) needs a position known before the query runs (a constant or a variable), not '{position}'.";
                    }

                    // ElementAt(n) of Skip(m).Take(k): the row at m + n, if 0 <= n < k (see ElementLimit).
                    offset = RowCount(SalesforceShaperMethods.ElementOffsetMethod, offset, position);
                    limit = RowCount(SalesforceShaperMethods.ElementLimitMethod, position, child.Limit ?? Expression.Constant(int.MaxValue));
                    break;

                default:
                    // Single's order doesn't matter: the orderings by a ?? are left out (they'd read every child, to sort them on the
                    // client), unless a page comes before it (Skip(2).Single() is of the sorted children's page).
                    if (kind == nameof(Queryable.Single) && !child.HasLimitOrOffset && child.Orderings.Any(o => o.Fallback != null))
                    {
                        child = child.WithOrderings(child.Orderings.Where(o => o.Fallback == null).ToList());
                    }

                    var rows = Expression.Constant(kind == nameof(Queryable.Single) ? 2 : 1);
                    limit = child.Limit == null ? rows : Min(rows, child.Limit);
                    break;
            }

            if (problem != null)
            {
                visitor.AddTranslationErrorDetails(problem);
                Failed = true;
                return node;
            }

            child = child.WithOffset(offset is ConstantExpression { Value: 0 } ? null : offset).WithLimit(limit);
            var sequenceType = typeof(IEnumerable<>).MakeGenericType(elementType);
            var children = TranslateCollection(
                source, navigation, sequenceType, forInclude: false, elementType, translated.UpdateQueryExpression(child));
            if (Failed)
            {
                return node;
            }

            // First, Single and the others throw for no element only when there's no null to return.
            var required = method == kind && elementType.IsValueType && Nullable.GetUnderlyingType(elementType) == null;
            var pick = (kind == nameof(Queryable.Single) ? nameof(Enumerable.Single) : nameof(Enumerable.First)) + (required ? "" : "OrDefault");
            Expression element = Expression.Call(EnumerableMethod(pick, elementType, generic: true), children);
            if (method == nameof(Queryable.ElementAt) && position is not ConstantExpression { Value: >= 0 })
            {
                element = Expression.Block(Expression.Call(SalesforceShaperMethods.CheckPositionMethod, AsInt(position!)), element);
            }

            return ServerValue(element.Type == node.Type ? element : Expression.Convert(element, node.Type));
        }

        /// <summary>
        /// <c>Last</c> (or <c>ElementAt(^n)</c>): the first rows of the reversed order. Nulls sort first ascending (Salesforce's
        /// default) and last descending (sent with NULLS LAST), so the reversed order keeps them where they were. Returns why it can't, or null.
        /// </summary>
        private static string? ReverseForLast(ref SoqlExpression child, string method, string relationship)
        {
            if (child.Orderings.Count == 0)
            {
                return $"{method} of the children ({relationship}) needs an order: SOQL has no last row otherwise. Add OrderBy(...), or use First with the order reversed.";
            }

            if (child.HasLimitOrOffset)
            {
                return $"{method} of the children ({relationship}) after Skip or Take can't be expressed in SOQL (the order would have to be reversed within the page). Select the page and take its last row on the client.";
            }

            child = child.WithOrderings(child.Orderings.Select(o => o with { IsAscending = !o.IsAscending }).ToList()).WithOrderReversed();
            return null;
        }
    }

    /// <summary>Reads a field from the value buffer, applying the property's value converter.</summary>
    internal static Expression CreateRead(SoqlExpression soql, SoqlField field, int index, Type targetType)
    {
        Expression read = Expression.Call(
            SalesforceShaperMethods.ReadValueMethod.MakeGenericMethod(MakeNullable(field.ProviderClrType)),
            Binding(soql, 0),
            Expression.Constant(index));

        var converter = field.Property?.GetTypeMapping().Converter;
        if (converter != null)
        {
            // providerValue == null ? default : convert(providerValue), or convert(providerValue) for a converter of nulls,
            // as entities read it (see SalesforceShapedQueryCompilingExpressionVisitor's ConvertedReadRewriter).
            var providerValue = Expression.Variable(read.Type, "providerValue");
            read = Expression.Block(
                [providerValue],
                Expression.Assign(providerValue, read),
                SalesforceShaperMethods.FromProvider(providerValue, converter, MakeNullable(converter.ConvertFromProviderExpression.ReturnType), field.Property));
        }

        // DAY_ONLY(...) is read as a date, but CreatedDate.Date is a DateTime in LINQ.
        if (Unwrap(read.Type) == typeof(DateOnly) && Unwrap(targetType) == typeof(DateTime))
        {
            read = Expression.Call(SalesforceShaperMethods.DateOnlyToDateTimeMethod, Expression.Convert(read, typeof(DateOnly?)));
        }

        return read.Type == targetType ? read : Expression.Convert(read, targetType);
    }

    private static Type MakeNullable(Type type)
        => type.IsValueType && Nullable.GetUnderlyingType(type) == null ? typeof(Nullable<>).MakeGenericType(type) : type;

    private static Type Unwrap(Type type) => Nullable.GetUnderlyingType(type) ?? type;

    // Row counts of LIMIT and the client's window (see SalesforceShaperMethods): folded for constants, computed when the
    // query runs for query parameters (see ParameterValueExpression), and in the shaper for the window.
    private static Expression RowCount(System.Reflection.MethodInfo method, Expression left, Expression right)
        => left is ConstantExpression { Value: int a } && right is ConstantExpression { Value: int b }
            ? Expression.Constant((int)method.Invoke(null, [a, b])!)
            : Expression.Call(method, AsInt(left), AsInt(right));

    private static Expression Min(Expression left, Expression right)
        => left is ConstantExpression { Value: int a } && right is ConstantExpression { Value: int b }
            ? Expression.Constant(Math.Min(a, b))
            : Expression.Call(MathMin, AsInt(left), AsInt(right));

    private static readonly System.Reflection.MethodInfo MathMin = typeof(Math).GetMethod(nameof(Math.Min), [typeof(int), typeof(int)])!;

    private static Expression AsInt(Expression expression)
        => expression.Type == typeof(int) ? expression : Expression.Convert(expression, typeof(int));

    protected override ShapedQueryExpression? TranslateLeftJoin(
        ShapedQueryExpression outer, ShapedQueryExpression inner,
        LambdaExpression outerKeySelector, LambdaExpression innerKeySelector, LambdaExpression resultSelector)
        => TranslateParentJoin(outer, inner, outerKeySelector, innerKeySelector, resultSelector, optional: true);

    protected override ShapedQueryExpression? TranslateJoin(
        ShapedQueryExpression outer, ShapedQueryExpression inner,
        LambdaExpression outerKeySelector, LambdaExpression innerKeySelector, LambdaExpression resultSelector)
        => TranslateParentJoin(outer, inner, outerKeySelector, innerKeySelector, resultSelector, optional: false);

    /// <summary>
    /// Joins produced by reference navigations (<c>contact.Account</c>) become parent relationship fields
    /// (<c>Account.Name</c>) of the same query. Other joins aren't expressible in SOQL.
    /// </summary>
    private ShapedQueryExpression? TranslateParentJoin(
        ShapedQueryExpression outer, ShapedQueryExpression inner,
        LambdaExpression outerKeySelector, LambdaExpression innerKeySelector, LambdaExpression resultSelector,
        bool optional)
    {
        // After Take/Skip (e.g. Include(...).Take(n), which EF Core translates as Take then join), only an optional
        // join is allowed: it adds parent fields to the same rows, while an inner join would filter them.
        if (!TryGetComposable(outer, out var soql)
            || (soql.HasLimitOrOffset && !optional)
            || soql.IsAggregate
            || inner.QueryExpression is not SoqlExpression { IsCount: false, HasLimitOrOffset: false, Blocks.Count: 1, Orderings.Count: 0, ClientOperation: null } innerSoql
            || (innerSoql.Predicate != null && !IsRecordTypeFilter(innerSoql.Predicate, innerSoql.EntityType))
            || innerSoql.Projection.Any(f => f.Subquery != null)
            || inner.ShaperExpression is not StructuralTypeShaperExpression)
        {
            return null;
        }

        var outerKey = Translator(soql).TranslateField(Body(outerKeySelector, outer.ShaperExpression));
        var innerKey = Translator(innerSoql).TranslateField(Body(innerKeySelector, inner.ShaperExpression));

        if (outerKey is not { IsPlainField: true, Property: { } foreignKeyProperty }
            || innerKey?.Property is not { } principalKey
            || !principalKey.IsPrimaryKey())
        {
            return null;
        }

        // SOQL can't follow a relationship of a polymorphic parent (TYPEOF branches only select its own fields).
        if (outerKey.PolymorphicType != null)
        {
            AddTranslationErrorDetails(
                $"The relationship through '{outerKey.Name}' starts from a polymorphic parent, which SOQL can't traverse further.");
            return null;
        }

        var foreignKey = foreignKeyProperty.GetContainingForeignKeys()
            .FirstOrDefault(fk => fk.PrincipalEntityType == innerSoql.EntityType && fk.Properties.Count == 1);
        if (foreignKey == null)
        {
            return null;
        }

        // A parent of a joined parent: Account.Owner
        var lastDot = outerKey.Name.LastIndexOf('.');
        var path = (lastDot < 0 ? "" : outerKey.Name[..(lastDot + 1)]) + foreignKey.GetSalesforceParentRelationshipName();
        var nullable = optional || outerKey.IsOptional;

        // The same lookup field (e.g. Task.WhatId) in relationships to several objects: a polymorphic relationship.
        var isPolymorphic = foreignKey.IsSalesforcePolymorphic();
        var polymorphicType = isPolymorphic ? innerSoql.ObjectName : null;

        // A parent mapped to record types reads as null when it's of another type.
        var recordType = isPolymorphic ? null : SalesforceRecordTypes.Filter(innerSoql.EntityType);
        var joined = soql.AddJoin(innerSoql.EntityType, path, nullable, out var offset, polymorphicType);
        nullable |= recordType != null;
        if (!optional)
        {
            // An inner join only keeps rows that have a parent (of this type, for a polymorphic relationship, and of
            // this record type).
            joined = joined.WithPredicate(isPolymorphic
                ? SoqlTranslator.PolymorphicTypeCheck(path, polymorphicType!)
                : recordType != null
                    ? SoqlTranslator.RecordTypeCheck(path + ".", recordType, equal: true)
                    : new SoqlBinary("!=", outerKey, new SoqlValue(Expression.Constant(null, typeof(string)), outerKey.Property)));
        }

        var innerShaper = new StructuralTypeShaperExpression(innerSoql.EntityType, Binding(joined, offset), nullable);
        var shaper = new ReplacingExpressionVisitor(
                [resultSelector.Parameters[0], resultSelector.Parameters[1]],
                [outer.ShaperExpression, innerShaper])
            .Visit(resultSelector.Body);

        return new ShapedQueryExpression(joined, shaper);
    }

    #endregion

    #region Grouping and aggregates

    protected override ShapedQueryExpression? TranslateGroupBy(
        ShapedQueryExpression source, LambdaExpression keySelector, LambdaExpression? elementSelector, LambdaExpression? resultSelector)
    {
        if (!TryGetComposable(source, out var soql) || soql.HasLimitOrOffset || soql.IsAggregate)
        {
            return null;
        }

        var keyBody = Body(keySelector, source.ShaperExpression);

        // GroupBy(a => EF.Functions.Rollup(new { a.Industry, a.Type })) => GROUP BY ROLLUP(Industry, Type)
        string? modifier = null;
        if (keyBody is MethodCallExpression { Method.Name: nameof(SalesforceDbFunctionsExtensions.Rollup) or nameof(SalesforceDbFunctionsExtensions.Cube) } subtotals
            && subtotals.Method.DeclaringType == typeof(SalesforceDbFunctionsExtensions))
        {
            modifier = subtotals.Method.Name.ToUpperInvariant();
            keyBody = subtotals.Arguments[1];
        }

        var elementBody = elementSelector == null ? source.ShaperExpression : Body(elementSelector, source.ShaperExpression);
        var groupingType = typeof(IGrouping<,>).MakeGenericType(keyBody.Type, elementBody.Type);
        var keyFields = new List<SoqlField>();
        if (!CollectKeyFields(keyBody, Translator(soql), keyFields))
        {
            // A key SOQL can't group by (an entity, c => c.Customer): only as a final GroupBy, whose groups are made on the client.
            return resultSelector == null && modifier == null && !_isSubquery
                ? new ShapedQueryExpression(soql, new SoqlGroupingExpression(keyBody, elementBody, groupingType, rows: source, isClientOnly: true))
                : null;
        }

        if (modifier != null && keyFields.Count > 3)
        {
            AddTranslationErrorDetails(
                $"SOQL's GROUP BY {modifier} takes at most 3 fields, not {keyFields.Count}. Group by fewer fields, or compute the other subtotals in another query or on the client.");
            return null;
        }

        var grouping = new SoqlGroupingExpression(keyBody, elementBody, groupingType, rows: modifier == null ? source : null);
        var grouped = soql.WithGroupBy(keyFields, modifier);

        if (resultSelector == null)
        {
            return new ShapedQueryExpression(grouped, grouping);
        }

        // GroupBy(key, (key, elements) => ...). EF Core can pass one that reads a parameter it doesn't declare
        // (GroupBy(o => o.CustomerID, (k, es) => new { k, es }).Select(g => g.es.Average(...))), which can't be translated.
        if (UnboundParameterFinder.HasUnbound(resultSelector))
        {
            return null;
        }

        var body = new ReplacingExpressionVisitor(
                [resultSelector.Parameters[0], resultSelector.Parameters[1]],
                [Expression.Property(grouping, "Key"), grouping])
            .Visit(resultSelector.Body);

        return TranslateGroupSelect(grouped, grouping, body);
    }

    /// <summary>
    /// A final <c>GroupBy</c> (<c>context.Customers.GroupBy(c =&gt; c.City).ToList()</c>): SOQL returns no groups of records,
    /// so the rows are read (the key's and the element's fields) and grouped on the client by the key's values: its fields,
    /// and an entity's key (the key's own type may not define equality, as with <c>new RandomClass { City = c.City }</c>).
    /// </summary>
    private ShapedQueryExpression? TranslateFinalGroupBy(ShapedQueryExpression rows, SoqlGroupingExpression grouping)
    {
        var keyValues = new List<Expression>();
        if (!CollectKeyValues(grouping.KeySelector, keyValues))
        {
            return null;
        }

        var rowType = typeof(SalesforceGroupRow<,>).MakeGenericType(grouping.KeySelector.Type, grouping.ElementSelector.Type);
        var row = Expression.New(
            rowType.GetConstructors()[0],
            Expression.NewArrayInit(typeof(object), keyValues.Select(v => v.Type == typeof(object) ? v : Expression.Convert(v, typeof(object)))),
            grouping.KeySelector,
            grouping.ElementSelector);

        // The row is already over the rows' shaper, so the lambda's parameter isn't used.
        if (TranslateSelect(rows, Expression.Lambda(row, Expression.Parameter(rows.ShaperExpression.Type))) is not { QueryExpression: SoqlExpression soql } selected)
        {
            return null;
        }

        return selected.UpdateQueryExpression(soql.WithClientOperation(new SoqlClientOperation(SoqlClientOperationKind.Groups)));
    }

    /// <summary>The values a final GroupBy's key is compared by: its members' (recursively), an entity's by its key.</summary>
    private static bool CollectKeyValues(Expression key, List<Expression> values)
    {
        switch (key)
        {
            case NewExpression @new:
                return @new.Arguments.All(a => CollectKeyValues(a, values));
            case MemberInitExpression init:
                return CollectKeyValues(init.NewExpression, values)
                       && init.Bindings.All(b => b is MemberAssignment assignment && CollectKeyValues(assignment.Expression, values));
            case StructuralTypeShaperExpression { StructuralType: IEntityType entityType } entity:
                if (entityType.FindPrimaryKey() is not { } primaryKey)
                {
                    return false;
                }

                values.AddRange(primaryKey.Properties.Select(p => entity.CreateEFPropertyExpression(p)));
                return true;
            case StructuralTypeShaperExpression:
                return false;
            // The same for every row.
            case ConstantExpression or QueryParameterExpression:
                return true;
            default:
                values.Add(key);
                return true;
        }
    }

    /// <summary>
    /// Whether a lambda reads parameters that neither it nor a lambda (or block) around the read declares. Public for
    /// tests; an internal API like the rest of this namespace.
    /// </summary>
    public sealed class UnboundParameterFinder : ExpressionVisitor
    {
        private readonly HashSet<ParameterExpression> _bound = [];
        private bool _found;

        public static bool HasUnbound(LambdaExpression lambda)
        {
            var finder = new UnboundParameterFinder();
            finder.Visit(lambda);
            return finder._found;
        }

        protected override Expression VisitLambda<T>(Expression<T> node)
            => InScope(node.Parameters, () => base.VisitLambda(node));

        protected override Expression VisitBlock(BlockExpression node)
            => InScope(node.Variables, () => base.VisitBlock(node));

        protected override CatchBlock VisitCatchBlock(CatchBlock node)
            => node.Variable == null ? base.VisitCatchBlock(node) : InScope([node.Variable], () => base.VisitCatchBlock(node));

        /// <summary>Visits with <paramref name="declared"/> bound, then unbinds them (those not bound by an enclosing scope).</summary>
        private TResult InScope<TResult>(IEnumerable<ParameterExpression> declared, Func<TResult> visit)
        {
            var added = declared.Where(_bound.Add).ToList();
            var result = visit();
            _bound.ExceptWith(added);
            return result;
        }

        protected override Expression VisitParameter(ParameterExpression node)
        {
            _found |= !_bound.Contains(node);
            return node;
        }
    }

    private static bool CollectKeyFields(Expression key, SoqlTranslator translator, List<SoqlField> fields)
    {
        switch (key)
        {
            case NewExpression @new:
                return @new.Arguments.All(a => CollectKeyFields(a, translator, fields));
            case MemberInitExpression init:
                return init.Bindings.All(b => b is MemberAssignment assignment && CollectKeyFields(assignment.Expression, translator, fields));
        }

        // GroupBy(c => c.Birthdate.GetValueOrDefault().Year), GroupBy(o => o.Amount ?? 0): SOQL groups the nulls on their own.
        if (SoqlTranslator.CoalesceOf(key) is { } coalesce && coalesce.Right is not DefaultExpression)
        {
            translator.Report(
                "SOQL can't group by a ?? of a field, or a member of one (c.Birthdate.GetValueOrDefault().Year): GROUP BY has no fallback for a null field, and puts the records "
                + "without one in a group of their own (a null key). Group by the field itself (c.Birthdate, or c.Birthdate.Value.Year, whose null key "
                + "holds the records without one) and combine that group with the fallback's on the client, or group on the client after AsEnumerable().");
            return false;
        }

        if (translator.Resolve(key) is not { IsOuter: false } reference || reference.Field.Subquery != null || reference.Field.IsAggregate)
        {
            return false;
        }

        if (reference.Field.PolymorphicType != null)
        {
            translator.Report(
                $"SOQL can't group by a field of the polymorphic relationship '{reference.Field.PolymorphicPath}' (TYPEOF isn't allowed in GROUP BY). "
                + "Group by the lookup's Id (GroupBy(c => c.OwnerId)) and read the parents' names with another query, or group on the client after AsEnumerable().");
            return false;
        }

        if (reference.Field.Function == "DISTANCE")
        {
            translator.Report("SOQL can't group by DISTANCE. Group on the client after AsEnumerable(), or group by a field.");
            return false;
        }

        if (reference.Field.Function is "toLabel" or "FORMAT")
        {
            translator.Report(
                $"SOQL can't group by {reference.Field.Function}({reference.Field.Name}). Group by the field, and select EF.Functions.{(reference.Field.Function == "toLabel" ? "ToLabel" : "Format")} "
                + "of it in a query that isn't grouped, or label the groups on the client.");
            return false;
        }

        // A final GroupBy still groups on the client (it reads the rows), where this is only said if it fails.
        if (NotGroupable(reference.Field, "GroupBy by it") is { } notGroupable)
        {
            var type = Nullable.GetUnderlyingType(reference.Field.ProviderClrType) ?? reference.Field.ProviderClrType;
            translator.Report(notGroupable
                              + (type == typeof(DateTime) || type == typeof(DateTimeOffset) ? " Group by a part of it (.Date, sent as DAY_ONLY, or .Year), return" : " Return")
                              + " the groups (a final GroupBy, grouped on the client), or group on the client after AsEnumerable().");
            return false;
        }

        // Once per field, as SOQL groups by it (and ROLLUP's levels are counted).
        if (!fields.Any(f => string.Equals(f.Expression, reference.Field.Expression, StringComparison.OrdinalIgnoreCase)))
        {
            fields.Add(reference.Field);
        }

        return true;
    }

    /// <summary>
    /// Why SOQL can't <c>GROUP BY</c> <paramref name="field"/>, which <paramref name="operation"/> needs: a field marked as
    /// not groupable (<c>IsSalesforceGroupable(false)</c>; functions of it, such as <c>CALENDAR_YEAR</c>, group); null when
    /// it can.
    /// </summary>
    private static string? NotGroupable(SoqlField field, string operation)
    {
        if (field is not { Function: null, IsAggregate: false, Property: { } property } || property.IsSalesforceGroupable())
        {
            return null;
        }

        return $"Salesforce can't group by the field '{field.Name}' (marked with IsSalesforceGroupable(false), as the org describes it: "
               + "date/times, numbers with decimals, currencies, percents and long text areas can't be grouped), and "
               + $"{operation} is sent as SOQL's GROUP BY {field.Name}, which fails with \"field '{field.Name}' can not be grouped in a query call\".";
    }

    /// <summary>
    /// <c>GroupBy(...).Select(g => new { g.Key, Count = g.Count(), Total = g.Sum(x => x.Amount) })</c>: selects the
    /// grouped fields and aggregates.
    /// </summary>
    private ShapedQueryExpression? TranslateGroupSelect(SoqlExpression soql, SoqlGroupingExpression grouping, Expression body)
    {
        var rewriter = new GroupSelectRewriter(soql, grouping, Translator(soql), _isSubquery);
        var shaper = rewriter.Visit(body)!;

        // The groups' filters and orderings written before the Select, over the same aggregates and key fields.
        var operations = grouping.Operations
            .Select(o => (Operation: o, Body: rewriter.Visit(Body(o.Lambda, grouping))!))
            .ToList();
        if (rewriter.Failed || HasSubquery(shaper))
        {
            return null;
        }

        // Conditional aggregates are joined with their groups by the key, so every field of it is selected.
        if (rewriter.HasConditions)
        {
            foreach (var field in soql.GroupBy)
            {
                rewriter.AddGroupField(field, field.ProviderClrType);
            }
        }

        ShapedQueryExpression? result = new(soql.AsAggregate(rewriter.Items), shaper);
        foreach (var (operation, operationBody) in operations)
        {
            // The body already reads the aggregate row, so the lambda's parameter isn't used.
            var lambda = Expression.Lambda(operationBody, Expression.Parameter(shaper.Type));
            result = operation.Method == nameof(Queryable.Where)
                ? TranslateWhere(result, lambda)
                : TranslateOrdering(result, lambda, operation.Ascending, thenBy: operation.Method == nameof(Queryable.ThenBy));
            if (result == null)
            {
                return null;
            }
        }

        return result;
    }

    private static ShapedQueryExpression? DeferGroupOperation(ShapedQueryExpression source, SoqlGroupOperation operation)
        => source is { QueryExpression: SoqlExpression { IsRaw: false, IsCount: false, HasLimitOrOffset: false }, ShaperExpression: SoqlGroupingExpression { IsClientOnly: false } grouping }
            ? source.UpdateShaperExpression(grouping.WithOperation(operation))
            : null;

    private sealed class GroupSelectRewriter(SoqlExpression soql, SoqlGroupingExpression grouping, SoqlTranslator translator, bool isSubquery)
        : ExpressionVisitor
    {
        public List<SoqlField> Items { get; } = [];
        public bool Failed { get; private set; }
        private SoqlTranslator Translator => translator;

        public override Expression? Visit(Expression? node)
        {
            if (Failed || node == null)
            {
                return node;
            }

            if (node == grouping)
            {
                // The grouping itself (e.g. g.ToList()) can't be selected; only its key and aggregates.
                Failed = true;
                return node;
            }

            return base.Visit(node);
        }

        protected override Expression VisitMember(MemberExpression node)
        {
            if (node.Expression == grouping && node.Member.Name == "Key")
            {
                return new KeyRewriter(this).Visit(grouping.KeySelector)!;
            }

            // g.Key.Name: member access on the rewritten key
            var instance = Visit(node.Expression);
            switch (instance)
            {
                case NewExpression { Members: { } members } @new when members.IndexOf(node.Member) is var i and >= 0:
                    return @new.Arguments[i];
                case MemberInitExpression init
                    when init.Bindings.OfType<MemberAssignment>().FirstOrDefault(b => b.Member == node.Member) is { } binding:
                    return binding.Expression;
                default:
                    return node.Update(instance);
            }
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            var method = node.Method;

            // EF.Functions.Grouping(g.Key.Industry) => GROUPING(Industry): 1 in the subtotal rows over the field.
            if (method.DeclaringType == typeof(SalesforceDbFunctionsExtensions) && method.Name == nameof(SalesforceDbFunctionsExtensions.Grouping))
            {
                return AddGrouping(node);
            }

            if ((method.DeclaringType != typeof(Enumerable) && method.DeclaringType != typeof(Queryable)) || node.Arguments.Count == 0)
            {
                return base.VisitMethodCall(node);
            }

            var source = StripAsQueryable(node.Arguments[0]);
            LambdaExpression? selector = node.Arguments.Count == 2 ? SoqlTranslator.StripQuote(node.Arguments[1]) as LambdaExpression : null;

            // g.Select(x => x.Amount).Sum(), g.Where(o => o.IsWon).Select(o => o.Amount).Sum()
            var predicate = node.Arguments.Count == 2 ? selector : null;
            if (source is MethodCallExpression { Method.Name: nameof(Enumerable.Select), Arguments.Count: 2 } select
                && IsGroupOrItsRows(StripAsQueryable(select.Arguments[0]))
                && node.Arguments.Count == 1)
            {
                selector = SoqlTranslator.StripQuote(select.Arguments[1]) as LambdaExpression;
                source = StripAsQueryable(select.Arguments[0]);
            }

            // g.Where(o => o.IsWon).Count(): an aggregate of the rows that match.
            LambdaExpression? condition = null;
            if (source is MethodCallExpression { Method.Name: nameof(Enumerable.Where), Arguments: [var whereSource, var wherePredicate] }
                && StripAsQueryable(whereSource) == grouping
                && SoqlTranslator.StripQuote(wherePredicate) is LambdaExpression { Parameters.Count: 1 } where)
            {
                condition = where;
                source = grouping;
            }

            if (source != grouping)
            {
                return base.VisitMethodCall(node);
            }

            switch (method.Name)
            {
                // g.Count(o => o.IsWon), g.Where(o => o.IsWon).Count()
                case nameof(Enumerable.Count) or nameof(Enumerable.LongCount):
                {
                    // g.Where(a).Count(b): the rows matching both.
                    if (condition != null && predicate != null)
                    {
                        condition = Expression.Lambda(
                            Expression.AndAlso(condition.Body, ReplacingExpressionVisitor.Replace(predicate.Parameters[0], condition.Parameters[0], predicate.Body)),
                            condition.Parameters);
                        predicate = null;
                    }

                    if (!TryCondition(condition ?? predicate, method.Name, out var countCondition))
                    {
                        return node;
                    }

                    return AddAggregate(new SoqlField(CountedField(), Unwrap(node.Type), null), "COUNT", node.Type, countCondition);
                }

                case nameof(Enumerable.Sum) or nameof(Enumerable.Min) or nameof(Enumerable.Max) or nameof(Enumerable.Average)
                    when selector != null:
                {
                    var element = ReplacingExpressionVisitor.Replace(selector.Parameters[0], grouping.ElementSelector, selector.Body);
                    SoqlNode? aggregateCondition = null;
                    if (method.Name == nameof(Enumerable.Sum))
                    {
                        element = SumOperand(element);

                        // g.Sum(o => o.IsWon ? o.Amount : 0): the field's SUM over the rows that match (the others add 0); of 1, their COUNT.
                        if (condition == null && SoqlTranslator.StripConvert(element) is ConditionalExpression branches
                            && (IsZero(branches.IfFalse) || IsZero(branches.IfTrue)))
                        {
                            var test = IsZero(branches.IfFalse) ? branches.Test : Expression.Not(branches.Test);
                            var summed = SumOperand(IsZero(branches.IfFalse) ? branches.IfTrue : branches.IfFalse);
                            if (!TryCondition(Expression.Lambda(test, selector.Parameters[0]), method.Name, out var sumCondition))
                            {
                                return node;
                            }

                            if (SoqlTranslator.StripConvert(summed) is ConstantExpression { Value: { } one } && IsOne(one))
                            {
                                return AddAggregate(new SoqlField(CountedField(), Unwrap(node.Type), null), "COUNT", node.Type, sumCondition);
                            }

                            element = summed;
                            aggregateCondition = sumCondition;
                        }
                    }

                    if (condition != null && !TryCondition(condition, method.Name, out aggregateCondition))
                    {
                        return node;
                    }

                    // Min, Max and Average of no rows: LINQ throws for a value type, and is null for a nullable one.
                    if (aggregateCondition != null && method.Name != nameof(Enumerable.Sum) && node.Type.IsValueType && Nullable.GetUnderlyingType(node.Type) == null)
                    {
                        translator.Report(
                            $"A group's {method.Name} of the rows that match a condition is computed by another query of the groups, where a group none of whose rows "
                            + $"match has no {method.Name}: LINQ throws for a {node.Type.Name}. Read it as nullable, which is null for those groups "
                            + $"(g.Where(...).{method.Name}(o => (decimal?)o.Amount)).");
                        Failed = true;
                        return node;
                    }

                    if (translator.TranslateField(element) is not { IsPlainField: true } field)
                    {
                        Failed = true;
                        return node;
                    }

                    if (field.PolymorphicType != null)
                    {
                        translator.Report(PolymorphicFunction(method.Name.ToUpperInvariant(), field));
                        Failed = true;
                        return node;
                    }

                    var function = method.Name switch
                    {
                        nameof(Enumerable.Sum) => "SUM",
                        nameof(Enumerable.Min) => "MIN",
                        nameof(Enumerable.Max) => "MAX",
                        _ => "AVG"
                    };

                    return AddAggregate(
                        field with { ProviderClrType = function is "SUM" or "AVG" ? Unwrap(node.Type) : Unwrap(field.ProviderClrType) },
                        function,
                        node.Type,
                        aggregateCondition);
                }

                default:
                    Failed = true;
                    return node;
            }
        }

        /// <summary>Whether the query reads conditional aggregates, from other queries of the groups (see <see cref="SoqlConditionalAggregates"/>).</summary>
        public bool HasConditions => Items.Any(i => i.Condition != null);

        private bool IsGroupOrItsRows(Expression expression)
            => expression == grouping
               || (expression is MethodCallExpression { Method.Name: nameof(Enumerable.Where), Arguments: [var inner, _] } && StripAsQueryable(inner) == grouping);

        private static bool IsZero(Expression expression)
            => SoqlTranslator.StripConvert(expression) is ConstantExpression { Value: { } value } && IsNumber(value, 0);

        private static bool IsOne(object value) => IsNumber(value, 1);

        private static bool IsNumber(object value, decimal number)
            => value is not (bool or char) && (value.GetType().IsPrimitive || value is decimal)
               && Convert.ToDecimal(value, System.Globalization.CultureInfo.InvariantCulture) == number;

        /// <summary>
        /// The condition of an aggregate of the rows that match it, as SOQL's <c>WHERE</c> (null when it always holds), or
        /// false (with why) when it can't be sent: what a <c>Where</c> of the rows can't filter by, a condition comparing the
        /// rows with an enclosing query's, or a group that isn't read on its own (<c>ROLLUP</c>/<c>CUBE</c>, a subquery).
        /// </summary>
        private bool TryCondition(LambdaExpression? lambda, string method, out SoqlNode? condition)
        {
            condition = null;
            if (lambda == null)
            {
                return true;
            }

            // GroupBy(o => new { }) or a constant key: one group of every row, which SOQL aggregates without GROUP BY.
            if (soql.GroupBy.Count == 0)
            {
                translator.Report(
                    $"A group's {method} of the rows that match a condition is computed by another query of the groups, joined with them by their key, "
                    + "which a GroupBy by a constant or an empty key doesn't have. Aggregate the rows that match directly "
                    + "(context.Opportunities.Count(o => o.IsWon), .Where(o => o.IsWon).Sum(o => o.Amount)), or group by a field.");
                Failed = true;
                return false;
            }

            if (soql.GroupByModifier != null || isSubquery)
            {
                translator.Report(
                    $"A group's {method} of the rows that match a condition is computed by another query of the groups, whose WHERE adds the condition "
                    + "(SOQL's aggregates take none), joined with the groups by their key: "
                    + (isSubquery ? "not in a subquery or another query's projection. Run the grouped query on its own" : $"not with GROUP BY {soql.GroupByModifier}, whose subtotal rows have no key to join by. Group without subtotals")
                    + ", or aggregate on the client after AsEnumerable().");
                Failed = true;
                return false;
            }

            var body = ReplacingExpressionVisitor.Replace(lambda.Parameters[0], grouping.ElementSelector, lambda.Body);
            var translated = translator.TranslatePredicate(body);
            if (translated == null || translator.Correlation != null)
            {
                if (translated == null)
                {
                    translator.ReportUnmappedMembers(body);
                }

                translator.Report(
                    $"A group's {method} of the rows that match a condition sends the condition as SOQL's WHERE, in another query of the groups, so it "
                    + $"takes a condition a Where of the rows can (not '{lambda}'): compute the condition in a formula field, or aggregate on the client after AsEnumerable().");
                Failed = true;
                return false;
            }

            if (SoqlTranslator.Fields(translated).Any(f => f.Function == "FORMAT"))
            {
                translator.Report("EF.Functions.Format (FORMAT) can only be selected: SOQL doesn't filter by formatted values. Filter by the field itself.");
                Failed = true;
                return false;
            }

            if (SoqlFieldCapabilities.FindNotFilterable(translated) is { } notFilterable)
            {
                translator.Report(SoqlFieldCapabilities.NotFilterableMessage(notFilterable));
                Failed = true;
                return false;
            }

            if (SemiJoinProblem(soql.Predicate is { } existing ? new SoqlBinary("AND", existing, translated) : translated) is { } problem)
            {
                translator.Report(problem);
                Failed = true;
                return false;
            }

            condition = translated is SoqlBool { Value: true } ? null : translated;
            return true;
        }

        /// <summary>EF Core rewrites <c>g.Count()</c> as <c>g.AsQueryable().Count()</c>.</summary>
        private static Expression StripAsQueryable(Expression expression)
        {
            expression = SoqlTranslator.StripConvert(expression);
            while (expression is MethodCallExpression { Method.Name: nameof(Queryable.AsQueryable) or nameof(Enumerable.AsEnumerable), Arguments.Count: 1 } call)
            {
                expression = SoqlTranslator.StripConvert(call.Arguments[0]);
            }

            return expression;
        }

        /// <summary>
        /// The field whose <c>COUNT</c> is a group's rows: the Id, or in a query grouped by it, where Salesforce rejects
        /// <c>COUNT(Id)</c> ("Grouped field should not be aggregated", and <c>COUNT()</c> too, checked in an org), the
        /// <c>SystemModstamp</c>, which is never null.
        /// </summary>
        private string CountedField()
        {
            var id = soql.EntityType.FindPrimaryKey()?.Properties[0].GetSalesforceFieldName() ?? "Id";
            return soql.GroupBy.Any(f => string.Equals(f.Expression, id, StringComparison.OrdinalIgnoreCase)) ? "SystemModstamp" : id;
        }

        private Expression AddAggregate(SoqlField field, string function, Type type, SoqlNode? condition = null)
        {
            var item = field with
            {
                Function = function,
                IsAggregate = true,
                Alias = "a" + Items.Count,
                Property = null,
                FunctionOf = field.Property,
                IsOptional = true,
                Condition = condition
            };

            // The same aggregate twice (in the Select and a filter of the groups) is selected once.
            var index = Items.FindIndex(i => i == item with { Alias = i.Alias });
            if (index < 0)
            {
                index = Items.Count;
                Items.Add(item);
            }

            // A group has at least one row, so null only comes from all-null inputs; non-nullable results get default, and
            // so does a SUM, which LINQ never makes null (the Sum of nulls is 0, a null SUM in Salesforce).
            var readType = (type.IsValueType && Nullable.GetUnderlyingType(type) == null) || (function == "SUM" && type.IsValueType)
                ? Unwrap(Items[index].ProviderClrType)
                : MakeNullable(Unwrap(Items[index].ProviderClrType));
            Expression read = Expression.Call(
                SalesforceShaperMethods.ReadValueMethod.MakeGenericMethod(readType),
                Binding(soql, 0),
                Expression.Constant(index));

            return read.Type == type ? read : Expression.Convert(read, type);
        }

        private Expression AddGrouping(MethodCallExpression node)
        {
            var argument = KeyPart(node.Arguments[1]) ?? node.Arguments[1];
            var field = translator.Resolve(argument) is { IsOuter: false } reference ? reference.Field : null;
            if (field == null || !soql.GroupBy.Any(f => string.Equals(f.Expression, field.Expression, StringComparison.OrdinalIgnoreCase)))
            {
                translator.Report($"EF.Functions.Grouping needs a field of the group's key, e.g. EF.Functions.Grouping(g.Key.Industry), not '{node.Arguments[1]}'.");
                Failed = true;
                return node;
            }

            if (field.Function != null)
            {
                translator.Report($"SOQL's GROUPING takes a field, not {field.Expression}. Tell subtotal rows of a date function's key by its null value, "
                                  + "reading it as nullable, e.g. EF.Functions.Rollup((int?)a.CreatedDate.Year).");
                Failed = true;
                return node;
            }

            Items.Add(field with
            {
                Function = "GROUPING",
                IsAggregate = true,
                Alias = "a" + Items.Count,
                Property = null,
                FunctionOf = field.Property,
                IsOptional = true,
                ProviderClrType = typeof(int)
            });

            Expression read = Expression.Call(
                SalesforceShaperMethods.ReadValueMethod.MakeGenericMethod(typeof(int)), Binding(soql, 0), Expression.Constant(Items.Count - 1));
            return Expression.Equal(read, Expression.Constant(1));
        }

        /// <summary><c>g.Key.Industry</c>: the key selector's part it reads (<c>a.Industry</c>), or null.</summary>
        private Expression? KeyPart(Expression expression)
        {
            expression = SoqlTranslator.StripConvert(expression);
            if (expression is not MemberExpression { Expression: { } inner } member)
            {
                return null;
            }

            if (inner == grouping && member.Member.Name == "Key")
            {
                return grouping.KeySelector;
            }

            return KeyPart(inner) switch
            {
                NewExpression { Members: { } members } @new when members.IndexOf(member.Member) is var i and >= 0 => @new.Arguments[i],
                MemberInitExpression init when init.Bindings.OfType<MemberAssignment>().FirstOrDefault(b => b.Member == member.Member) is { } binding
                    => binding.Expression,
                { } resolved => member.Update(resolved),
                null => null
            };
        }

        public Expression AddGroupField(SoqlField field, Type type)
        {
            var index = Items.FindIndex(i => !i.IsAggregate && i.Expression == field.Expression);
            if (index < 0)
            {
                Items.Add(field with { Alias = "g" + Items.Count, IsOptional = true });
                index = Items.Count - 1;
            }

            // Sunday and midnight's hour are defaults too: a null one can't read as them.
            if (Items[index].Function is "DAY_IN_WEEK" or "HOUR_IN_DAY" && type.IsValueType && Nullable.GetUnderlyingType(type) == null)
            {
                return Expression.Call(
                    SalesforceShaperMethods.ReadRequiredKeyMethod.MakeGenericMethod(type),
                    CreateRead(soql, Items[index], index, typeof(Nullable<>).MakeGenericType(type)),
                    Expression.Constant(Items[index].Expression));
            }

            // In ROLLUP/CUBE's subtotal rows, the rolled-up key is null: a non-nullable key reads as its default there
            // (read it as nullable, e.g. (int?)a.CreatedDate.Year, to see the null).
            if (soql.GroupByModifier != null && type.IsValueType && Nullable.GetUnderlyingType(type) == null)
            {
                return Expression.Coalesce(CreateRead(soql, Items[index], index, typeof(Nullable<>).MakeGenericType(type)), Expression.Default(type));
            }

            return CreateRead(soql, Items[index], index, type);
        }

        private sealed class KeyRewriter(GroupSelectRewriter owner) : ExpressionVisitor
        {
            public override Expression? Visit(Expression? node)
                => node != null && owner.Translator.Resolve(node) is { IsOuter: false } reference && !reference.Field.IsAggregate
                    ? owner.AddGroupField(reference.Field, node.Type)
                    : base.Visit(node);
        }
    }

    protected override ShapedQueryExpression? TranslateSum(ShapedQueryExpression source, LambdaExpression? selector, Type resultType)
        => TranslateAggregate(source, selector, resultType, "SUM");

    protected override ShapedQueryExpression? TranslateAverage(ShapedQueryExpression source, LambdaExpression? selector, Type resultType)
        => TranslateAggregate(source, selector, resultType, "AVG");

    protected override ShapedQueryExpression? TranslateMin(ShapedQueryExpression source, LambdaExpression? selector, Type resultType)
        => TranslateAggregate(source, selector, resultType, "MIN");

    protected override ShapedQueryExpression? TranslateMax(ShapedQueryExpression source, LambdaExpression? selector, Type resultType)
        => TranslateAggregate(source, selector, resultType, "MAX");

    /// <summary>
    /// <c>Sum(o =&gt; o.Amount ?? 0)</c>: SUM skips nulls, which is adding 0 for them (and Sum of no rows is 0 either way),
    /// so the field's <c>SUM</c>.
    /// </summary>
    private static Expression SumOperand(Expression expression)
        => expression is BinaryExpression { NodeType: ExpressionType.Coalesce, Right: ConstantExpression { Value: { } zero } } coalesce
           && zero is int or long or short or sbyte or byte or ushort or uint or ulong or float or double or decimal
           && zero.Equals(Activator.CreateInstance(zero.GetType()))
            ? coalesce.Left
            : expression;

    private static string EnumerableAggregate(string function)
        => function switch
        {
            "SUM" => nameof(Enumerable.Sum),
            "AVG" => nameof(Enumerable.Average),
            "MIN" => nameof(Enumerable.Min),
            _ => nameof(Enumerable.Max)
        };

    /// <summary>
    /// <c>Sum</c>/<c>Min</c>/<c>Max</c>/<c>Average</c>: of the groups of a GroupBy (<c>Max(g =&gt; g.Count())</c>), of the
    /// values a <c>GROUP BY</c> returns, on the client; of the client groups, there; otherwise SOQL's aggregate.
    /// </summary>
    private ShapedQueryExpression? TranslateAggregate(ShapedQueryExpression source, LambdaExpression? selector, Type resultType, string function)
        => OnGroups(
            source,
            () => source.ShaperExpression is SoqlGroupingExpression
                ? !_isSubquery && selector != null && TranslateSelect(source, selector) is { } selected
                    ? TranslateClientAggregate(selected, null, resultType, function)
                    : null
                : TranslateRowsAggregate(source, selector, resultType, function),
            groups => ComposeAggregateOnGroups(groups, EnumerableAggregate(function), selector, resultType));

    /// <summary>
    /// An aggregate of a query's rows: SOQL's (<c>SELECT MAX(Amount) a0 FROM ...</c>), also after a top-level
    /// <c>DefaultIfEmpty()</c> (the default row's value when there are no rows); of a page (after <c>Skip</c>/<c>Take</c>)
    /// or of the rows of a <c>GROUP BY</c> (distinct values, aggregates of groups), which SOQL can't aggregate again, the
    /// values read and aggregated on the client.
    /// </summary>
    private ShapedQueryExpression? TranslateRowsAggregate(ShapedQueryExpression source, LambdaExpression? selector, Type resultType, string function)
    {
        // Of rows filtered or ordered by their children's aggregates (and paged) on the client: there too, not sorted when
        // nothing pages them (unless SOQL's ORDER BY defines a page read before the filter).
        if (!_isSubquery && ChildAggregatesOf(source) is { RowsResult: null, PageCount: null } aggregates)
        {
            if (!IsPagedOnClient(aggregates))
            {
                var unsorted = (SoqlExpression)source.QueryExpression;
                source = source.UpdateQueryExpression(
                    (unsorted.HasLimitOrOffset ? unsorted : unsorted.WithOrderings([])).WithClientOperation(aggregates with { RowOrderings = [] }));
            }

            return TranslateClientAggregate(source, selector, resultType, function);
        }

        if (source.QueryExpression is SoqlExpression { ClientOperation: { Kind: SoqlClientOperationKind.DefaultIfEmpty } defaultIfEmpty } withDefault)
        {
            if (_isSubquery || defaultIfEmpty.RowsResult != null)
            {
                return null;
            }

            // The default row is null, a value type's default or a row of nulls (after a Select of its fields), whose value is
            // the aggregate's of no rows, or that default (Max of no int values is 0 when there's a default row): SOQL's
            // aggregate of a field (refused as SOQL's is, e.g. of a polymorphic parent's field).
            if (defaultIfEmpty is { DefaultRow: null or DefaultExpression, Condition: null } && !withDefault.HasLimitOrOffset && !withDefault.IsAggregate
                && new SoqlTranslator(withDefault).TranslateField(selector == null ? source.ShaperExpression : Body(selector, source.ShaperExpression)) is { IsPlainField: true })
            {
                return TranslateAggregate(source.UpdateQueryExpression(withDefault.WithClientOperation(null)), selector, resultType, function, defaultOnEmpty: true);
            }

            // A computed value, a page, distinct values, a constant or the rows after a Where: on the client, over the values
            // read and the default row's.
            return TranslateClientAggregate(source, selector, resultType, function);
        }

        if (!_isSubquery && TryGetComposable(source, out var soql) && (soql.HasLimitOrOffset || soql.IsAggregate))
        {
            return TranslateClientAggregate(source, selector, resultType, function);
        }

        return TranslateAggregate(source, selector, resultType, function, defaultOnEmpty: false);
    }

    /// <summary>
    /// An aggregate of the values a query reads, computed on the client (see <see cref="SoqlClientOperationKind.Aggregate"/>):
    /// a page's (<c>OrderBy(o =&gt; o.CloseDate).Take(10).Sum(o =&gt; o.Amount)</c>, as SOQL's aggregate ignores the
    /// <c>LIMIT</c>) or a <c>GROUP BY</c>'s (<c>GroupBy(...).Select(g =&gt; g.Count()).Max()</c>).
    /// </summary>
    private ShapedQueryExpression? TranslateClientAggregate(ShapedQueryExpression source, LambdaExpression? selector, Type resultType, string function)
    {
        if (selector != null && selector.Body != selector.Parameters[0] && (source = TranslateSelect(source, selector)) == null)
        {
            return null;
        }

        var name = EnumerableAggregate(function);
        if (source is not
            {
                QueryExpression: SoqlExpression { ClientOperation: null or { Kind: SoqlClientOperationKind.DefaultIfEmpty or SoqlClientOperationKind.ChildAggregates, RowsResult: null } } soql,
                ShaperExpression: var values
            }
            || values is StructuralTypeShaperExpression or SoqlGroupingExpression)
        {
            AddTranslationErrorDetails(
                $"{name} of a page, of a GROUP BY's values, after DefaultIfEmpty() or after a filter or ordering by the children's aggregates is computed on the client, "
                + $"of a value of each row: pass a selector ({name}(o => o.Amount)).");
            return null;
        }

        var rows = Expression.Parameter(typeof(IEnumerable<>).MakeGenericType(values.Type), "rows");
        if (SalesforceClientGroups.Aggregate(name, rows, null, resultType) is not { } result)
        {
            AddTranslationErrorDetails(
                $"{name} of a page, of a GROUP BY's values, after DefaultIfEmpty() or after a filter or ordering by the children's aggregates is computed on the client, which can't compute it of "
                + $"{SalesforceClientGroups.DisplayName(values.Type)}: aggregate a number, date or text.");
            return null;
        }

        // After DefaultIfEmpty(), of the rows or the default row.
        var operation = soql.ClientOperation ?? new SoqlClientOperation(SoqlClientOperationKind.Aggregate);
        return source.UpdateQueryExpression(soql.WithClientOperation(operation with { RowsResult = Expression.Lambda(result, rows) }))
            .UpdateResultCardinality(ResultCardinality.Single);
    }

    /// <summary>
    /// <c>Sum</c>/<c>Min</c>/<c>Max</c>/<c>Average</c> over the whole result: <c>SELECT SUM(Amount) a0 FROM ...</c>. With
    /// <paramref name="defaultOnEmpty"/>, no rows (a null aggregate) is the result type's default (a default row's).
    /// </summary>
    private ShapedQueryExpression? TranslateAggregate(ShapedQueryExpression source, LambdaExpression? selector, Type resultType, string function, bool defaultOnEmpty)
    {
        if (!TryGetComposable(source, out var soql) || soql.HasLimitOrOffset || soql.IsAggregate)
        {
            return null;
        }

        var expression = selector == null ? source.ShaperExpression : Body(selector, source.ShaperExpression);

        if (function == "SUM")
        {
            expression = SumOperand(expression);
        }

        var translator = Translator(soql);
        if (translator.TranslateField(expression) is not { IsPlainField: true } field)
        {
            translator.ReportUnmappedMembers(expression);
            return null;
        }

        if (field.PolymorphicType != null)
        {
            AddTranslationErrorDetails(PolymorphicFunction(function, field));
            return null;
        }

        var item = field with
        {
            Function = function,
            IsAggregate = true,
            Alias = "a0",
            Property = null,
            FunctionOf = field.Property,
            IsOptional = true,
            ProviderClrType = function is "SUM" or "AVG" ? Unwrap(resultType) : Unwrap(field.ProviderClrType)
        };
        var aggregate = soql.AsAggregate([item]);

        // SUM of no rows is 0 in LINQ; MIN/MAX/AVG of no rows throw unless the result type is nullable (or there's a default row).
        var isNullable = !resultType.IsValueType || Nullable.GetUnderlyingType(resultType) != null || defaultOnEmpty;
        var method = function == "SUM"
            ? SalesforceShaperMethods.ReadValueMethod.MakeGenericMethod(isNullable ? MakeNullable(item.ProviderClrType) : item.ProviderClrType)
            : isNullable
                ? SalesforceShaperMethods.ReadValueMethod.MakeGenericMethod(MakeNullable(item.ProviderClrType))
                : SalesforceShaperMethods.ReadRequiredAggregateMethod.MakeGenericMethod(item.ProviderClrType);
        Expression read = Expression.Call(method, Binding(aggregate, 0), Expression.Constant(0));

        if (function == "SUM" ? isNullable && resultType.IsValueType
                : defaultOnEmpty && resultType.IsValueType && Nullable.GetUnderlyingType(resultType) == null && item.ProviderClrType.IsValueType)
        {
            // Sum of a nullable sequence is never null; nor the aggregate of a default row of a value type.
            read = Expression.Coalesce(read, Expression.Default(item.ProviderClrType));
        }

        return new ShapedQueryExpression(aggregate, read.Type == resultType ? read : Expression.Convert(read, resultType))
            .UpdateResultCardinality(ResultCardinality.Single);
    }

    #endregion

    /// <summary>
    /// Entity rows are already distinct (by Id). A projection of fields becomes <c>GROUP BY</c> on those fields:
    /// <c>Select(a => a.Industry).Distinct()</c> is <c>SELECT Industry g0 FROM Account GROUP BY Industry</c>.
    /// </summary>
    protected override ShapedQueryExpression? TranslateDistinct(ShapedQueryExpression source)
    {
        if (!TryGetComposable(source, out var soql))
        {
            return null;
        }

        // The queried object's records are distinct (by Id), also after Take. A parent of each row (Select(c => c.Account))
        // repeats for rows with the same parent, which SOQL can't make distinct.
        if (source.ShaperExpression is StructuralTypeShaperExpression entity)
        {
            if (entity.ValueBufferExpression is ProjectionBindingExpression { Index: 0 } && entity.StructuralType == soql.EntityType)
            {
                return source;
            }

            AddTranslationErrorDetails(
                "Distinct of a parent of each row (Select(c => c.Account).Distinct()) can't be expressed in SOQL: query the parent object "
                + "filtered by its children (context.Accounts.Where(a => a.Contacts.Any(...))), or call Distinct on the client after AsEnumerable().");
            return null;
        }

        if (soql.HasLimitOrOffset || soql.IsAggregate)
        {
            return null;
        }

        // Only fields as they are: grouping by a field isn't distinct by a value computed from it (e.g. Substring).
        var reads = new ReadCollector();
        reads.Visit(source.ShaperExpression);
        if (!IsPlainProjection(source.ShaperExpression)
            || reads.HasOtherShapers || reads.Indexes.Count == 0 || reads.Indexes.Any(i => !soql.Projection[i].IsPlainField))
        {
            return null;
        }

        if (reads.Indexes.Select(i => soql.Projection[i]).FirstOrDefault(f => f.PolymorphicType != null) is { } polymorphicKey)
        {
            AddTranslationErrorDetails(
                $"SOQL can't make values of the polymorphic relationship '{polymorphicKey.PolymorphicPath}' distinct (TYPEOF isn't allowed in GROUP BY). "
                + "Call Distinct on the client after AsEnumerable().");
            return null;
        }

        if (reads.Indexes.Select(i => NotGroupable(soql.Projection[i], "Distinct of it")).FirstOrDefault(m => m != null) is { } notGroupable)
        {
            AddTranslationErrorDetails(notGroupable + " Call Distinct on the client after AsEnumerable().");
            return null;
        }

        var map = new Dictionary<int, int>();
        var items = new List<SoqlField>();
        foreach (var index in reads.Indexes)
        {
            map[index] = items.Count;
            items.Add(soql.Projection[index] with { Alias = "g" + items.Count, IsOptional = true });
        }

        // SOQL can only order a grouped query by grouped fields.
        if (soql.Orderings.Any(o => items.All(i => i.Expression != o.Field.Expression)))
        {
            return null;
        }

        var grouped = soql.WithGroupBy(items).AsAggregate(items).WithOrderings(soql.Orderings);
        var shaper = new ReadRemapper(grouped, map).Visit(source.ShaperExpression)!;

        return new ShapedQueryExpression(grouped, shaper);
    }

    /// <summary>A projection of field reads, possibly in an anonymous type or DTO, with no computation on the client.</summary>
    private static bool IsPlainProjection(Expression expression)
        => expression switch
        {
            MethodCallExpression call => IsRead(call, out _),
            UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert => IsPlainProjection(convert.Operand),
            // A read with its property's value converter applied (see CreateRead).
            BlockExpression { Variables: [{ Name: "providerValue" }] } => true,
            NewExpression @new => @new.Arguments.All(IsPlainProjection),
            MemberInitExpression init => IsPlainProjection(init.NewExpression)
                                         && init.Bindings.All(b => b is MemberAssignment assignment && IsPlainProjection(assignment.Expression)),
            _ => false
        };

    /// <summary>Collects the value-buffer indexes a projection reads.</summary>
    private sealed class ReadCollector : ExpressionVisitor
    {
        public List<int> Indexes { get; } = [];
        public bool HasOtherShapers { get; private set; }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (IsRead(node, out var index))
            {
                if (!Indexes.Contains(index))
                {
                    Indexes.Add(index);
                }

                return node;
            }

            return base.VisitMethodCall(node);
        }

        protected override Expression VisitExtension(Expression node)
        {
            // Entities and child collections can't be grouped by.
            HasOtherShapers = true;
            return node;
        }
    }

    private sealed class ReadRemapper(SoqlExpression soql, Dictionary<int, int> map) : ExpressionVisitor
    {
        protected override Expression VisitMethodCall(MethodCallExpression node)
            => IsRead(node, out var index)
                ? node.Update(null, [Binding(soql, 0), Expression.Constant(map[index])])
                : base.VisitMethodCall(node);
    }

    private static bool IsRead(MethodCallExpression node, out int index)
    {
        if (node.Method.IsGenericMethod
            && node.Method.GetGenericMethodDefinition() == SalesforceShaperMethods.ReadValueMethod
            && node.Arguments[0] is ProjectionBindingExpression
            && node.Arguments[1] is ConstantExpression { Value: int i })
        {
            index = i;
            return true;
        }

        index = -1;
        return false;
    }

    #region Bulk operations

    // EF Core 11 declares these non-nullable; null still means "can't be translated" (with the reason added above).
#pragma warning disable CS8764

    private bool UsesBulkApi => QueryCompilationContext.Tags.Contains(SalesforceQueryableExtensions.BulkApiTag);

    /// <summary>How text is compared on the client (<c>CompareTextOnClient</c>), or null: only where Salesforce's comparison isn't needed.</summary>
    private bool ComparesTextOnClient => SalesforceOptionsExtension.ComparesTextOnClientOf(QueryCompilationContext.ContextOptions);

    protected override Expression? TranslateExecuteDelete(ShapedQueryExpression source)
        => TryGetBulkSource(source, out var idQuery)
            ? new SoqlBulkOperationExpression(SoqlBulkOperationKind.Delete, idQuery, [], UsesBulkApi)
            : NotTranslated("ExecuteDelete");

    private static string PolymorphicFunction(string function, SoqlField field)
        => $"SOQL can't apply {function} to a field of the polymorphic relationship '{field.PolymorphicPath}' (TYPEOF selects only plain fields). "
           + "Compute it on the client after AsEnumerable(), or filter by the parent's type and query that object.";

    /// <summary>
    /// The updated entity's shaper: the source's, or, when a value reads a parent (<c>c =&gt; c.Account.Name</c>) and
    /// EF Core joined the parent in, the outermost side of the join (<c>new TransparentIdentifier(contact, account)</c>).
    /// </summary>
    private static StructuralTypeShaperExpression? UpdatedEntity(Expression shaper)
        => shaper switch
        {
            StructuralTypeShaperExpression entity => entity,
            NewExpression { Arguments: [var outer, ..] } joined when IsJoin(joined) => UpdatedEntity(outer),
            _ => null
        };

    private static bool IsJoin(NewExpression expression) => expression.Type.Name.StartsWith("TransparentIdentifier", StringComparison.Ordinal);

    /// <summary>The parts of the update's (possibly nested) join: the record, its parents, and the joins between them.</summary>
    private static IEnumerable<Expression> JoinParts(Expression shaper)
    {
        yield return shaper;
        if (shaper is NewExpression joined && IsJoin(joined))
        {
            foreach (var part in joined.Arguments.SelectMany(JoinParts))
            {
                yield return part;
            }
        }
    }

    protected override Expression? TranslateExecuteUpdate(ShapedQueryExpression source, IReadOnlyList<ExecuteUpdateSetter> setters)
    {
        // A value reading a parent (c => c.Account.Name) makes EF Core join the parent in: the record is the join's outer side.
        if (UpdatedEntity(source.ShaperExpression) is not { } entity)
        {
            AddTranslationErrorDetails(
                $"ExecuteUpdate needs a query of the entities it updates; this one produces '{source.ShaperExpression.Type.Name}'. "
                + "Remove the Select or Join before ExecuteUpdate (values can read the record's and its parents' fields).");
            return NotTranslated("ExecuteUpdate");
        }

        var joinParts = JoinParts(source.ShaperExpression).ToList();
        var parents = joinParts.Where(p => p is StructuralTypeShaperExpression && p != entity).ToList();

        if (!TryGetBulkSource(source.UpdateShaperExpression(entity), out var idQuery))
        {
            return NotTranslated("ExecuteUpdate");
        }

        var soql = (SoqlExpression)source.QueryExpression;
        var translator = Translator(soql);
        var bulkSetters = new List<SoqlBulkSetter>();

        foreach (var setter in setters)
        {
            // A lambda over the record (c => c.LastName), or over a join EF Core made for parents (t => t.Inner.Name).
            Expression? Apply(LambdaExpression lambda)
                => joinParts.FirstOrDefault(p => p.Type == lambda.Parameters[0].Type) is { } part ? Body(lambda, part) : null;

            if (Apply(setter.PropertySelector) is not { } target
                || (setter.ValueExpression is LambdaExpression valueLambda && Apply(valueLambda) == null))
            {
                AddTranslationErrorDetails($"ExecuteUpdate can't relate '{setter.PropertySelector}' or its value to the updated records.");
                return NotTranslated("ExecuteUpdate");
            }

            if (translator.TranslateField(target) is not { IsPlainField: true, Property: { } property } field
                || field.Name.Contains('.')
                || property.IsPrimaryKey()
                || property.GetAfterSaveBehavior() != PropertySaveBehavior.Save)
            {
                AddTranslationErrorDetails(
                    $"ExecuteUpdate can only set writable fields of the queried object ('{setter.PropertySelector}' isn't one).");
                return NotTranslated("ExecuteUpdate");
            }

            var value = setter.ValueExpression is LambdaExpression lambda ? Apply(lambda)! : setter.ValueExpression;
            var stripped = SoqlTranslator.StripConvert(value);
            if (stripped is ConstantExpression or QueryParameterExpression)
            {
                bulkSetters.Add(new SoqlBulkSetter(field, property, stripped));
                continue;
            }

            // Computed from the record (o => o.Amount * 2): SOQL can't, so the fields it reads are queried with the Ids and
            // the value is computed for each record on the client.
            if (ComputedValues.TryCompile(value, translator, entity, parents, setter.ValueExpression.ToString(), out var computed, out var error))
            {
                bulkSetters.Add(new SoqlBulkSetter(field, property, value) { Computed = computed });
                continue;
            }

            AddTranslationErrorDetails($"ExecuteUpdate can't set '{property.Name}' to '{setter.ValueExpression}': {error}");
            return NotTranslated("ExecuteUpdate");
        }

        // The Ids, and the fields computed values read.
        var inputs = new List<SoqlField>();
        foreach (var input in bulkSetters.Where(s => s.Computed != null).SelectMany(s => s.Computed!.Inputs))
        {
            if (!string.Equals(input.Name, idQuery.Projection[0].Name, StringComparison.OrdinalIgnoreCase)
                && !inputs.Any(f => ComputedValues.SameInput(f, input)))
            {
                inputs.Add(input);
            }

            // A parent mapped to record types is read only when it's of one: its record type is checked with it.
            if (input.RecordTypePath is { } path
                && !inputs.Any(f => f.RecordTypePath == path && f.Name.EndsWith(".RecordType.DeveloperName", StringComparison.Ordinal)))
            {
                inputs.Add(new SoqlField(path + ".RecordType.DeveloperName", typeof(string), null) { IsOptional = true, RecordTypePath = path });
            }
        }
        if (inputs.Count > 0)
        {
            idQuery = idQuery.WithProjection([idQuery.Projection[0], .. inputs], []);
        }

        return new SoqlBulkOperationExpression(SoqlBulkOperationKind.Update, idQuery, bulkSetters, UsesBulkApi);
    }

    /// <summary>The query's matching records, selecting only their Ids.</summary>
    private bool TryGetBulkSource(ShapedQueryExpression source, out SoqlExpression idQuery)
    {
        idQuery = null!;
        if (!TryGetComposable(source, out var soql)
            || soql.IsAggregate
            || source.ShaperExpression is not StructuralTypeShaperExpression { ValueBufferExpression: ProjectionBindingExpression { Index: 0 } })
        {
            return false;
        }

        if (soql.EntityType.FindPrimaryKey() is not { Properties: [var key] }
            || key.ClrType != typeof(string)
            || !string.Equals(key.GetSalesforceFieldName(), "Id", StringComparison.OrdinalIgnoreCase))
        {
            AddTranslationErrorDetails("ExecuteDelete and ExecuteUpdate need an entity keyed by its Salesforce Id.");
            return false;
        }

        idQuery = soql.WithProjection([soql.Projection[key.GetIndex()]], []);
        return true;
    }

    /// <summary>
    /// A bulk operation that can't be translated. EF Core 10 turns null into an error with the reason added through
    /// AddTranslationErrorDetails; EF Core 11 expects the provider to throw.
    /// </summary>
    private Expression? NotTranslated(string operation)
#if NET11_0_OR_GREATER
        => throw new InvalidOperationException(
            $"The {operation} operation couldn't be translated to Salesforce: {TranslationErrorDetails ?? "SOQL can't express it."}");
#else
        => null;
#endif

#pragma warning restore CS8764
    #endregion

    #region Element operators and counts

    protected override ShapedQueryExpression? TranslateFirstOrDefault(
        ShapedQueryExpression source, LambdaExpression? predicate, Type returnType, bool returnDefaultOnEmpty)
        => TranslateSingleResult(source, predicate, returnType, returnDefaultOnEmpty, limit: 1);

    protected override ShapedQueryExpression? TranslateSingleOrDefault(
        ShapedQueryExpression source, LambdaExpression? predicate, Type returnType, bool returnDefaultOnEmpty)
        // Fetch two rows so that EF Core can detect (and throw for) more than one match.
        => TranslateSingleResult(source, predicate, returnType, returnDefaultOnEmpty, limit: 2);

    private ShapedQueryExpression? TranslateSingleResult(
        ShapedQueryExpression source, LambdaExpression? predicate, Type returnType, bool returnDefaultOnEmpty, int limit)
    {
        if (ClientGroups(source, convert: true) is { } groups)
        {
            return ComposeSingleOnGroups(groups, predicate, returnDefaultOnEmpty, limit);
        }

        // FromSoql with its own LIMIT or OFFSET, which another LIMIT can't be combined with: stop reading after the
        // first row (First) or the second (Single, so that EF Core can detect more than one).
        if (source.QueryExpression is SoqlExpression { IsRaw: true } rawSoql && predicate == null
            && (rawSoql.HasLimitOrOffset || SoqlClauses.Parse(rawSoql.RawSoql!) is not { Limit: null, Offset: null, GroupBy: null }))
        {
            source = source.UpdateQueryExpression(rawSoql.WithClientRowLimit(limit));
            if (source.ShaperExpression.Type != returnType)
            {
                source = source.UpdateShaperExpression(Expression.Convert(source.ShaperExpression, returnType));
            }

            return source.UpdateResultCardinality(returnDefaultOnEmpty ? ResultCardinality.SingleOrDefault : ResultCardinality.Single);
        }

        if (predicate != null)
        {
            // FirstOrDefault(x => x.Won > 2) of conditional aggregates: filtered on the client, as a Where.
            if (NotAfterConditionalGroupsPage(source) == null)
            {
                return null;
            }

            // A condition on the children's aggregates filters the rows on the client, where the row is then taken too.
            source = TranslateWhere(source, predicate)!;
            if (source == null)
            {
                return null;
            }
        }

        // Of groups filtered or ordered on the client: taken there.
        if (ConditionalGroupsOf(source) is { } conditionalGroups)
        {
            if (PageConditionalGroups(source, conditionalGroups, Expression.Constant(limit), skip: false) is not { } page)
            {
                return null;
            }

            return (page.ShaperExpression.Type == returnType ? page : page.UpdateShaperExpression(Expression.Convert(page.ShaperExpression, returnType)))
                .UpdateResultCardinality(returnDefaultOnEmpty ? ResultCardinality.SingleOrDefault : ResultCardinality.Single);
        }

        if (ChildAggregatesOf(source) is { } aggregates)
        {
            return SingleOfChildAggregates(source, aggregates, returnType, returnDefaultOnEmpty, limit);
        }

        if (TryGetComposable(source, out var soql) ? soql.Limit != null : !TryGetComposableRaw(source, "First/Single", (c, raw) => c.Limit == null && raw.Limit == null, out soql))
        {
            return null;
        }

        // Single's order doesn't matter: the orderings by a ?? are left out (a variable's too, which could otherwise be
        // refused when the query runs), unless a page comes before it (Skip(1).Single() takes the ordering's page). First's
        // would take the page.
        if (limit == 2 && !soql.HasLimitOrOffset && soql.Orderings.Any(o => o.Fallback != null))
        {
            soql = soql.WithOrderings(soql.Orderings.Where(o => o.Fallback == null).ToList());
        }
        else if (PagesClientOrdering(soql) is { } pagesClient)
        {
            AddTranslationErrorDetails(pagesClient);
            return null;
        }

        source = source.UpdateQueryExpression(soql.WithLimit(Expression.Constant(limit)));

        if (source.ShaperExpression.Type != returnType)
        {
            source = source.UpdateShaperExpression(Expression.Convert(source.ShaperExpression, returnType));
        }

        return source.UpdateResultCardinality(returnDefaultOnEmpty ? ResultCardinality.SingleOrDefault : ResultCardinality.Single);
    }

    protected override ShapedQueryExpression? TranslateCount(ShapedQueryExpression source, LambdaExpression? predicate)
        => OnGroups(source, () => TranslateCountCore(source, predicate, typeof(int)),
            groups => ComposeScalarOnGroups(groups, nameof(Enumerable.Count), predicate));

    protected override ShapedQueryExpression? TranslateLongCount(ShapedQueryExpression source, LambdaExpression? predicate)
        => OnGroups(source, () => TranslateCountCore(source, predicate, typeof(long)),
            groups => ComposeScalarOnGroups(groups, nameof(Enumerable.LongCount), predicate));

    protected override ShapedQueryExpression? TranslateAny(ShapedQueryExpression source, LambdaExpression? predicate)
        => OnGroups(source, () => TranslateAnyOnServer(source, predicate),
            groups => ComposeScalarOnGroups(groups, nameof(Enumerable.Any), predicate));

    private ShapedQueryExpression? TranslateAnyOnServer(ShapedQueryExpression source, LambdaExpression? predicate)
    {
        if (TryCountChildAggregates(source, predicate, nameof(Queryable.Any), out var any))
        {
            return any;
        }

        if (IsPage(source))
        {
            return TranslatePageCount(source, predicate, SoqlClientOperationKind.Any);
        }

        var count = TranslateCountCore(source, predicate, typeof(int));

        return count?.UpdateShaperExpression(
            Expression.GreaterThan(count.ShaperExpression, Expression.Constant(0)));
    }

    /// <summary>A page (after Skip or Take) of a query's rows, which COUNT() can't count: its rows are counted on the client.</summary>
    private bool IsPage(ShapedQueryExpression source)
        => !_isSubquery && source is { QueryExpression: SoqlExpression { HasLimitOrOffset: true, IsRaw: false }, ShaperExpression: not SoqlGroupingExpression }
           && TryGetComposable(source, out _);

    /// <summary>
    /// <c>Count</c>, <c>LongCount</c>, <c>Any</c> or <c>All</c> after <c>Skip</c>/<c>Take</c>: SOQL's <c>COUNT()</c> counts
    /// every matching row, whatever the <c>LIMIT</c> and <c>OFFSET</c>, so the page is read, selecting only its Ids
    /// (<c>SELECT Id ... ORDER BY ... LIMIT 5 OFFSET 10</c>), and counted on the client (<c>Any</c> reads one row). With a
    /// condition, which can't filter the page's rows in SOQL (a WHERE applies before the LIMIT), a second query counts the
    /// page's rows that match it: <c>SELECT COUNT() ... WHERE condition AND Id IN (the page's Ids)</c> (<c>All</c>: that
    /// don't), so that the condition has SOQL's semantics, as in any filter.
    /// </summary>
    private ShapedQueryExpression? TranslatePageCount(ShapedQueryExpression source, LambdaExpression? predicate, SoqlClientOperationKind kind)
    {
        var soql = (SoqlExpression)source.QueryExpression;
        var operation = new SoqlClientOperation(kind);
        Expression shaper = Expression.Constant(true);
        if (predicate != null)
        {
            var idIndex = soql.Projection.ToList().FindIndex(f => f is { IsPlainField: true, Alias: null, PolymorphicType: null }
                                                                  && string.Equals(f.Name, "Id", StringComparison.OrdinalIgnoreCase));
            if (soql.IsAggregate)
            {
                return TranslatePageCountOnClient(source, predicate, kind);
            }

            if (idIndex < 0)
            {
                AddTranslationErrorDetails(
                    $"{kind} with a condition after Skip or Take needs the page's records' Ids, which a page of distinct values or groups doesn't have: "
                    + "filter before paging, or test the page on the client (AsEnumerable()).");
                return null;
            }

            var unpaged = source.UpdateQueryExpression(soql.WithLimit(null).WithOffset(null).WithOrderings([]));
            if (TranslateOperatorPredicate(unpaged, predicate, "Count, Any or All") is not { QueryExpression: SoqlExpression filtered })
            {
                return null;
            }

            var idField = soql.Projection[idIndex];
            // COUNT() runs over REST: Bulk API query jobs don't count (the page itself is read through one, as asked).
            operation = operation with { CountQuery = filtered.AsCount().WithoutBulkApi(), IdField = idField };
            shaper = CreateRead(soql, idField, idIndex, typeof(string));
        }

        // Any without a condition reads at most one row of the page: LIMIT 1, or none for Take(0).
        if (kind == SoqlClientOperationKind.Any && predicate == null)
        {
            soql = soql.WithLimit(soql.Limit switch
            {
                null => Expression.Constant(1),
                ConstantExpression { Value: var limit } => Expression.Constant(Math.Clamp(Convert.ToInt32(limit), 0, 1)),
                var limit => Expression.Call(ClampMethod, Expression.Convert(limit, typeof(int)), Expression.Constant(0), Expression.Constant(1))
            });
        }

        return new ShapedQueryExpression(soql.WithClientOperation(operation), shaper).UpdateResultCardinality(ResultCardinality.Single);
    }

    /// <summary>
    /// A condition over a page of distinct values or groups (<c>Select(a =&gt; a.Employees).Distinct().Take(5).Any(n =&gt; n &gt; 100)</c>),
    /// whose rows have no Ids to count it over in SOQL: evaluated on the client over the page's rows, which is done only
    /// for conditions evaluated there exactly as Salesforce does (see <see cref="SoqlClientFilter"/>).
    /// </summary>
    private ShapedQueryExpression? TranslatePageCountOnClient(ShapedQueryExpression source, LambdaExpression predicate, SoqlClientOperationKind kind)
    {
        var soql = (SoqlExpression)source.QueryExpression;
        var translator = Translator(soql);
        var body = Body(predicate, source.ShaperExpression);
        var condition = translator.TranslatePredicate(body);
        if (condition == null)
        {
            translator.ReportUnmappedMembers(body);
            return null;
        }

        // The fields are read at their positions in the grouped query's projection (aliased there).
        var projection = soql.Projection.Select(f => f with { Alias = null }).ToList();
        var compareText = ComparesTextOnClient;
        if (SoqlClientFilter.Blocker(condition, compareText) != null
            || SoqlClientFilter.Fields(condition).Any(f => SoqlClientFilter.IndexOf(projection, f) < 0))
        {
            var operation = kind == SoqlClientOperationKind.LongCount ? "LongCount" : kind.ToString();
            AddTranslationErrorDetails(
                $"{operation} with a condition after Skip or Take of distinct values or groups is evaluated on the client, over the page's values "
                + "(they have no Ids to count it over in SOQL), which is done only for conditions the provider evaluates exactly as Salesforce "
                + "does: null checks, and checkboxes, whole numbers, dates and date/times compared with values of their type. "
                + (!compareText
                    ? "Not text or picklists (Salesforce compares them ignoring case, by the org's collation: to compare them with ==, !=, "
                      + "Contains of a list, StartsWith, EndsWith, Contains and text ranges on the client as Salesforce does, turn on CompareTextOnClient() "
                      + "in UseSalesforce(..., o => o.CompareTextOnClient())), "
                    : "Text and picklists with ==, !=, Contains of a list, StartsWith, EndsWith and Contains, and text's ranges (string.Compare, "
                      + "CompareTo) as Salesforce orders text (CompareTextOnClient), but not the ranges of picklists or Ids, ")
                + "fractional numbers (a currency field compares converted amounts in multi-currency orgs), aggregates or functions. Filter "
                + "before Distinct or GroupBy, or test the page on the client (AsEnumerable()).");
            return null;
        }

        return new ShapedQueryExpression(
                soql.WithClientOperation(new SoqlClientOperation(kind) { ClientFilter = new SoqlClientFilter(condition, compareText).Bind(projection) }),
                Binding(soql, 0))
            .UpdateResultCardinality(ResultCardinality.Single);
    }

    private static readonly System.Reflection.MethodInfo ClampMethod = typeof(Math).GetMethod(nameof(Math.Clamp), [typeof(int), typeof(int), typeof(int)])!;

    private ShapedQueryExpression? TranslateCountCore(ShapedQueryExpression source, LambdaExpression? predicate, Type resultType)
    {
        if (TryCountChildAggregates(source, predicate, resultType == typeof(long) ? nameof(Queryable.LongCount) : nameof(Queryable.Count), out var counted))
        {
            return counted;
        }

        if (IsPage(source))
        {
            return TranslatePageCount(source, predicate, resultType == typeof(long) ? SoqlClientOperationKind.LongCount : SoqlClientOperationKind.Count);
        }

        // In a filter or another query's projection, COUNT() would count every matching row (refused below, and by a predicate's Where).
        if (source.QueryExpression is SoqlExpression { HasLimitOrOffset: true, IsRaw: false })
        {
            AddTranslationErrorDetails(
                "SOQL's COUNT() counts every matching row, whatever the LIMIT and OFFSET, so Count, Any and All of a page (after Skip or Take) "
                + "are only computed for a query's own rows, not in a filter or another query's projection: filter instead of paging, or count on the client.");
        }

        if (predicate != null)
        {
            source = TranslateOperatorPredicate(source, predicate, "Count, Any or All")!;
            if (source == null)
            {
                return null;
            }
        }

        // GroupBy(...).Count() without a Select: group by the key alone (with the groups' filters).
        if (source is { QueryExpression: SoqlExpression { GroupBy.Count: > 0, IsCount: false, HasLimitOrOffset: false } filteredSoql, ShaperExpression: SoqlGroupingExpression { Operations.Count: > 0 } filtered })
        {
            source = TranslateGroupSelect(filteredSoql, filtered, Expression.Property(filtered, "Key"))!;
            if (source == null)
            {
                return null;
            }
        }
        else if (source is { QueryExpression: SoqlExpression { GroupBy.Count: > 0, IsCount: false, HasLimitOrOffset: false } groupedSoql, ShaperExpression: SoqlGroupingExpression })
        {
            source = new ShapedQueryExpression(
                groupedSoql.AsAggregate(groupedSoql.GroupBy.Select((f, i) => f with { Alias = "g" + i, IsOptional = true }).ToList()),
                Expression.Constant(null));
        }

        // Counting groups (or distinct values): the grouped query's number of rows (not of groups filtered on the client).
        if (ConditionalGroupsOf(source) != null)
        {
            ReportAfterConditionalGroups();
            return null;
        }

        if (source.QueryExpression is SoqlExpression { GroupBy.Count: > 0, IsCount: false, HasLimitOrOffset: false } grouped)
        {
            var rowCount = grouped.AsRowCount();
            var countRead = Expression.Call(
                SalesforceShaperMethods.ReadValueMethod.MakeGenericMethod(typeof(int)), Binding(rowCount, 0), Expression.Constant(0));

            return new ShapedQueryExpression(rowCount, Expression.Convert(countRead, resultType))
                .UpdateResultCardinality(ResultCardinality.Single);
        }

        // COUNT() doesn't apply LIMIT/OFFSET the way LINQ does; refuse rather than miscount.
        if (TryGetComposable(source, out var soql)
                ? soql.HasLimitOrOffset || soql.GroupBy.Count > 0
                : !TryGetComposableRaw(source, "Count",
                    (c, raw) => c is { GroupBy: null, Limit: null, Offset: null } && !raw.HasLimitOrOffset, out soql))
        {
            return null;
        }

        var countSoql = soql.AsCount();
        var read = Expression.Call(
            SalesforceShaperMethods.ReadValueMethod.MakeGenericMethod(typeof(int)), Binding(countSoql, 0), Expression.Constant(0));

        return new ShapedQueryExpression(countSoql, Expression.Convert(read, resultType))
            .UpdateResultCardinality(ResultCardinality.Single);
    }

    #endregion

    private static bool IsValue(Expression expression)
        => expression is ConstantExpression or QueryParameterExpression;

    #region Unsupported operators

    /// <summary>
    /// <c>context.Accounts.All(a =&gt; condition)</c>: <c>!Any(a =&gt; !condition)</c>, a count of the rows that don't match.
    /// The negated condition is translated as a filter's, with C#'s null semantics (verified against an org: <c>NOT (x &gt; 'M')</c>
    /// matches a null x, as <c>!(x &gt; "M")</c> does).
    /// </summary>
    protected override ShapedQueryExpression? TranslateAll(ShapedQueryExpression source, LambdaExpression predicate)
    {
        // In a filter (a.Contacts.All(...)), All is a semi-join, translated with the filter.
        if (_isSubquery)
        {
            return null;
        }

        return OnGroups(source, () => TranslateAllOnServer(source, predicate),
            groups => ComposeScalarOnGroups(groups, nameof(Enumerable.All), predicate));
    }

    private ShapedQueryExpression? TranslateAllOnServer(ShapedQueryExpression source, LambdaExpression predicate)
    {
        var negated = Expression.Lambda(Expression.Not(predicate.Body), predicate.Parameters);
        if (TryCountChildAggregates(source, negated, nameof(Queryable.All), out var all))
        {
            return all;
        }

        if (IsPage(source))
        {
            return TranslatePageCount(source, negated, SoqlClientOperationKind.All);
        }

        var any = TranslateAnyOnServer(source, negated);
        return any?.UpdateShaperExpression(Expression.Not(any.ShaperExpression));
    }
    protected override ShapedQueryExpression? TranslateCast(ShapedQueryExpression source, Type castType) => null;
    protected override ShapedQueryExpression? TranslateConcat(ShapedQueryExpression source1, ShapedQueryExpression source2)
        => NoSetOperations("Concat");
    /// <summary>
    /// <c>context.Accounts.Select(a =&gt; a.Name).Contains(name)</c>: whether a row has the value, as
    /// <c>Any(a =&gt; a.Name == name)</c> (<c>SELECT COUNT() FROM Account WHERE Name = ...</c>).
    /// </summary>
    protected override ShapedQueryExpression? TranslateContains(ShapedQueryExpression source, Expression item)
    {
        // Contains over a subquery in a filter is a semi-join, translated with the filter.
        if (_isSubquery || !IsValue(item is UnaryExpression { NodeType: ExpressionType.Convert, Operand: var operand } ? operand : item)
            || source.ShaperExpression is StructuralTypeShaperExpression or SoqlGroupingExpression or SoqlClientGroupsExpression)
        {
            return null;
        }

        var row = Expression.Parameter(source.ShaperExpression.Type, "row");
        BinaryExpression equal;
        try
        {
            equal = Expression.Equal(row, item.Type == row.Type ? item : Expression.Convert(item, row.Type));
        }
        catch (InvalidOperationException)
        {
            // A type without ==, e.g. a struct mapped through a value converter.
            AddTranslationErrorDetails(
                $"Contains needs values that can be compared with ==, which '{row.Type.Name}' can't. Filter with Any(x => ...) on its fields instead.");
            return null;
        }

        return TranslateAny(source, Expression.Lambda(equal, row));
    }
    /// <summary>
    /// <c>context.Employees.Where(...).DefaultIfEmpty()</c>: the rows, or the default (null, or a value type's default) when
    /// there are none, added on the client. Only a <c>Select</c> of a value that doesn't depend on the row can follow it.
    /// <c>DefaultIfEmpty(value)</c> isn't translated, as on EF Core's relational providers.
    /// </summary>
    protected override ShapedQueryExpression? TranslateDefaultIfEmpty(ShapedQueryExpression source, Expression? defaultValue)
    {
        if (_isSubquery || defaultValue != null || source.ShaperExpression is SoqlGroupingExpression || !TryGetComposable(source, out var soql))
        {
            return null;
        }

        return source.UpdateQueryExpression(soql.WithClientOperation(
            new SoqlClientOperation(SoqlClientOperationKind.DefaultIfEmpty) { DefaultRow = Expression.Default(source.ShaperExpression.Type) }));
    }
    /// <summary><c>OrderBy(...).ElementAt(n)</c>: <c>LIMIT 1 OFFSET n</c>.</summary>
    protected override ShapedQueryExpression? TranslateElementAtOrDefault(ShapedQueryExpression source, Expression index, bool returnDefaultOnEmpty)
    {
        // Of the groups of a final GroupBy, on the client: in an order, as for rows.
        if (ClientGroups(source, convert: true) is { } groups)
        {
            if (!GroupsOrdered(groups))
            {
                AddTranslationErrorDetails(
                    "ElementAt of the groups of a final GroupBy needs an order: they're in the order their keys first appear in the rows, "
                    + "which SOQL returns in no particular order. Order the groups (OrderBy(g => g.Key)) or the rows before GroupBy.");
                return null;
            }

            if (!IsValue(index))
            {
                AddTranslationErrorDetails("ElementAt of the groups of a final GroupBy is applied on the client, with an index that's a constant or a variable, not computed in the query.");
                return null;
            }

            if (index is ConstantExpression { Value: int and < 0 })
            {
                AddTranslationErrorDetails("ElementAt's index can't be negative.");
                return null;
            }

            // A negative variable throws (ElementAt) or is no group (ElementAtOrDefault) when the query runs, as in LINQ.
            return ComposeOnGroups(
                groups,
                result => Expression.Call(
                    SalesforceClientGroups.AtMethod.MakeGenericMethod(SalesforceClientGroups.ElementType(result.Type)),
                    result, index, Expression.Constant(returnDefaultOnEmpty)),
                returnDefaultOnEmpty ? ResultCardinality.SingleOrDefault : ResultCardinality.Single);
        }

        if (ChildAggregatesOf(source) is { } aggregates)
        {
            return ElementAtOfChildAggregates(source, aggregates, index, returnDefaultOnEmpty);
        }

        if (TryGetComposable(source, out var soql))
        {
            if (soql.Orderings.Count == 0)
            {
                AddTranslationErrorDetails("ElementAt needs an order: SOQL returns rows in no particular order otherwise. Add OrderBy(...).");
                return null;
            }

            if (soql.HasLimitOrOffset)
            {
                AddTranslationErrorDetails("ElementAt after Skip or Take can't be expressed in SOQL (its OFFSET applies before LIMIT): fold the positions into one Skip.");
                return null;
            }
        }

        return TranslateSkip(source, index) is { } skipped
            ? TranslateSingleResult(skipped, null, source.ShaperExpression.Type, returnDefaultOnEmpty, limit: 1)
            : null;
    }
    protected override ShapedQueryExpression? TranslateExcept(ShapedQueryExpression source1, ShapedQueryExpression source2)
        => NoSetOperations("Except");
    protected override ShapedQueryExpression? TranslateGroupJoin(ShapedQueryExpression outer, ShapedQueryExpression inner, LambdaExpression outerKeySelector, LambdaExpression innerKeySelector, LambdaExpression resultSelector) => null;
    protected override ShapedQueryExpression? TranslateIntersect(ShapedQueryExpression source1, ShapedQueryExpression source2)
        => NoSetOperations("Intersect");

    /// <summary>
    /// <c>OrderBy(...).Last()</c>: the first row of the reversed ordering. Nulls sort first ascending (Salesforce's
    /// default) and last descending (sent with NULLS LAST), so reversing each ordering keeps them where they were.
    /// </summary>
    protected override ShapedQueryExpression? TranslateLastOrDefault(ShapedQueryExpression source, LambdaExpression? predicate, Type returnType, bool returnDefaultOnEmpty)
    {
        if (ClientGroups(source, convert: true) is { } groups)
        {
            return ComposeLastOnGroups(groups, predicate, returnDefaultOnEmpty);
        }

        if (ChildAggregatesOf(source) != null)
        {
            return LastOfChildAggregates(source, predicate, returnType, returnDefaultOnEmpty);
        }

        if (!TryGetComposable(source, out var soql))
        {
            return null;
        }

        if (soql.Orderings.Count == 0)
        {
            AddTranslationErrorDetails("Last needs an order: SOQL has no last row otherwise. Add OrderBy(...), or use First with the order reversed.");
            return null;
        }

        if (soql.HasLimitOrOffset)
        {
            AddTranslationErrorDetails("Last after Skip or Take can't be expressed in SOQL (its order would have to be reversed within the page). Read the page and take its last row on the client.");
            return null;
        }

        if (PagesClientOrdering(soql) is { } pagesClient)
        {
            AddTranslationErrorDetails(pagesClient);
            return null;
        }

        var reversed = soql.WithOrderings(soql.Orderings.Select(o => o with { IsAscending = !o.IsAscending }).ToList());
        return TranslateSingleResult(source.UpdateQueryExpression(reversed), predicate, returnType, returnDefaultOnEmpty, limit: 1);
    }

    /// <summary>
    /// Why Salesforce would reject a filter's semi-joins (verified against an org): more than two, or one under OR or NOT
    /// (only top-level conditions joined with AND can be subqueries).
    /// </summary>
    private static string? SemiJoinProblem(SoqlNode predicate)
    {
        const string Subquery = "a subquery (Any(), All(), or Contains over a query of another object)";
        if (SemiJoins(predicate) > 2)
        {
            return $"SOQL allows at most two semi-joins in a filter, and this one has {SemiJoins(predicate)} (each {Subquery} is one): "
                   + "filter by some of them in another query, or on the client.";
        }

        return Nested(predicate, nested: false)
            ? $"SOQL doesn't allow {Subquery} inside OR or a negated condition (NOT (... && ...)): keep each subquery a condition of its own, "
              + "joined to the rest with &&, or filter on the client."
            : null;

        static bool Nested(SoqlNode node, bool nested)
            => node switch
            {
                SoqlSemiJoin => nested,
                SoqlBinary { Operator: "AND" } and => Nested(and.Left, nested) || Nested(and.Right, nested),
                SoqlBinary binary => Nested(binary.Left, true) || Nested(binary.Right, true),
                SoqlNot not => Nested(not.Operand, true),
                _ => false
            };
    }

    private static int SemiJoins(SoqlNode node)
        => node switch
        {
            SoqlSemiJoin => 1,
            SoqlBinary binary => SemiJoins(binary.Left) + SemiJoins(binary.Right),
            SoqlNot not => SemiJoins(not.Operand),
            _ => 0
        };

    /// <summary>
    /// A query left in a projection (one of another object, not a child relationship's) can't be nested in SOQL, and
    /// can't run on the client either: reports why.
    /// </summary>
    private bool HasSubquery(Expression projection)
    {
        var finder = new SubqueryFinder();
        finder.Visit(projection);
        if (finder.Found is not { } subquery)
        {
            return false;
        }

        AddTranslationErrorDetails(finder.Correlated
            // context.Contacts.Where(c => c.LastName == a.Name).FirstOrDefault()
            ? $"SOQL can't nest this query of {subquery.EntityType.DisplayName()} matched to each row in a SELECT: it nests only a child "
              + "relationship's records, which can be selected (a.Contacts.Select(c => new { ... }).ToList()), aggregated (a.Contacts.Count()) "
              + "or taken one (a.Contacts.OrderBy(c => c.LastName).FirstOrDefault()). Query the object separately for other uses."
            : $"SOQL nests only child relationship subqueries in a SELECT, not a query of {subquery.EntityType.DisplayName()}: "
              + "run it as a separate query, or reach the related records through a navigation.");
        return true;
    }

    private sealed class SubqueryFinder : ExpressionVisitor
    {
        public EntityQueryRootExpression? Found { get; private set; }

        /// <summary>Whether the query found reads the enclosing query's rows.</summary>
        public bool Correlated { get; private set; }

        public override Expression? Visit(Expression? node)
        {
            if (Found != null || node == null)
            {
                return node;
            }

            // A query operator over a query root: the subquery, correlated when it reads the enclosing row.
            if (node is MethodCallExpression call && QueryRoot(call) is { } subqueryRoot)
            {
                Found = subqueryRoot;
                Correlated = ReadsRow(call);
                return node;
            }

            if (node is EntityQueryRootExpression root)
            {
                Found = root;
                return node;
            }

            // The shapers' own nodes (entities, child collections) aren't subqueries left in the projection.
            return node is StructuralTypeShaperExpression or SoqlCollectionShaperExpression or ShapedQueryExpression ? node : base.Visit(node);
        }

        private static EntityQueryRootExpression? QueryRoot(MethodCallExpression call)
        {
            Expression? source = call;
            while (source is MethodCallExpression { Arguments.Count: > 0 } method
                   && (method.Method.DeclaringType == typeof(Queryable) || method.Method.DeclaringType == typeof(Enumerable)))
            {
                source = method.Arguments[0];
            }

            return source as EntityQueryRootExpression;
        }
    }

    /// <summary>Whether the expression reads a row of an enclosing query (its shaper, or a value read from its buffer).</summary>
    private static bool ReadsRow(Expression expression)
    {
        var finder = new BindingFinder(_ => true);
        finder.Visit(expression);
        return finder.Found;
    }

    /// <summary>
    /// Whether <paramref name="expression"/> reads <paramref name="source"/>'s rows: its shaper (an entity), or a value its
    /// projection reads (<c>Select(a =&gt; new { a.Id, a.Name })</c> before, then <c>x.Name</c>).
    /// </summary>
    private static bool ReadsRowsOf(Expression expression, ShapedQueryExpression source)
    {
        var queries = new HashSet<Expression>(ReferenceEqualityComparer.Instance) { source.QueryExpression };
        new BindingFinder(b =>
        {
            queries.Add(b.QueryExpression);
            return false;
        }).Visit(source.ShaperExpression);

        var finder = new BindingFinder(b => queries.Contains(b.QueryExpression));
        finder.Visit(expression);
        return finder.Found;
    }

    private sealed class BindingFinder(Func<ProjectionBindingExpression, bool> match) : ExpressionVisitor
    {
        public bool Found { get; private set; }

        public override Expression? Visit(Expression? node)
        {
            if (Found || node == null)
            {
                return node;
            }

            if (node is ProjectionBindingExpression binding)
            {
                Found = match(binding);
                return node;
            }

            return base.Visit(node);
        }
    }

    private static readonly System.Reflection.MethodInfo ParentUnavailableMethod
        = typeof(SalesforceQueryableMethodTranslatingExpressionVisitor).GetMethod(nameof(ParentUnavailable), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;

    private static T ParentUnavailable<T>()
        => throw new InvalidOperationException(
            "SelectMany over a child relationship returns only the children. To read the parent's fields too, query the child object and reach "
            + "the parent through its navigation, e.g. context.Contacts.Where(c => c.Account!.Industry == x).Select(c => new { c.LastName, c.Account!.Name }).");

    private ShapedQueryExpression? NoSetOperations(string method)
    {
        AddTranslationErrorDetails(
            $"SOQL has no UNION, EXCEPT or INTERSECT, so {method} can't be translated. Combine the filters in one query (with || or !), "
            + $"or run the queries separately and combine the results on the client (AsEnumerable().{method}(...)).");
        return null;
    }
    /// <summary>
    /// <c>OfType&lt;EnterpriseAccount&gt;()</c> on a record type hierarchy: only the records of that type's record types.
    /// </summary>
    protected override ShapedQueryExpression? TranslateOfType(ShapedQueryExpression source, Type resultType)
    {
        if (source.ShaperExpression is not StructuralTypeShaperExpression
            {
                StructuralType: IEntityType entityType,
                ValueBufferExpression: ProjectionBindingExpression { Index: { } offset }
            } shaper)
        {
            return null;
        }

        if (resultType.IsAssignableFrom(entityType.ClrType))
        {
            return source;
        }

        if (entityType.GetDerivedTypes().FirstOrDefault(t => t.ClrType == resultType) is not { } derived
            || !TryGetComposable(source, out var soql)
            || soql.HasLimitOrOffset
            || soql.IsAggregate
            || soql.FindBlock(offset) is not { PolymorphicType: null } block)
        {
            return null;
        }

        // The record type of the entity selected: the queried object's, or a parent's (Select(c => c.Account).OfType<T>()).
        // A parent's check also excludes rows without one.
        var filter = SalesforceRecordTypes.Filter(derived);
        return new ShapedQueryExpression(
            filter == null ? soql : soql.WithPredicate(SoqlTranslator.RecordTypeCheck(block.Path == null ? "" : block.Path + ".", filter, equal: true)),
            new StructuralTypeShaperExpression(derived, shaper.ValueBufferExpression, shaper.IsNullable));
    }
    protected override ShapedQueryExpression? TranslateReverse(ShapedQueryExpression source) => null;
    protected override ShapedQueryExpression? TranslateRightJoin(ShapedQueryExpression outer, ShapedQueryExpression inner, LambdaExpression outerKeySelector, LambdaExpression innerKeySelector, LambdaExpression resultSelector) => null;
#if NET11_0_OR_GREATER
    protected override ShapedQueryExpression? TranslateFullJoin(ShapedQueryExpression outer, ShapedQueryExpression inner, LambdaExpression outerKeySelector, LambdaExpression innerKeySelector, LambdaExpression resultSelector) => null;
#endif
    /// <summary>
    /// <c>context.Accounts.Where(...).SelectMany(a =&gt; a.Contacts)</c>: the children whose parent matches,
    /// <c>SELECT ... FROM Contact WHERE AccountId IN (SELECT Id FROM Account WHERE ...)</c>.
    /// </summary>
    protected override ShapedQueryExpression? TranslateSelectMany(ShapedQueryExpression source, LambdaExpression collectionSelector, LambdaExpression resultSelector)
    {
        if (!TryGetComposable(source, out var parent))
        {
            return null;
        }

        var collection = ReplacingExpressionVisitor.Replace(collectionSelector.Parameters[0], source.ShaperExpression, collectionSelector.Body);
        if (TranslateSubquery(collection) is not { QueryExpression: SoqlExpression child } children || child.Correlation is not var (outer, inner))
        {
            return null;
        }

        // As Salesforce takes a semi-join: on another object, its Id field, not nested, at most two per query.
        string? refused = parent switch
        {
            // from a in Accounts from c in Contacts.Where(c => c.AccountId == a.Id).Select(c => new { c.LastName, a.Name }):
            // the rows are the children, so the parent's fields can't be read.
            _ when ReadsRowsOf(children.ShaperExpression, source)
                => "the rows are the children only, so the children's projection can't use the parent's fields: query the child object and "
                   + "reach the parent through its navigation, e.g. context.Contacts.Select(c => new { c.LastName, c.Account!.Name })",
            { IsSearch: true } => "a Search() query can't be the parent: search the child object, or select the parents' Ids first",
            _ when string.Equals(parent.ObjectName, child.ObjectName, StringComparison.OrdinalIgnoreCase)
                => $"SOQL's semi-joins can't select from the same object ({child.ObjectName}): query the children by their parent's fields instead",
            _ when outer.Name.Contains('.') => "the collection must be the queried object's own child relationship, not a parent's",
            _ when parent.Predicate != null && SemiJoins(parent.Predicate) > 0
                => "the parents' filter already has a semi-join (Any, Contains over a subquery), and SOQL doesn't nest them",
            _ when child.Predicate != null && SemiJoins(child.Predicate) >= 2 => "the children's filter already has two semi-joins, SOQL's limit",
            { Orderings.Count: > 0 } => "the parents' order can't apply to the children: order after the SelectMany, e.g. OrderBy(c => c.Account!.Name)",
            _ => null
        };
        if (refused != null)
        {
            AddTranslationErrorDetails($"SelectMany over a child relationship becomes a semi-join (the children whose parent matches), but {refused}.");
            return null;
        }

        if (parent.HasLimitOrOffset || parent.IsAggregate || child.IsAggregate || child.IsCount || child.HasLimitOrOffset)
        {
            AddTranslationErrorDetails(
                "SelectMany over a child relationship becomes a semi-join (the children whose parent matches), which SOQL can't page or aggregate "
                + "inside: move Take/Skip and aggregates after the SelectMany.");
            return null;
        }

        // The parents' Ids: Id IN (SELECT Id FROM Account WHERE ...), with the query's user mode and Bulk API use.
        var parentIds = parent.AsInnerQuery().WithProjection([outer], []);
        var query = child.WithoutCorrelation().WithPredicate(new SoqlSemiJoin(inner, parentIds, Negated: false));
        query = parent.UserMode ? query.WithUserMode() : query;
        query = parent.UsesBulkApi ? query.WithBulkApi() : query;

        // The rows are the children (EF Core pairs them with their parent, then selects the child): the parent isn't
        // read, so using it fails, saying how to reach it.
        var parentUnavailable = Expression.Call(ParentUnavailableMethod.MakeGenericMethod(resultSelector.Parameters[0].Type));
        var shaper = new ReplacingExpressionVisitor(
                [resultSelector.Parameters[0], resultSelector.Parameters[1]], [parentUnavailable, children.ShaperExpression])
            .Visit(resultSelector.Body);
        return children.UpdateQueryExpression(query).UpdateShaperExpression(shaper);
    }

    protected override ShapedQueryExpression? TranslateSelectMany(ShapedQueryExpression source, LambdaExpression selector) => null;
    protected override ShapedQueryExpression? TranslateSkipWhile(ShapedQueryExpression source, LambdaExpression predicate) => null;
    protected override ShapedQueryExpression? TranslateTakeWhile(ShapedQueryExpression source, LambdaExpression predicate) => null;
    protected override ShapedQueryExpression? TranslateUnion(ShapedQueryExpression source1, ShapedQueryExpression source2)
        => NoSetOperations("Union");

    #endregion
}
