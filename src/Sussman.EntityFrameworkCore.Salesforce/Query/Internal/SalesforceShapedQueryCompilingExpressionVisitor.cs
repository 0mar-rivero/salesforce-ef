using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Storage;
using Sussman.EntityFrameworkCore.Salesforce.Query.Expressions;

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
        if (shapedQueryExpression.ShaperExpression is SoqlGroupingExpression)
        {
            throw new InvalidOperationException(
                "SOQL can't return groups of records. Follow GroupBy with a Select of the key and aggregates, e.g. "
                + ".GroupBy(o => o.StageName).Select(g => new { g.Key, Count = g.Count(), Total = g.Sum(o => o.Amount) }), "
                + "or call AsEnumerable() before GroupBy to group on the client.");
        }

        var (soql, shaper) = AddPolymorphicIncludes(
            (SoqlExpression)shapedQueryExpression.QueryExpression, shapedQueryExpression.ShaperExpression);
        (soql, shaper) = Prune(soql, shaper);
        (soql, shaper) = MergeChildSubqueries(soql, shaper);
        var shaperLambda = CompileShaper(soql, shaper);

        var standAloneStateManager = QueryCompilationContext.QueryTrackingBehavior
                                     == QueryTrackingBehavior.NoTrackingWithIdentityResolution;

        return Expression.New(
            typeof(SalesforceQueryingEnumerable<>).MakeGenericType(shaperLambda.ReturnType).GetConstructors()[0],
            Expression.Convert(QueryCompilationContext.QueryContextParameter, typeof(SalesforceQueryContext)),
            Expression.Constant(soql),
            Expression.Constant(shaperLambda.Compile()),
            Expression.Constant(standAloneStateManager),
            Expression.Constant(Dependencies.CoreSingletonOptions.AreThreadSafetyChecksEnabled));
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

        // Includes are processed after materializers are injected: EF Core rejects constants such as navigations
        // and compiled child shapers in the expression it materializes.
        shaper = new IncludeProcessor(this, valueBuffer).Visit(shaper)!;

        // Query parameters evaluated on the client (Select(a => new { a.Name, flag })) read that execution's values.
        shaper = new ParameterReader(QueryCompilationContext.QueryContextParameter).Visit(shaper)!;

        return Expression.Lambda(shaper, QueryCompilationContext.QueryContextParameter, valueBuffer);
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
    /// are theirs, one after the other, and each shaper reads its own. Subqueries of it that filter, order or limit the
    /// children differently can't be merged, and are refused. Then the same within each child subquery, whose fields
    /// may now include two subqueries of a grandchild relationship.
    /// </summary>
    private static (SoqlExpression, Expression) MergeChildSubqueries(SoqlExpression soql, Expression shaper)
    {
        (soql, shaper) = MergeOwnChildSubqueries(soql, shaper);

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
            var (child, merged) = MergeChildSubqueries(projection[column].Subquery!, shapers);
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
    private static (SoqlExpression, Expression) MergeOwnChildSubqueries(SoqlExpression soql, Expression shaper)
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

        // Each merged column: the column its shaper reads, and where its fields start in the merged subquery.
        var merged = new Dictionary<int, (int Column, int Shift)>();
        var generator = new SalesforceQuerySqlGenerator();
        foreach (var group in duplicates)
        {
            var (first, column) = group.First();
            var subquery = first.Subquery!;
            var rows = MergedRows(generator, soql, first.Name, group.Select(g => g.Field.Subquery!).ToList());
            merged[column] = (column, 0);
            foreach (var (other, index) in group.Skip(1))
            {
                var shift = subquery.Projection.Count;
                subquery = subquery.WithProjection(
                    [..subquery.Projection, ..other.Subquery!.Projection],
                    [..subquery.Blocks, ..other.Subquery.Blocks.Select(b => b with { Offset = b.Offset + shift })]);
                merged[index] = (column, shift);
            }

            projection[column] = first with { Subquery = subquery.WithOrderings(rows.Orderings).WithLimit(rows.Limit) };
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
            return collection.Update(target.Column, childShaper, child);
        }).Visit(shaper)!;

        // The other columns of each relationship are dropped, and the shaper's references renumbered.
        var kept = Enumerable.Range(0, projection.Count).Where(i => !merged.TryGetValue(i, out var t) || t.Column == i).ToList();
        var map = kept.Select((old, i) => (old, i)).ToDictionary(p => p.old, p => p.i);
        var result = soql.WithProjection(
            kept.Select(i => projection[i]).ToList(),
            soql.Blocks.Select(b => b with { Offset = map[b.Offset] }).ToList());
        return (result, new UsageRemapper(result, map).Visit(shaper)!);
    }

    /// <summary>
    /// The rows that serve every read of a relationship: the same filter, and the order of those that order the
    /// children (one order: the others take the children in any). The most rows any of them reads (LIMIT), or all when
    /// one reads all; each read applies its own Skip/Take on the client (see <see cref="SoqlCollectionShaperExpression"/>),
    /// so <c>c.Orders.OrderBy(o =&gt; o.OrderDate).FirstOrDefault()</c> and <c>c.Orders.Count()</c> are one subquery
    /// ordered by OrderDate. Reads that filter or order differently are refused.
    /// </summary>
    private static (IReadOnlyList<SoqlOrdering> Orderings, Expression? Limit) MergedRows(
        SalesforceQuerySqlGenerator generator, SoqlExpression soql, string relationship, List<SoqlExpression> subqueries)
    {
        string Filter(SoqlExpression subquery) => generator.Generate(subquery.WithProjection([], []).WithOrderings([]).WithLimit(null));
        string Order(SoqlExpression subquery) => generator.Generate(subquery.WithProjection([], []).WithLimit(null));

        var ordered = subqueries.Where(q => q.Orderings.Count > 0).ToList();
        var (one, other) = subqueries.Select(Filter).Distinct().Take(2).ToList() is [var a, var b]
            ? (a, b)
            : ordered.Select(Order).Distinct().Take(2).ToList() is [var c, var d]
                ? (c, d)
                : (null, null);
        if (one != null)
        {
            // The text compares query parameters by name: their values are only known when the query runs.
            var sameButParameters = ParameterPlaceholder().Replace(one, ":p") == ParameterPlaceholder().Replace(other!, ":p");
            throw new InvalidOperationException(
                $"SOQL can follow the child relationship '{relationship}' of {soql.ObjectName} only once in a query, and "
                + "this one reads it twice with different filters or orderings. "
                + (sameButParameters
                    ? "They differ only in the variables they use, which are compared by name, not value: use one variable for both."
                    : "Select the children once (e.g. into a list) and compute the other values from them on the client."));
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
        if (subqueries.All(q => q.Limit != null))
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

        return (ordered.Count > 0 ? ordered[0].Orderings : [], limit);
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
