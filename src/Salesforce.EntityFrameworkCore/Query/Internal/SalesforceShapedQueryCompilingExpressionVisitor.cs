using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Storage;
using Salesforce.EntityFrameworkCore.Query.Expressions;

namespace Salesforce.EntityFrameworkCore.Query.Internal;

public class SalesforceShapedQueryCompilingExpressionVisitor(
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

        var (soql, shaper) = Prune((SoqlExpression)shapedQueryExpression.QueryExpression, shapedQueryExpression.ShaperExpression);
        var shaperLambda = CompileShaper(soql, shaper);

        var standAloneStateManager = QueryCompilationContext.QueryTrackingBehavior
                                     == QueryTrackingBehavior.NoTrackingWithIdentityResolution;

        return Expression.New(
            typeof(SalesforceQueryingEnumerable<>).MakeGenericType(shaperLambda.ReturnType).GetConstructors()[0],
            Expression.Convert(QueryCompilationContext.QueryContextParameter, typeof(SalesforceQueryContext)),
            Expression.Constant(soql),
            Expression.Constant(shaperLambda.Compile()),
            Expression.Constant(standAloneStateManager));
    }

    /// <summary>Builds <c>(QueryContext, ValueBuffer) =&gt; result</c> for a query's (or child subquery's) rows.</summary>
    private LambdaExpression CompileShaper(SoqlExpression soql, Expression shaper)
    {
        var valueBuffer = Expression.Parameter(typeof(ValueBuffer), "valueBuffer");

        shaper = new BindingReplacer(valueBuffer).Visit(shaper)!;

        // Generates EF Core's standard materialization code, including change tracking and identity resolution.
        shaper = InjectStructuralTypeMaterializers(shaper);

        // Includes are processed after materializers are injected: EF Core rejects constants such as navigations
        // and compiled child shapers in the expression it materializes.
        shaper = new IncludeProcessor(this, valueBuffer).Visit(shaper)!;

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
            return new SoqlCollectionShaperExpression(
                collection.ColumnIndex, childShaper, child, collection.Navigation, collection.ElementType, collection.Type);
        }).Visit(shaper)!;
        soql = soql.WithProjection(projection, soql.Blocks);

        var collector = new UsageCollector(soql);
        collector.Visit(shaper);

        var used = collector.Used;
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
                    for (var i = 0; i < block.EntityType.GetFlattenedProperties().Count(); i++)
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
    private sealed class IncludeProcessor(SalesforceShapedQueryCompilingExpressionVisitor compiler, ParameterExpression valueBuffer)
        : ExpressionVisitor
    {
        protected override Expression VisitExtension(Expression node)
        {
            switch (node)
            {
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
            => Expression.Call(
                SalesforceShaperMethods.ReadValueMethod.MakeGenericMethod(typeof(IReadOnlyList<ValueBuffer>)),
                valueBuffer,
                Expression.Constant(collection.ColumnIndex));

        private ConstantExpression CompileChild(SoqlCollectionShaperExpression collection)
            => Expression.Constant(compiler.CompileShaper(collection.ChildQuery, collection.ChildShaper).Compile());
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
