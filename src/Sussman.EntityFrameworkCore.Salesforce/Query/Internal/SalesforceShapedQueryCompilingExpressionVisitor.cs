using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Storage;
using Sussman.EntityFrameworkCore.Salesforce.Infrastructure.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Query.Expressions.Internal;

namespace Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

public partial class SalesforceShapedQueryCompilingExpressionVisitor(
    ShapedQueryCompilingExpressionVisitorDependencies dependencies,
    QueryCompilationContext queryCompilationContext)
    : ShapedQueryCompilingExpressionVisitor(dependencies, queryCompilationContext)
{
    private bool IsTracking => QueryCompilationContext.QueryTrackingBehavior == QueryTrackingBehavior.TrackAll;

    protected override Expression VisitExtension(Expression extensionExpression)
        => extensionExpression is SoqlBulkOperationExpression operation
            ? Expression.Call(
                QueryCompilationContext.IsAsync ? SalesforceBulkOperations.ExecuteAsyncMethod : SalesforceBulkOperations.ExecuteMethod,
                Expression.Convert(QueryCompilationContext.QueryContextParameter, typeof(SalesforceQueryContext)),
                Expression.Constant(operation))
            : base.VisitExtension(extensionExpression);

    protected override Expression VisitShapedQuery(ShapedQueryExpression shapedQueryExpression)
    {
        // A query compiled for one CompareTextOnClient setting doesn't run on a context with the other (see
        // SalesforceClientText.CheckComparison): the query cache's keys tell them apart, but a compiled query
        // (EF.CompileQuery) is compiled once per model, which the contexts share.
        var query = ShapeQuery(shapedQueryExpression);
        return Expression.Block(
            Expression.Call(
                SalesforceClientText.CheckComparisonMethod,
                QueryCompilationContext.QueryContextParameter,
                Expression.Constant(SalesforceOptionsExtension.ComparesTextOnClientOf(QueryCompilationContext.ContextOptions))),
            query);
    }

    private Expression ShapeQuery(ShapedQueryExpression shapedQueryExpression)
    {
        if (shapedQueryExpression.ShaperExpression is SoqlGroupingExpression)
        {
            throw new InvalidOperationException(
                "SOQL can't return groups of records. Follow GroupBy with a Select of the key and aggregates, e.g. "
                + ".GroupBy(o => o.StageName).Select(g => new { g.Key, Count = g.Count(), Total = g.Sum(o => o.Amount) }), "
                + "or call AsEnumerable() before GroupBy to group on the client.");
        }

        var (soql, shaper) = AddPolymorphicIncludes(
            (SoqlExpression)shapedQueryExpression.QueryExpression, shapedQueryExpression.ShaperExpression);
        // Rows filtered or sorted on the client by their children's aggregates: the conditions and keys read the value buffer
        // too, so the projection is pruned and merged for them with the shaper.
        var childAggregates = soql.ClientOperation is { Kind: SoqlClientOperationKind.ChildAggregates } aggregatesOperation ? aggregatesOperation : null;
        if (childAggregates != null)
        {
            shaper = Expression.Block([shaper, ..childAggregates.RowFilters, ..childAggregates.RowOrderings.Select(o => o.Key)]);
        }

        (soql, shaper) = Prune(soql, shaper);
        (soql, shaper) = MergeChildSubqueries(soql, shaper, SalesforceOptionsExtension.ComparesTextOnClientOf(QueryCompilationContext.ContextOptions));
        if (childAggregates != null)
        {
            var parts = ((BlockExpression)shaper).Expressions;
            shaper = parts[0];
            childAggregates = childAggregates with
            {
                RowFilters = parts.Skip(1).Take(childAggregates.RowFilters.Count).ToList(),
                RowOrderings = parts.Skip(1 + childAggregates.RowFilters.Count).Zip(childAggregates.RowOrderings, (key, o) => (key, o.Ascending)).ToList()
            };
            soql = soql.WithClientOperation(childAggregates);
        }
        // Conditions and orderings Salesforce rejects (IsSalesforceFilterable/IsSalesforceSortable(false)), however they got
        // into the final query: refused before anything is sent.
        var clientSort = OrderCoalescesOnClient(soql, shaper, SalesforceOptionsExtension.ComparesTextOnClientOf(QueryCompilationContext.ContextOptions));
        SoqlFieldCapabilities.Check(clientSort?.Soql ?? soql);
        clientSort ??= OrderSumsOnClient(soql, shaper);
        if (clientSort is var (sortedSoql, sortedShaper, _))
        {
            (soql, shaper) = (sortedSoql, sortedShaper);
        }

        var shaperLambda = CompileShaper(soql, shaper);

        var standAloneStateManager = QueryCompilationContext.QueryTrackingBehavior
                                     == QueryTrackingBehavior.NoTrackingWithIdentityResolution;

        var queryContext = Expression.Convert(QueryCompilationContext.QueryContextParameter, typeof(SalesforceQueryContext));
        var threadSafetyChecks = Dependencies.CoreSingletonOptions.AreThreadSafetyChecksEnabled;
        Expression rows = Expression.New(
            typeof(SalesforceQueryingEnumerable<>).MakeGenericType(shaperLambda.ReturnType).GetConstructors()[0],
            queryContext,
            Expression.Constant(soql),
            Expression.Constant(shaperLambda.Compile()),
            Expression.Constant(standAloneStateManager),
            Expression.Constant(threadSafetyChecks));

        if (clientSort is var (_, _, sort))
        {
            return Expression.New(
                typeof(SalesforceClientSortedEnumerable<>).MakeGenericType(shaperLambda.ReturnType.GetGenericArguments()[0]).GetConstructors()[0],
                rows, Expression.Constant(sort));
        }

        // Computed from the rows on the client (see SoqlExpression.ClientOperation).
        switch (soql.ClientOperation)
        {
            case { Kind: SoqlClientOperationKind.ChildAggregates } filtered:
                // The value buffers read, filtered and sorted, then shaped (so the rows filtered out aren't materialized nor tracked).
                var buffers = Expression.New(
                    typeof(SalesforceQueryingEnumerable<ValueBuffer>).GetConstructors()[0],
                    queryContext,
                    Expression.Constant(soql),
                    Expression.Constant((Func<QueryContext, ValueBuffer, ValueBuffer>)(static (_, valueBuffer) => valueBuffer)),
                    Expression.Constant(standAloneStateManager),
                    Expression.Constant(threadSafetyChecks));
                // The page taken after them: each count or index read from the execution's parameters.
                var paging = filtered.RowsPaging
                    .Select(p => new SalesforceClientPage(
                        p.Method,
                        Expression.Lambda<Func<QueryContext, int>>(
                            new ParameterReader(QueryCompilationContext.QueryContextParameter).Visit(
                                p.Count.Type == typeof(int) ? p.Count : Expression.Convert(p.Count, typeof(int)))!,
                            QueryCompilationContext.QueryContextParameter).Compile()))
                    .ToArray();
                var childAggregateRowsType = typeof(SalesforceChildAggregateRowsEnumerable<>).MakeGenericType(shaperLambda.ReturnType);
                Expression childAggregateRows = Expression.New(
                    childAggregateRowsType.GetConstructors()[0],
                    queryContext,
                    buffers,
                    Expression.Constant(shaperLambda.Compile()),
                    Expression.Constant(filtered.RowFilters.Select(f => (Func<QueryContext, ValueBuffer, bool>)CompileShaper(soql, f).Compile()).ToArray()),
                    Expression.Constant(filtered.RowOrderings.Select(o => (Func<QueryContext, ValueBuffer, object?>)CompileShaper(soql, o.Key).Compile()).ToArray()),
                    Expression.Constant(filtered.RowOrderings.Select(o => o.Ascending).ToArray()),
                    Expression.Constant(paging),
                    Expression.Constant(filtered.RowsLast),
                    Expression.Constant(threadSafetyChecks));
                // A condition counted over the page's Ids by Salesforce (Take(10).Any(a => a.Industry == "Tech")).
                if (filtered.PageCount is { } pageCount)
                {
                    return Expression.New(
                        typeof(SalesforcePageCountEnumerable<,,>).MakeGenericType(childAggregateRowsType, shaperLambda.ReturnType, PageCountResultType(pageCount.Kind))
                            .GetConstructors()[0],
                        queryContext, childAggregateRows, Expression.Constant(pageCount), Expression.Constant(threadSafetyChecks));
                }

                // Counted or aggregated after them (Count(), Any(), Sum(a => a.AnnualRevenue)).
                return filtered.RowsResult is { } fromRows
                    ? ComputeFromRows(queryContext, childAggregateRows, childAggregateRowsType, shaperLambda.ReturnType, fromRows)
                    : childAggregateRows;

            case { Kind: SoqlClientOperationKind.Groups } groupsOperation:
                var keyAndElement = shaperLambda.ReturnType.GetGenericArguments();
                var groups = Expression.New(
                    typeof(SalesforceGroupingEnumerable<,>).MakeGenericType(keyAndElement).GetConstructors()[0],
                    rows);
                if (groupsOperation.GroupsResult is not { } result)
                {
                    return groups;
                }

                // What's computed from the groups: (queryContext, groups) => result, reading the execution's parameters.
                var resultElement = SalesforceClientGroups.ElementType(result.ReturnType);
                var compute = Expression.Lambda(
                    typeof(Func<,,>).MakeGenericType(typeof(QueryContext), result.Parameters[0].Type, typeof(IEnumerable<>).MakeGenericType(resultElement)),
                    new ParameterReader(QueryCompilationContext.QueryContextParameter).Visit(result.Body)!,
                    QueryCompilationContext.QueryContextParameter,
                    result.Parameters[0]);
                return Expression.New(
                    typeof(SalesforceClientGroupsEnumerable<,,>).MakeGenericType([..keyAndElement, resultElement]).GetConstructors()[0],
                    queryContext, groups, Expression.Constant(compute.Compile()));

            case { Kind: SoqlClientOperationKind.DefaultIfEmpty, DefaultRow: var defaultRow } defaultIfEmpty:
                // The default row, or (after a Select of the row's fields) the shaper over a row of nulls.
                var defaultLambda = defaultRow == null
                    ? shaperLambda
                    : CompileShaper(soql, defaultRow.Type == shaperLambda.ReturnType ? defaultRow : Expression.Convert(defaultRow, shaperLambda.ReturnType));
                var defaultValues = defaultRow == null ? new ValueBuffer(new object?[soql.Projection.Count]) : ValueBuffer.Empty;
                // After a Where: whether the query has rows, read when none match and the condition holds for the default row.
                var exists = defaultIfEmpty.ExistsQuery == null
                    ? (Expression)Expression.Constant(null, typeof(SalesforceQueryingEnumerable<bool>))
                    : Expression.New(
                        typeof(SalesforceQueryingEnumerable<bool>).GetConstructors()[0],
                        queryContext,
                        Expression.Constant(defaultIfEmpty.ExistsQuery),
                        Expression.Constant((Func<QueryContext, ValueBuffer, bool>)(static (_, _) => true)),
                        Expression.Constant(false),
                        Expression.Constant(threadSafetyChecks));
                Expression withDefault = Expression.New(
                    typeof(SalesforceDefaultIfEmptyEnumerable<>).MakeGenericType(shaperLambda.ReturnType).GetConstructors()[0],
                    queryContext, rows, Expression.Constant(defaultLambda.Compile()), Expression.Constant(defaultValues),
                    Expression.Constant(defaultIfEmpty.Condition, typeof(SoqlNode)), exists);
                return defaultIfEmpty.RowsResult is { } computed
                    ? ComputeFromRows(queryContext, withDefault, typeof(SalesforceDefaultIfEmptyEnumerable<>).MakeGenericType(shaperLambda.ReturnType), shaperLambda.ReturnType, computed)
                    : withDefault;

            // Filtered, sorted and paged as the groups are read (SalesforceQueryingEnumerable, SoqlConditionalAggregates).
            case { Kind: SoqlClientOperationKind.ConditionalGroups }:
                return rows;

            case { Kind: SoqlClientOperationKind.Aggregate, RowsResult: { } rowsResult }:
                return ComputeFromRows(queryContext, rows, rows.Type, shaperLambda.ReturnType, rowsResult);

            case { } operation:
                return Expression.New(
                    typeof(SalesforcePageCountEnumerable<,,>).MakeGenericType(rows.Type, shaperLambda.ReturnType, PageCountResultType(operation.Kind)).GetConstructors()[0],
                    queryContext, rows, Expression.Constant(operation), Expression.Constant(threadSafetyChecks));

            default:
                return rows;
        }
    }

    private static Type PageCountResultType(SoqlClientOperationKind kind)
        => kind switch
        {
            SoqlClientOperationKind.Count => typeof(int),
            SoqlClientOperationKind.LongCount => typeof(long),
            _ => typeof(bool)
        };

    /// <summary>What's computed from the rows on the client (see <see cref="SoqlClientOperation.RowsResult"/>).</summary>
    private Expression ComputeFromRows(Expression queryContext, Expression rows, Type rowsType, Type rowType, LambdaExpression rowsResult)
    {
        // (queryContext, rows) => new[] { rows.Max() }, reading the execution's parameters.
        var element = SalesforceClientGroups.ElementType(rowsResult.ReturnType);
        var compute = Expression.Lambda(
            typeof(Func<,,>).MakeGenericType(typeof(QueryContext), rowsResult.Parameters[0].Type, typeof(IEnumerable<>).MakeGenericType(element)),
            new ParameterReader(QueryCompilationContext.QueryContextParameter).Visit(rowsResult.Body)!,
            QueryCompilationContext.QueryContextParameter,
            rowsResult.Parameters[0]);
        return Expression.New(
            typeof(SalesforceClientRowsEnumerable<,,>).MakeGenericType(rowsType, rowType, element).GetConstructors()[0],
            queryContext, rows, Expression.Constant(compute.Compile()));
    }

    /// <summary>Builds <c>(QueryContext, ValueBuffer) =&gt; result</c> for a query's (or child subquery's) rows.</summary>
    private LambdaExpression CompileShaper(SoqlExpression soql, Expression shaper)
    {
        var valueBuffer = Expression.Parameter(typeof(ValueBuffer), "valueBuffer");

        shaper = new BindingReplacer(valueBuffer).Visit(shaper)!;

        // Generates EF Core's standard materialization code, including change tracking and identity resolution.
        shaper = InjectStructuralTypeMaterializers(shaper);

        // Record type hierarchies: EF Core reads each property at its index, but sibling types share indexes, so the
        // rows hold every type's fields in another order (see SalesforceRecordTypes.Layout).
        shaper = new HierarchyReadRemapper(soql).Visit(shaper)!;

        // The rows hold the fields' provider values: EF Core's reads of them cast to the property's type, without its
        // value converter (HasConversion<string>() of an enum, a typed Id).
        shaper = new ConvertedReadRewriter().Visit(shaper)!;

        // Includes are processed after materializers are injected: EF Core rejects constants such as navigations
        // and compiled child shapers in the expression it materializes.
        shaper = new IncludeProcessor(this, valueBuffer).Visit(shaper)!;

        // Query parameters evaluated on the client (Select(a => new { a.Name, flag })) read that execution's values.
        shaper = new ParameterReader(QueryCompilationContext.QueryContextParameter).Visit(shaper)!;

        return Expression.Lambda(shaper, QueryCompilationContext.QueryContextParameter, valueBuffer);
    }

    /// <summary>
    /// Groups ordered first by a <c>Sum</c> (<c>OrderBy(g =&gt; g.Sum(o =&gt; o.Amount)).ThenBy(g =&gt; g.Key)</c>), not
    /// paged: Salesforce's <c>SUM</c> of a group whose values are all null is null, which sorts first (last descending),
    /// where LINQ's is 0, between the negative and positive sums and ordered by the following orderings among the sums of
    /// 0. So the groups are ordered on the client by those sums, read as LINQ reads them, over the rows read in the
    /// following orderings (sent as SOQL's <c>ORDER BY</c>, with Salesforce's collation), as LINQ's stable sort keeps them.
    /// A page of groups (<c>Skip</c>/<c>Take</c>/<c>First</c>) is taken by Salesforce, so its ordering is sent as written.
    /// Returns the query without those orderings and a shaper of <see cref="SalesforceSortedRow{T}"/>, or null.
    /// </summary>
    private static (SoqlExpression Soql, Expression Shaper, SoqlClientSort Sort)? OrderSumsOnClient(SoqlExpression soql, Expression shaper)
    {
        if (soql is not { ClientOperation: null, IsRaw: false, IsCount: false, IsSearch: false, Limit: null, Offset: null, ClientRowLimit: null, GroupByModifier: null }
            || soql.GroupBy.Count == 0)
        {
            return null;
        }

        var sums = soql.Orderings.TakeWhile(o => o.Field is { IsAggregate: true, Function: "SUM" }).ToList();
        if (sums.Count == 0)
        {
            return null;
        }

        var projection = soql.Projection.ToList();
        var keys = new List<Expression>();
        foreach (var ordering in sums)
        {
            var index = projection.FindIndex(f => f.IsAggregate && string.Equals(f.Expression, ordering.Field.Expression, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                // Not selected (OrderBy(g => g.Sum(...)).Select(g => g.Key)): selected to be read.
                var alias = Enumerable.Range(0, int.MaxValue).Select(i => "s" + i)
                    .First(a => projection.All(f => !string.Equals(f.Alias, a, StringComparison.OrdinalIgnoreCase)));
                index = projection.Count;
                projection.Add(ordering.Field with { Alias = alias, IsOptional = true });
            }

            // A null SUM is LINQ's 0.
            var type = Nullable.GetUnderlyingType(projection[index].ProviderClrType) ?? projection[index].ProviderClrType;
            var read = Expression.Call(
                SalesforceShaperMethods.ReadValueMethod.MakeGenericMethod(typeof(Nullable<>).MakeGenericType(type)),
                SalesforceQueryableMethodTranslatingExpressionVisitor.Binding(soql, 0),
                Expression.Constant(index));
            keys.Add(Expression.Convert(Expression.Coalesce(read, Expression.Default(type)), typeof(object)));
        }

        var sorted = soql.WithProjection(projection, soql.Blocks).WithOrderings(soql.Orderings.Skip(sums.Count).ToList());
        var row = Expression.New(
            typeof(SalesforceSortedRow<>).MakeGenericType(shaper.Type).GetConstructors()[0],
            Expression.NewArrayInit(typeof(object), keys),
            shaper);
        return (sorted, row, SoqlClientSort.OfSums(sums.Select(o => o.IsAscending)));
    }

    /// <summary>
    /// Rows ordered by a <c>field ?? fallback</c> whose fallback may sort anywhere among the field's values
    /// (<see cref="SoqlOrdering.Fallback"/>, <c>OrderBy(a =&gt; a.AnnualRevenue ?? 0)</c>), not paged (Skip, Take, First,
    /// Last and ElementAt are refused after it): sorted on the client (see <see cref="SoqlClientSort"/>), by the values of
    /// the orderings through the last such one, read from the rows (selected when the query doesn't select them), over the
    /// rows read in the other orderings (sent as SOQL's <c>ORDER BY</c>). Returns the query without the client orderings
    /// and a shaper of <see cref="SalesforceSortedRow{T}"/>, or null. A query that can't be sorted so (counted, grouped)
    /// keeps them, and the SOQL generator refuses it.
    /// </summary>
    private static (SoqlExpression Soql, Expression Shaper, SoqlClientSort Sort)? OrderCoalescesOnClient(SoqlExpression soql, Expression shaper, bool compareText)
    {
        if (soql.Orderings.All(o => o.Fallback == null)
            || !SoqlClientSort.SortsOnClient(soql)
            || SoqlClientSort.Blocker(soql.Orderings, compareText) != null)
        {
            return null;
        }

        var last = soql.Orderings.ToList().FindLastIndex(o => o.Fallback != null);
        var projection = soql.Projection.ToList();
        var keys = new List<Expression>();
        foreach (var ordering in soql.Orderings.Take(last + 1))
        {
            var index = SoqlClientFilter.IndexOf(projection, ordering.Field);
            if (index < 0)
            {
                // Not selected (OrderBy(a => a.AnnualRevenue ?? 0).Select(a => a.Name)): selected to be read.
                index = projection.Count;
                projection.Add(ordering.Field);
            }

            var type = ordering.Field.ProviderClrType;
            var nullable = type.IsValueType && Nullable.GetUnderlyingType(type) == null ? typeof(Nullable<>).MakeGenericType(type) : type;
            Expression read = Expression.Call(
                SalesforceShaperMethods.ReadValueMethod.MakeGenericMethod(nullable),
                SalesforceQueryableMethodTranslatingExpressionVisitor.Binding(soql, 0),
                Expression.Constant(index));
            if (ordering.Fallback is { } fallback)
            {
                // field ?? fallback in the ??'s own type, the fallback's (the field read converted to it, as a cast of the field,
                // (decimal?)a.NumberOfEmployees ?? 2.5m, reads it: the translator strips the cast), the fallback read when the
                // query runs (a query parameter's value). A nullable fallback (a variable that's null) leaves the key nullable.
                var keyType = fallback.Type.IsValueType && Nullable.GetUnderlyingType(fallback.Type) == null
                    ? typeof(Nullable<>).MakeGenericType(fallback.Type)
                    : fallback.Type;
                if (read.Type != keyType)
                {
                    read = Expression.Convert(read, keyType);
                }

                read = Expression.Coalesce(read, fallback);
            }

            keys.Add(Expression.Convert(read, typeof(object)));
        }

        var sorted = soql.WithProjection(projection, soql.Blocks).WithOrderings(soql.Orderings.Where(o => o.Fallback == null).ToList());
        var row = Expression.New(
            typeof(SalesforceSortedRow<>).MakeGenericType(shaper.Type).GetConstructors()[0],
            Expression.NewArrayInit(typeof(object), keys),
            shaper);
        return (sorted, row, SoqlClientSort.Create(soql.Orderings, compareText));
    }

    /// <summary>
    /// Removes projection items the shaper doesn't use (e.g. the other fields when selecting a single member, or a
    /// parent joined only for filtering), and renumbers the shaper's references.
    /// </summary>
    private static (SoqlExpression, Expression) Prune(SoqlExpression soql, Expression shaper)
    {
        // A FromSoql query's text is fixed, so its projection is too.
        if (soql.IsCount || soql.IsAggregate || soql.IsRaw)
        {
            return (soql, shaper);
        }

        // Child subqueries select only what their own shapers use (e.g. one field for a.Opportunities.Sum(o => o.Amount)).
        var projection = soql.Projection.ToList();
        shaper = new ChildCollectionVisitor(collection =>
        {
            var (child, childShaper) = Prune(collection.ChildQuery, collection.ChildShaper);
            projection[collection.ColumnIndex] = projection[collection.ColumnIndex] with { Subquery = child };
            return collection.Update(collection.ColumnIndex, childShaper, child);
        }).Visit(shaper)!;
        soql = soql.WithProjection(projection, soql.Blocks);

        var collector = new UsageCollector(soql);
        collector.Visit(shaper);

        var used = collector.Used;



        // The record type check (Account.RecordType.DeveloperName) of a parent mapped to a record type, when it's read.
        var checkedPaths = used.Select(i => soql.Projection[i]).Where(f => f.RecordTypes != null).Select(f => f.RecordTypePath).ToHashSet();
        for (var i = 0; i < soql.Projection.Count; i++)
        {
            if (soql.Projection[i] is { RecordTypes: null, RecordTypePath: { } path } && checkedPaths.Contains(path))
            {
                used.Add(i);
            }
        }

        if (used.Count == soql.Projection.Count)
        {
            return (soql, shaper);
        }

        var map = new Dictionary<int, int>();
        foreach (var index in used)
        {
            map[index] = map.Count;
        }

        var pruned = soql.WithProjection(
            used.Select(i => soql.Projection[i]).ToList(),
            soql.Blocks.Where(b => collector.UsedBlocks.Contains(b.Offset)).Select(b => b with { Offset = map[b.Offset] }).ToList());

        return (pruned, new UsageRemapper(pruned, map).Visit(shaper)!);
    }

    /// <summary>
    /// SOQL follows a child relationship once per query ("Cannot follow the same aggregate relationship twice"), so
    /// subqueries of the same relationship (<c>c.Orders.Select(...).ToList()</c> and <c>c.Orders.Count()</c>, or an
    /// <c>Include</c> and a projection of the children) are merged into one when they select the same rows: its fields
    /// are theirs, one after the other, and each shaper reads its own. Subqueries of it that filter or order the children
    /// differently are merged when each read can take its rows from the merged ones (see <see cref="MergedRows"/>), and
    /// refused otherwise. Then the same within each child subquery, whose fields may now include two subqueries of a
    /// grandchild relationship.
    /// </summary>
    private static (SoqlExpression, Expression) MergeChildSubqueries(SoqlExpression soql, Expression shaper, bool compareText)
    {
        (soql, shaper) = MergeOwnChildSubqueries(soql, shaper, compareText);

        // The children's own subqueries, for each column together: after a merge, several shapers read one.
        var byColumn = new Dictionary<int, List<SoqlCollectionShaperExpression>>();
        new ChildCollectionVisitor(collection =>
        {
            if (!byColumn.TryGetValue(collection.ColumnIndex, out var collections))
            {
                byColumn[collection.ColumnIndex] = collections = [];
            }

            collections.Add(collection);
            return collection;
        }).Visit(shaper);

        var projection = soql.Projection.ToList();
        var replacements = new Dictionary<SoqlCollectionShaperExpression, SoqlCollectionShaperExpression>(ReferenceEqualityComparer.Instance);
        foreach (var (column, collections) in byColumn)
        {
            var shapers = collections.Count == 1 ? collections[0].ChildShaper : Expression.Block(collections.Select(c => c.ChildShaper));
            var (child, merged) = MergeChildSubqueries(projection[column].Subquery!, shapers, compareText);

            // The fields the reads sort by on the client (a read ordered by a ??, see SoqlClientOrdering.OfCoalesces), when the
            // subquery doesn't select them (OrderBy(c => c.Birthdate ?? cutoff).Select(c => c.LastName)): read as optional,
            // never materialized.
            foreach (var field in collections.Where(c => c.ClientOrdering != null).SelectMany(c => c.ClientOrdering!.Fields))
            {
                if (SoqlClientFilter.IndexOf(child.Projection, field) < 0)
                {
                    child = child.WithProjection([..child.Projection, field with { Alias = null, IsOptional = true }], child.Blocks);
                }
            }

            projection[column] = projection[column] with { Subquery = child };
            for (var i = 0; i < collections.Count; i++)
            {
                var collection = collections[i];
                replacements[collection] = collection.Update(
                    column, collections.Count == 1 ? merged : ((BlockExpression)merged).Expressions[i], child);
            }
        }

        return (soql.WithProjection(projection, soql.Blocks), new ChildCollectionVisitor(c => replacements[c]).Visit(shaper)!);
    }

    /// <summary>Merges the query's own subqueries of the same relationship (not those inside them).</summary>
    private static (SoqlExpression, Expression) MergeOwnChildSubqueries(SoqlExpression soql, Expression shaper, bool compareText)
    {
        var projection = soql.Projection.ToList();
        var duplicates = projection
            .Select((field, index) => (Field: field, Index: index))
            .Where(c => c.Field.Subquery != null)
            .GroupBy(c => c.Field.Name, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .ToList();
        if (duplicates.Count == 0)
        {
            return (soql, shaper);
        }

        // Each merged column: the column its shaper reads, where its fields start in the merged subquery, and how its
        // read takes its rows from the merged ones.
        var merged = new Dictionary<int, (int Column, int Shift, MergedRead Read)>();
        var generator = new SalesforceQuerySqlGenerator();
        foreach (var group in duplicates)
        {
            var (first, column) = group.First();
            var subquery = first.Subquery!;
            var rows = MergedRows(generator, soql, first.Name, group.Select(g => g.Field.Subquery!).ToList(), compareText);
            merged[column] = (column, 0, rows.Reads[0]);
            foreach (var ((other, index), read) in group.Skip(1).Zip(rows.Reads.Skip(1)))
            {
                var shift = subquery.Projection.Count;
                subquery = subquery.WithProjection(
                    [..subquery.Projection, ..other.Subquery!.Projection],
                    [..subquery.Blocks, ..other.Subquery.Blocks.Select(b => b with { Offset = b.Offset + shift })]);
                merged[index] = (column, shift, read);
            }

            // The fields the reads filter and sort by on the client, after theirs. Read as optional: they're never materialized, so a
            // null in a field mapped to a non-nullable type is only a value the filter compares.
            foreach (var field in rows.Reads.Where(r => r.Filter != null).SelectMany(r => SoqlClientFilter.Fields(r.Filter!.Condition))
                         .Concat(rows.Reads.Where(r => r.Ordering != null).SelectMany(r => r.Ordering!.Fields)))
            {
                if (SoqlClientFilter.IndexOf(subquery.Projection, field) < 0)
                {
                    subquery = subquery.WithProjection([..subquery.Projection, field with { Alias = null, IsOptional = true }], subquery.Blocks);
                }
            }

            projection[column] = first with
            {
                Subquery = subquery.ReplacePredicate(rows.Predicate).WithOrderings(rows.Orderings).WithLimit(rows.Limit)
            };
        }

        shaper = new ChildCollectionVisitor(collection =>
        {
            if (!merged.TryGetValue(collection.ColumnIndex, out var target))
            {
                return collection;
            }

            var child = projection[target.Column].Subquery!;
            var childShaper = target.Shift == 0
                ? collection.ChildShaper
                : new UsageRemapper(child, Enumerable.Range(0, collection.ChildQuery.Projection.Count).ToDictionary(i => i, i => i + target.Shift))
                    .Visit(collection.ChildShaper)!;
            return collection.Update(target.Column, childShaper, child).WithMergedRows(target.Read.Filter, target.Read.IsReversed, target.Read.Ordering);
        }).Visit(shaper)!;

        // The other columns of each relationship are dropped, and the shaper's references renumbered.
        var kept = Enumerable.Range(0, projection.Count).Where(i => !merged.TryGetValue(i, out var t) || t.Column == i).ToList();
        var map = kept.Select((old, i) => (old, i)).ToDictionary(p => p.old, p => p.i);
        var result = soql.WithProjection(
            kept.Select(i => projection[i]).ToList(),
            soql.Blocks.Select(b => b with { Offset = map[b.Offset] }).ToList());
        return (result, new UsageRemapper(result, map).Visit(shaper)!);
    }

    /// <summary>How a read of a merged subquery takes its rows: filtered again on the client, sorted there, or from the last.</summary>
    private sealed record MergedRead(SoqlClientFilter? Filter, bool IsReversed, SoqlClientOrdering? Ordering = null);

    /// <summary>
    /// The rows that serve every read of a relationship, and how each read takes its own from them.
    /// <list type="bullet">
    /// <item>Filter: the reads' filter when they have the same; otherwise every child (when a read has no filter) or those
    /// any filter has (the filters ORed), each read filtering the rows again on the client. That's only when the client
    /// evaluates each filter as Salesforce does (<see cref="SoqlClientFilter.CanEvaluate"/>), so
    /// <c>a.Contacts.Count()</c> and <c>a.Contacts.Count(c =&gt; c.Birthdate &gt; date)</c> are one subquery, and
    /// <c>a.Contacts.Count(c =&gt; c.LastName == "Smith")</c> with either is refused, unless text is compared on the client
    /// (<c>CompareTextOnClient</c>).</item>
    /// <item>Order: the order of the first that orders the children (the others take them in any); a read in the opposite
    /// order takes the rows from the last (<c>OrderBy(c =&gt; c.LastName).FirstOrDefault()</c> and <c>LastOrDefault()</c>).
    /// Nulls sort first ascending (Salesforce's default) and last descending (sent with NULLS LAST), so the reversed rows
    /// are in the opposite order. A read in another order sorts the rows on the client, when it sorts them as Salesforce
    /// does (<see cref="SoqlClientOrdering.Blocker"/>: whole numbers, dates and date/times, and text with
    /// <c>CompareTextOnClient</c>).</item>
    /// <item>LIMIT: the most rows any read reads, or all when one reads all, filters or sorts the rows on the client or
    /// takes them from the last. Each read applies its own Skip/Take on the client, after its filter (see
    /// <see cref="SoqlCollectionShaperExpression"/>).</item>
    /// </list>
    /// Reads that filter or order otherwise are refused.
    /// </summary>
    private static (SoqlNode? Predicate, IReadOnlyList<SoqlOrdering> Orderings, Expression? Limit, IReadOnlyList<MergedRead> Reads) MergedRows(
        SalesforceQuerySqlGenerator generator, SoqlExpression soql, string relationship, List<SoqlExpression> subqueries, bool compareText)
    {
        string Filter(SoqlExpression subquery) => generator.Generate(subquery.WithProjection([], []).WithOrderings([]).WithLimit(null));
        string Order(SoqlExpression subquery) => generator.Generate(subquery.ReplacePredicate(null).WithProjection([], []).WithLimit(null));

        // The filter.
        var filters = subqueries.Select(Filter).ToList();
        var distinctFilters = filters.Distinct().ToList();
        var predicate = subqueries[0].Predicate;
        var clientFilters = new SoqlClientFilter?[subqueries.Count];
        if (distinctFilters.Count > 1)
        {
            // The read whose filter the client can't evaluate, compared with another filter in the message.
            var blocked = subqueries.FindIndex(q => q.Predicate != null && !SoqlClientFilter.CanEvaluate(q.Predicate, compareText));
            if (blocked >= 0)
            {
                var blocker = SoqlClientFilter.Blocker(subqueries[blocked].Predicate!, compareText)!;
                var condition = generator.Generate(subqueries[blocked].ReplacePredicate(blocker).WithProjection([], []).WithOrderings([]).WithLimit(null));
                throw Refused(filters[blocked], distinctFilters.First(f => f != filters[blocked]), filters: true,
                    condition[(condition.IndexOf(" WHERE ", StringComparison.Ordinal) + " WHERE ".Length)..]);
            }

            predicate = subqueries.Any(q => q.Predicate == null)
                ? null
                : distinctFilters.Select(f => subqueries[filters.IndexOf(f)].Predicate!).Aggregate((a, b) => new SoqlBinary("OR", a, b));
            for (var i = 0; i < subqueries.Count; i++)
            {
                clientFilters[i] = subqueries[i].Predicate is { } own ? new SoqlClientFilter(own, compareText) : null;
            }
        }

        // The order.
        var ordered = subqueries.Where(q => q.Orderings.Count > 0).ToList();
        var reversed = new bool[subqueries.Count];
        var clientOrderings = new SoqlClientOrdering?[subqueries.Count];
        if (ordered.Count > 0)
        {
            var order = Order(ordered[0]);
            for (var i = 0; i < subqueries.Count; i++)
            {
                var subquery = subqueries[i];
                if (subquery.Orderings.Count == 0)
                {
                    continue;
                }

                // A read ordered by a ?? sorts its rows on the client (see SoqlClientOrdering.OfCoalesces): over the rows in its
                // own order, or every ordering when they're in another (not reversed: its client orderings aren't SOQL's).
                var coalesce = subquery.Orderings.Any(o => o.SortedOnClient);
                if (Order(subquery) is var own && own == order)
                {
                    if (coalesce)
                    {
                        clientOrderings[i] = SoqlClientOrdering.OfCoalesces(subquery.Orderings, subquery, compareText, inOrder: true);
                    }

                    continue;
                }

                // The opposite order (First and Last of one order): the rows in the merged order, from the last.
                if (coalesce && Order(subquery.WithOrderings(subquery.Orderings.Select(o => o with { IsAscending = !o.IsAscending }).ToList())) == order)
                {
                    clientOrderings[i] = SoqlClientOrdering.OfCoalesces(ordered[0].Orderings, ordered[0], compareText, inOrder: true);
                    reversed[i] = true;
                    continue;
                }

                if (coalesce)
                {
                    clientOrderings[i] = SoqlClientOrdering.OfCoalesces(subquery.Orderings, subquery, compareText, inOrder: false)
                                         ?? throw Refused(order, own, filters: false, SoqlClientOrdering.FullBlocker(subquery.Orderings, compareText)!.Field.Name);
                    continue;
                }

                if (Order(subquery.WithOrderings(subquery.Orderings.Select(o => o with { IsAscending = !o.IsAscending }).ToList())) == order)
                {
                    reversed[i] = true;
                    continue;
                }

                // Another order: sorted on the client, as the subquery's ORDER BY would sort (nulls first ascending, and
                // last descending where it's sent with NULLS LAST).
                if (SoqlClientOrdering.Blocker(subquery.Orderings, compareText) is { } unsorted)
                {
                    throw Refused(order, own, filters: false, unsorted.Field.Name);
                }

                clientOrderings[i] = new SoqlClientOrdering(
                    subquery.Orderings.Select(o => (o, o.NullsHigh ? !o.IsAscending : o.IsAscending || !SoqlTranslator.MayBeNull(o.Field, subquery))).ToList(), compareText);
            }
        }

        // Last's read reverses the order: a read taking some children in no order (Take(n) without OrderBy) would take
        // them from the end, where SOQL would take the first ones of its own query. Refused rather than changed.
        if (subqueries.Any(q => q.IsOrderReversed) && subqueries.Any(q => q is { Orderings.Count: 0, Limit: not null }))
        {
            throw new InvalidOperationException(
                $"SOQL can follow the child relationship '{relationship}' of {soql.ObjectName} only once in a query, and this one reads "
                + "the last children of an order (Last) and some children in no order (Take without OrderBy). Select the children once "
                + "(e.g. into a list) and compute the other values from them on the client.");
        }

        Expression? limit = null;
        if (subqueries.All(q => q.Limit != null) && clientFilters.All(f => f == null) && clientOrderings.All(o => o == null) && !reversed.Any(r => r))
        {
            limit = subqueries[0].Limit;
            foreach (var next in subqueries.Skip(1).Select(q => q.Limit!))
            {
                limit = (limit, next) switch
                {
                    (ConstantExpression { Value: int x }, ConstantExpression { Value: int y }) => Expression.Constant(Math.Max(x, y)),
                    var (x, y) when ExpressionEqualityComparer.Instance.Equals(x, y) => x,
                    var (x, y) => Expression.Call(MathMax, AsInt(x!), AsInt(y))
                };
            }
        }

        return (predicate, ordered.Count > 0 ? ordered[0].Orderings : [], limit,
            subqueries.Select((_, i) => new MergedRead(clientFilters[i], reversed[i], clientOrderings[i])).ToList());

        InvalidOperationException Refused(string one, string other, bool filters, string? blocker = null)
        {
            // The text compares query parameters by name: their values are only known when the query runs.
            var sameButParameters = ParameterPlaceholder().Replace(one, ":p") == ParameterPlaceholder().Replace(other, ":p");
            return new InvalidOperationException(
                $"SOQL can follow the child relationship '{relationship}' of {soql.ObjectName} only once in a query, and "
                + "this one reads it twice with different filters or orderings. "
                + (sameButParameters
                    ? "They differ only in the variables they use, which are compared by name, not value: use one variable for both."
                    : "Select the children once (e.g. into a list) and compute the other values from them on the client.")
                + (filters
                    ? " (Reads with different filters are merged when each filter only checks for null or compares checkboxes, whole "
                      + "numbers, dates or date/times, which are evaluated again on the client as Salesforce does; not fractional numbers, "
                      + (!compareText
                          ? "text or picklists, which Salesforce compares ignoring case, by the org's collation: to compare text and picklists "
                            + "with =, !=, IN, LIKE and text ranges on the client as Salesforce does, turn on CompareTextOnClient() in UseSalesforce(..., o => "
                            + "o.CompareTextOnClient())"
                          : "nor ranges of picklists or Ids (text's ranges are compared as Salesforce orders text)")
                      + $". Here the condition {blocker} isn't.)"
                    : " (Reads in opposite orders are merged, and so are reads in other orders by the children's whole numbers, dates or "
                      + "date/times, which are sorted again on the client as Salesforce sorts them; not fractional numbers (a currency field sorts "
                      + "by converted amounts in multi-currency orgs), checkboxes, times, Ids, enum picklists or parents' fields, "
                      + (!compareText
                          ? "nor text or picklists, which Salesforce sorts by the org's collation: to sort text (and string picklists whose values "
                            + "the model lists) on the client as an en_US org does, turn on CompareTextOnClient() in UseSalesforce(..., o => "
                            + "o.CompareTextOnClient())"
                          : "nor string picklists whose values the model doesn't list")
                      + $". Here the ordering by {blocker} isn't.)"));
        }
    }

    private static readonly System.Reflection.MethodInfo MathMax = typeof(Math).GetMethod(nameof(Math.Max), [typeof(int), typeof(int)])!;

    private static Expression AsInt(Expression expression)
        => expression.Type == typeof(int) ? expression : Expression.Convert(expression, typeof(int));

    [System.Text.RegularExpressions.GeneratedRegex(@":[A-Za-z_]\w*")]
    private static partial System.Text.RegularExpressions.Regex ParameterPlaceholder();

    private sealed class ChildCollectionVisitor(Func<SoqlCollectionShaperExpression, Expression> replace) : ExpressionVisitor
    {
        protected override Expression VisitExtension(Expression node)
            => node is SoqlCollectionShaperExpression collection ? replace(collection) : base.VisitExtension(node);
    }

    private sealed class UsageCollector(SoqlExpression soql) : ExpressionVisitor
    {
        public SortedSet<int> Used { get; } = [];
        public HashSet<int> UsedBlocks { get; } = [];

        protected override Expression VisitExtension(Expression node)
        {
            switch (node)
            {
                case StructuralTypeShaperExpression { ValueBufferExpression: ProjectionBindingExpression { Index: { } offset } }
                    when soql.FindBlock(offset) is { } block:
                    UsedBlocks.Add(offset);
                    for (var i = 0; i < Metadata.Internal.SalesforceRecordTypes.Layout(block.EntityType).Count; i++)
                    {
                        Used.Add(offset + i);
                    }

                    return node;

                case SoqlCollectionShaperExpression collection:
                    Used.Add(collection.ColumnIndex);
                    return node;

                default:
                    return base.VisitExtension(node);
            }
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (IsRead(node, out var index))
            {
                Used.Add(index);
                return node;
            }

            return base.VisitMethodCall(node);
        }
    }

    private sealed class UsageRemapper(SoqlExpression pruned, Dictionary<int, int> map) : ExpressionVisitor
    {
        protected override Expression VisitExtension(Expression node)
            => node switch
            {
                StructuralTypeShaperExpression { ValueBufferExpression: ProjectionBindingExpression { Index: { } offset } } shaper
                    => shaper.Update(SalesforceQueryableMethodTranslatingExpressionVisitor.Binding(pruned, map[offset])),
                SoqlCollectionShaperExpression collection => collection.WithColumnIndex(map[collection.ColumnIndex]),
                _ => base.VisitExtension(node)
            };

        protected override Expression VisitMethodCall(MethodCallExpression node)
            => IsRead(node, out var index)
                ? node.Update(null, [SalesforceQueryableMethodTranslatingExpressionVisitor.Binding(pruned, 0), Expression.Constant(map[index])])
                : base.VisitMethodCall(node);
    }

    private static bool IsRead(MethodCallExpression node, out int index)
    {
        if (node.Method.IsGenericMethod
            && (node.Method.GetGenericMethodDefinition() == SalesforceShaperMethods.ReadValueMethod
                || node.Method.GetGenericMethodDefinition() == SalesforceShaperMethods.ReadRequiredAggregateMethod)
            && node.Arguments[0] is ProjectionBindingExpression
            && node.Arguments[1] is ConstantExpression { Value: int i })
        {
            index = i;
            return true;
        }

        index = -1;
        return false;
    }

    /// <summary>
    /// Turns includes and child collections into calls that materialize related entities and fix up navigations.
    /// </summary>
    /// <summary>
    /// <c>Include(t =&gt; t.What)</c> of a polymorphic lookup property (a query tag, see the preprocessor): selects each
    /// allowed parent type with TYPEOF, and wraps the queried entity so the property is filled from the matching one.
    /// </summary>
    private (SoqlExpression, Expression) AddPolymorphicIncludes(SoqlExpression soql, Expression shaper)
    {
        var root = soql.EntityType;
        var properties = Metadata.Internal.SalesforcePolymorphicProperty.For(root)
            .Where(p => QueryCompilationContext.Tags.Contains(SalesforceQueryTranslationPreprocessor.IncludeTag(root.ClrType, p.Property.Name)))
            .ToList();
        if (properties.Count == 0 || soql.IsCount || soql.IsAggregate || soql.IsRaw)
        {
            return (soql, shaper);
        }

        var parentsByProperty = new List<(Metadata.Internal.SalesforcePolymorphicProperty Property, List<Expression> Parents)>();
        foreach (var polymorphic in properties)
        {
            var foreignKey = root.FindProperty(polymorphic.ForeignKeyPropertyName)!.GetContainingForeignKeys().First();
            var path = foreignKey.GetSalesforceParentRelationshipName();
            var parents = new List<Expression>();
            foreach (var type in polymorphic.Types)
            {
                var parentType = root.Model.FindEntityType(type)!;
                soql = soql.AddJoin(parentType, path, optional: true, out var offset, parentType.GetSalesforceObjectName());
                parents.Add(new StructuralTypeShaperExpression(
                    parentType, SalesforceQueryableMethodTranslatingExpressionVisitor.Binding(soql, offset), nullable: true));
            }

            parentsByProperty.Add((polymorphic, parents));
        }

        return (soql, new RootEntityWrapper(root, parentsByProperty).Visit(shaper)!);
    }

    /// <summary>Wraps the queried entity's shaper (the block at offset 0) with the polymorphic includes.</summary>
    private sealed class RootEntityWrapper(
        IEntityType root,
        List<(Metadata.Internal.SalesforcePolymorphicProperty Property, List<Expression> Parents)> includes) : ExpressionVisitor
    {
        protected override Expression VisitExtension(Expression node)
        {
            if (node is StructuralTypeShaperExpression { ValueBufferExpression: ProjectionBindingExpression { Index: 0 } } shaper
                && shaper.StructuralType == root)
            {
                return includes.Aggregate<(Metadata.Internal.SalesforcePolymorphicProperty Property, List<Expression> Parents), Expression>(
                    shaper, (entity, include) => new SoqlPolymorphicIncludeExpression(entity, include.Property, include.Parents));
            }

            return base.VisitExtension(node);
        }
    }

    private sealed class IncludeProcessor(SalesforceShapedQueryCompilingExpressionVisitor compiler, ParameterExpression valueBuffer)
        : ExpressionVisitor
    {
        protected override Expression VisitExtension(Expression node)
        {
            switch (node)
            {
                case SoqlPolymorphicIncludeExpression polymorphic:
                {
                    var entity = Visit(polymorphic.Entity)!;
                    return Expression.Convert(
                        Expression.Call(
                            SalesforceShaperMethods.SetPolymorphicMethod,
                            Expression.Convert(entity, typeof(object)),
                            Expression.Constant(polymorphic.Lookup),
                            Expression.NewArrayInit(typeof(object), polymorphic.Parents.Select(p => Expression.Convert(Visit(p)!, typeof(object))))),
                        entity.Type);
                }

                case IncludeExpression include:
                {
                    var entity = Visit(include.EntityExpression)!;
                    var navigation = Expression.Constant(include.Navigation, typeof(INavigationBase));
                    var tracking = Expression.Constant(compiler.IsTracking);

                    if (include.NavigationExpression is SoqlCollectionShaperExpression collection)
                    {
                        var child = CompileChild(collection);
                        return Expression.Call(
                            SalesforceShaperMethods.IncludeCollectionMethod.MakeGenericMethod(entity.Type, collection.ElementType),
                            Microsoft.EntityFrameworkCore.Query.QueryCompilationContext.QueryContextParameter,
                            entity,
                            ReadRows(collection),
                            child,
                            navigation,
                            tracking);
                    }

                    var related = Visit(include.NavigationExpression)!;
                    return Expression.Call(
                        SalesforceShaperMethods.IncludeReferenceMethod.MakeGenericMethod(entity.Type, related.Type),
                        Microsoft.EntityFrameworkCore.Query.QueryCompilationContext.QueryContextParameter,
                        entity,
                        related,
                        navigation,
                        tracking);
                }

                case SoqlCollectionShaperExpression collection:
                {
                    Expression list = Expression.Call(
                        SalesforceShaperMethods.MaterializeCollectionMethod.MakeGenericMethod(collection.ElementType),
                        Microsoft.EntityFrameworkCore.Query.QueryCompilationContext.QueryContextParameter,
                        ReadRows(collection),
                        CompileChild(collection));
                    return list.Type == collection.Type ? list : Expression.Convert(list, collection.Type);
                }

                default:
                    return base.VisitExtension(node);
            }
        }

        private Expression ReadRows(SoqlCollectionShaperExpression collection)
        {
            Expression rows = Expression.Call(
                SalesforceShaperMethods.ReadValueMethod.MakeGenericMethod(typeof(IReadOnlyList<ValueBuffer>)),
                valueBuffer,
                Expression.Constant(collection.ColumnIndex));

            // A read of a subquery merged with others: its own filter, and its order (see MergedRows).
            if (collection.ClientFilter is { } filter)
            {
                rows = Expression.Call(
                    SalesforceShaperMethods.FilterRowsMethod,
                    rows,
                    Expression.Constant(filter.Bind(collection.ChildQuery.Projection)),
                    Expression.Property(Microsoft.EntityFrameworkCore.Query.QueryCompilationContext.QueryContextParameter, nameof(QueryContext.Parameters)));
            }

            if (collection.ClientOrdering is { } ordering)
            {
                rows = Expression.Call(
                    SalesforceShaperMethods.SortRowsMethod,
                    rows,
                    Expression.Constant(ordering.Bind(collection.ChildQuery.Projection)),
                    Expression.Property(Microsoft.EntityFrameworkCore.Query.QueryCompilationContext.QueryContextParameter, nameof(QueryContext.Parameters)));
            }

            if (collection.IsReversed)
            {
                rows = Expression.Call(SalesforceShaperMethods.ReverseRowsMethod, rows);
            }

            // Skip/Take of the children (or the element ElementAt reads), applied to the rows before they're materialized.
            return collection.ClientOffset == null && collection.ClientLimit == null
                ? rows
                : Expression.Call(
                    SalesforceShaperMethods.WindowMethod,
                    rows,
                    collection.ClientOffset is { } offset ? Expression.Convert(offset, typeof(int)) : Expression.Constant(0),
                    collection.ClientLimit is { } limit ? Expression.Convert(limit, typeof(int)) : Expression.Constant(int.MaxValue));
        }

        private ConstantExpression CompileChild(SoqlCollectionShaperExpression collection)
            => Expression.Constant(compiler.CompileShaper(collection.ChildQuery, collection.ChildShaper).Compile());
    }

    /// <summary>
    /// Points the materializer's reads of an entity in a record type hierarchy (<c>ValueBufferTryReadValue(buffer, index,
    /// property)</c>) at the property's position in the hierarchy's field layout.
    /// </summary>
    private sealed class HierarchyReadRemapper(SoqlExpression soql) : ExpressionVisitor
    {
        // EF Core reads through materializationContext.ValueBuffer, assigned from new MaterializationContext(buffer, ...).
        private readonly Dictionary<ParameterExpression, int> _contextOffsets = [];

        protected override Expression VisitBinary(BinaryExpression node)
        {
            if (node is { NodeType: ExpressionType.Assign, Left: ParameterExpression variable, Right: NewExpression { Arguments.Count: > 0 } created }
                && created.Type.Name == "MaterializationContext"
                && Offset(created.Arguments[0]) is { } offset)
            {
                _contextOffsets[variable] = offset;
            }

            return base.VisitBinary(node);
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node.Method.Name == "ValueBufferTryReadValue"
                && node.Arguments is [var buffer, ConstantExpression { Value: int index }, ConstantExpression { Value: IProperty property }]
                && Offset(buffer) is { } offset
                && soql.FindBlock(offset) is { } block
                && Metadata.Internal.SalesforceRecordTypes.IsInHierarchy(block.EntityType)
                && Metadata.Internal.SalesforceRecordTypes.Position(block.EntityType, property) is var position and >= 0
                && position != index)
            {
                return node.Update(node.Object, [buffer, Expression.Constant(position), node.Arguments[2]]);
            }

            return base.VisitMethodCall(node);
        }

        private int? Offset(Expression buffer)
            => buffer switch
            {
                ParameterExpression { Type: var type } when type == typeof(ValueBuffer) => 0,
                MethodCallExpression { Arguments: [_, ConstantExpression { Value: int offset }] } slice
                    when slice.Method == SalesforceShaperMethods.SliceMethod => offset,
                MemberExpression { Member.Name: "ValueBuffer", Expression: ParameterExpression context }
                    when _contextOffsets.TryGetValue(context, out var offset) => offset,
                MethodCallExpression { Method.Name: "get_ValueBuffer", Object: ParameterExpression context }
                    when _contextOffsets.TryGetValue(context, out var offset) => offset,
                _ => null
            };
    }

    /// <summary>
    /// Applies a property's value converter to the materializer's reads of it (<c>ValueBufferTryReadValue&lt;T&gt;(buffer,
    /// index, property)</c>): the rows hold the value Salesforce returned, of the converter's provider type (see
    /// <see cref="SoqlExpression.CreateField"/>), which EF Core would cast to the property's type.
    /// </summary>
    private sealed class ConvertedReadRewriter : ExpressionVisitor
    {
        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node is { Method: { Name: "ValueBufferTryReadValue", IsGenericMethod: true } method, Arguments: [_, _, ConstantExpression { Value: IProperty property }] }
                && property.GetTypeMapping().Converter is { } converter)
            {
                var providerType = converter.ProviderClrType.IsValueType && Nullable.GetUnderlyingType(converter.ProviderClrType) == null
                    ? typeof(Nullable<>).MakeGenericType(converter.ProviderClrType)
                    : converter.ProviderClrType;
                var providerRead = Expression.Call(method.GetGenericMethodDefinition().MakeGenericMethod(providerType), node.Arguments);

                // As a projection reads it (CreateRead): a null is null, the converter's when it converts nulls, or an error
                // naming the property when it's non-nullable (a parent's blank field; the rows' reader checks the others).
                var providerValue = Expression.Variable(providerType, "providerValue");
                return Expression.Block(
                    node.Type,
                    [providerValue],
                    Expression.Assign(providerValue, providerRead),
                    SalesforceShaperMethods.FromProvider(providerValue, converter, node.Type, property));
            }

            return base.VisitMethodCall(node);
        }
    }

    /// <summary>Replaces query parameters left in a shaper with reads of the executing query's parameter values.</summary>
    private sealed class ParameterReader(ParameterExpression queryContext) : ExpressionVisitor
    {
        protected override Expression VisitExtension(Expression node)
            => node is QueryParameterExpression parameter
                ? Expression.Convert(
                    Expression.Property(
                        Expression.Property(queryContext, nameof(QueryContext.Parameters)), "Item", Expression.Constant(parameter.Name)),
                    parameter.Type)
                : base.VisitExtension(node);
    }

    /// <summary>
    /// Replaces value-buffer references with the row's value buffer, sliced for entities that start at an offset.
    /// </summary>
    private sealed class BindingReplacer(ParameterExpression valueBuffer) : ExpressionVisitor
    {
        protected override Expression VisitExtension(Expression node)
            => node is ProjectionBindingExpression { Index: var offset }
                ? offset is null or 0
                    ? valueBuffer
                    : Expression.Call(SalesforceShaperMethods.SliceMethod, valueBuffer, Expression.Constant(offset.Value))
                : base.VisitExtension(node);
    }
}
