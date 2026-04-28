using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Salesforce.EntityFrameworkCore.Query.Expressions;

namespace Salesforce.EntityFrameworkCore.Query.Internal;

public class SalesforceQueryableMethodTranslatingExpressionVisitor : QueryableMethodTranslatingExpressionVisitor
{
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
    }

    protected override QueryableMethodTranslatingExpressionVisitor CreateSubqueryVisitor()
        => new SalesforceQueryableMethodTranslatingExpressionVisitor(this);

    protected override Expression VisitExtension(Expression extensionExpression)
    {
        return base.VisitExtension(extensionExpression);
    }

    protected override ShapedQueryExpression? CreateShapedQueryExpression(IEntityType entityType)
    {
        var soqlExpression = new SoqlExpression(entityType);
        var jsonElementParameter = Expression.Parameter(typeof(JsonElement), "jsonElement");

        var bindings = entityType.GetProperties().Select(p =>
            Expression.Bind(p.PropertyInfo!,
                Expression.Call(
                    typeof(SalesforceQueryableMethodTranslatingExpressionVisitor)
                        .GetMethod(nameof(GetPropertyValue), BindingFlags.NonPublic | BindingFlags.Static)!
                        .MakeGenericMethod(p.ClrType),
                    jsonElementParameter,
                    Expression.Constant(p.Name))));

        var shaperBody = Expression.MemberInit(Expression.New(entityType.ClrType), bindings);

        return new ShapedQueryExpression(
            soqlExpression,
            Expression.Lambda(shaperBody, jsonElementParameter));
    }

    private static T? GetPropertyValue<T>(JsonElement jsonElement, string propertyName)
    {
        if (jsonElement.TryGetProperty(propertyName, out var property))
        {
            return property.Deserialize<T>();
        }
        return default;
    }

    protected override ShapedQueryExpression? TranslateAll(ShapedQueryExpression source, LambdaExpression predicate) => null;
    protected override ShapedQueryExpression? TranslateAny(ShapedQueryExpression source, LambdaExpression? predicate) => null;
    protected override ShapedQueryExpression? TranslateAverage(ShapedQueryExpression source, LambdaExpression? selector, Type returnType) => null;
    protected override ShapedQueryExpression? TranslateCast(ShapedQueryExpression source, Type castType) => null;
    protected override ShapedQueryExpression? TranslateConcat(ShapedQueryExpression source1, ShapedQueryExpression source2) => null;
    protected override ShapedQueryExpression? TranslateContains(ShapedQueryExpression source, Expression item) => null;
    protected override ShapedQueryExpression? TranslateCount(ShapedQueryExpression source, LambdaExpression? predicate) => null;
    protected override ShapedQueryExpression? TranslateDefaultIfEmpty(ShapedQueryExpression source, Expression? defaultValue) => null;
    protected override ShapedQueryExpression? TranslateDistinct(ShapedQueryExpression source) => null;
    protected override ShapedQueryExpression? TranslateElementAtOrDefault(ShapedQueryExpression source, Expression index, bool returnDefaultOnEmpty) => null;
    protected override ShapedQueryExpression? TranslateExcept(ShapedQueryExpression source1, ShapedQueryExpression source2) => null;
    protected override ShapedQueryExpression? TranslateFirstOrDefault(ShapedQueryExpression source, LambdaExpression? predicate, Type returnType, bool returnDefaultOnEmpty) => null;
    protected override ShapedQueryExpression? TranslateGroupBy(ShapedQueryExpression source, LambdaExpression keySelector, LambdaExpression? elementSelector, LambdaExpression? resultSelector) => null;
    protected override ShapedQueryExpression? TranslateGroupJoin(ShapedQueryExpression outer, ShapedQueryExpression inner, LambdaExpression outerKeySelector, LambdaExpression innerKeySelector, LambdaExpression resultSelector) => null;
    protected override ShapedQueryExpression? TranslateIntersect(ShapedQueryExpression source1, ShapedQueryExpression source2) => null;
    protected override ShapedQueryExpression? TranslateJoin(ShapedQueryExpression outer, ShapedQueryExpression inner, LambdaExpression outerKeySelector, LambdaExpression innerKeySelector, LambdaExpression resultSelector) => null;
    protected override ShapedQueryExpression? TranslateLastOrDefault(ShapedQueryExpression source, LambdaExpression? predicate, Type returnType, bool returnDefaultOnEmpty) => null;
    protected override ShapedQueryExpression? TranslateLeftJoin(ShapedQueryExpression outer, ShapedQueryExpression inner, LambdaExpression outerKeySelector, LambdaExpression innerKeySelector, LambdaExpression resultSelector) => null;
    protected override ShapedQueryExpression? TranslateLongCount(ShapedQueryExpression source, LambdaExpression? predicate) => null;
    protected override ShapedQueryExpression? TranslateMax(ShapedQueryExpression source, LambdaExpression? selector, Type returnType) => null;
    protected override ShapedQueryExpression? TranslateMin(ShapedQueryExpression source, LambdaExpression? selector, Type returnType) => null;
    protected override ShapedQueryExpression? TranslateOfType(ShapedQueryExpression source, Type resultType) => null;
    protected override ShapedQueryExpression? TranslateReverse(ShapedQueryExpression source) => null;
    protected override ShapedQueryExpression? TranslateRightJoin(ShapedQueryExpression outer, ShapedQueryExpression inner, LambdaExpression outerKeySelector, LambdaExpression innerKeySelector, LambdaExpression resultSelector) => null;
    protected override ShapedQueryExpression? TranslateSelect(ShapedQueryExpression source, LambdaExpression selector)
    {
        if (source.QueryExpression is SoqlExpression soqlExpression)
        {
            var jsonElementParameter = Expression.Parameter(typeof(JsonElement), "jsonElement");
            var visitor = new ProjectionBindingVisitor(selector.Parameters[0], jsonElementParameter);
            var projectedBody = visitor.Visit(selector.Body);

            if (visitor.CanTranslate)
            {
                return source.Update(
                    soqlExpression.Update(visitor.Projections, soqlExpression.Predicate, soqlExpression.Orderings, soqlExpression.Limit, soqlExpression.Offset),
                    Expression.Lambda(projectedBody, jsonElementParameter));
            }
        }

        return null;
    }

    private class ProjectionBindingVisitor(ParameterExpression entityParameter, ParameterExpression jsonElementParameter) : ExpressionVisitor
    {
        private readonly List<Expression> _projections = new();
        public IReadOnlyList<Expression> Projections => _projections;
        public bool CanTranslate { get; set; } = true;

        protected override Expression VisitMember(MemberExpression node)
        {
            if (node.Expression == entityParameter)
            {
                if (!_projections.Any(p => p is MemberExpression m && m.Member == node.Member))
                {
                    _projections.Add(node);
                }

                return Expression.Call(
                    typeof(SalesforceQueryableMethodTranslatingExpressionVisitor)
                        .GetMethod(nameof(GetPropertyValue), BindingFlags.NonPublic | BindingFlags.Static)!
                        .MakeGenericMethod(node.Type),
                    jsonElementParameter,
                    Expression.Constant(node.Member.Name));
            }

            return base.VisitMember(node);
        }

        public override Expression? Visit(Expression? node)
        {
            if (node is ParameterExpression pe && pe == entityParameter)
            {
                CanTranslate = false;
            }

            return base.Visit(node);
        }
    }
    protected override ShapedQueryExpression? TranslateSelectMany(ShapedQueryExpression source, LambdaExpression collectionSelector, LambdaExpression resultSelector) => null;
    protected override ShapedQueryExpression? TranslateSelectMany(ShapedQueryExpression source, LambdaExpression selector) => null;
    protected override ShapedQueryExpression? TranslateSingleOrDefault(ShapedQueryExpression source, LambdaExpression? predicate, Type returnType, bool returnDefaultOnEmpty) => null;
    protected override ShapedQueryExpression? TranslateSkip(ShapedQueryExpression source, Expression count)
    {
        if (source.QueryExpression is SoqlExpression soqlExpression)
        {
            return source.Update(soqlExpression.Update(soqlExpression.Projection, soqlExpression.Predicate, soqlExpression.Orderings, soqlExpression.Limit, count), source.ShaperExpression);
        }

        return null;
    }

    protected override ShapedQueryExpression? TranslateSkipWhile(ShapedQueryExpression source, LambdaExpression predicate) => null;
    protected override ShapedQueryExpression? TranslateSum(ShapedQueryExpression source, LambdaExpression? selector, Type returnType) => null;

    protected override ShapedQueryExpression? TranslateTake(ShapedQueryExpression source, Expression count)
    {
        if (source.QueryExpression is SoqlExpression soqlExpression)
        {
            return source.Update(soqlExpression.Update(soqlExpression.Projection, soqlExpression.Predicate, soqlExpression.Orderings, count, soqlExpression.Offset), source.ShaperExpression);
        }

        return null;
    }
    protected override ShapedQueryExpression? TranslateTakeWhile(ShapedQueryExpression source, LambdaExpression predicate) => null;
    protected override ShapedQueryExpression? TranslateUnion(ShapedQueryExpression source1, ShapedQueryExpression source2) => null;
    protected override ShapedQueryExpression? TranslateWhere(ShapedQueryExpression source, LambdaExpression predicate)
    {
        if (source.QueryExpression is SoqlExpression soqlExpression)
        {
            var visitor = new WhereExpressionVisitor(predicate.Parameters[0]);
            var translatedPredicate = visitor.Visit(predicate.Body);

            if (visitor.CanTranslate && translatedPredicate != null)
            {
                var newPredicate = soqlExpression.Predicate == null
                    ? translatedPredicate
                    : Expression.AndAlso(soqlExpression.Predicate, translatedPredicate);

                return source.Update(
                    soqlExpression.Update(soqlExpression.Projection, newPredicate, soqlExpression.Orderings, soqlExpression.Limit, soqlExpression.Offset),
                    source.ShaperExpression);
            }
        }

        return null;
    }

    protected override ShapedQueryExpression? TranslateOrderBy(ShapedQueryExpression source, LambdaExpression keySelector, bool ascending)
    {
        if (source.QueryExpression is SoqlExpression soqlExpression)
        {
            var visitor = new WhereExpressionVisitor(keySelector.Parameters[0]);
            var translatedKey = visitor.Visit(keySelector.Body);

            if (visitor.CanTranslate && translatedKey != null)
            {
                var orderings = new List<Ordering> { new Ordering(translatedKey, ascending) };
                return source.Update(
                    soqlExpression.Update(soqlExpression.Projection, soqlExpression.Predicate, orderings, soqlExpression.Limit, soqlExpression.Offset),
                    source.ShaperExpression);
            }
        }
        return null;
    }

    protected override ShapedQueryExpression? TranslateThenBy(ShapedQueryExpression source, LambdaExpression keySelector, bool ascending)
    {
        if (source.QueryExpression is SoqlExpression soqlExpression && soqlExpression.Orderings != null)
        {
            var visitor = new WhereExpressionVisitor(keySelector.Parameters[0]);
            var translatedKey = visitor.Visit(keySelector.Body);

            if (visitor.CanTranslate && translatedKey != null)
            {
                var orderings = new List<Ordering>(soqlExpression.Orderings) { new Ordering(translatedKey, ascending) };
                return source.Update(
                    soqlExpression.Update(soqlExpression.Projection, soqlExpression.Predicate, orderings, soqlExpression.Limit, soqlExpression.Offset),
                    source.ShaperExpression);
            }
        }
        return null;
    }

    private class WhereExpressionVisitor(ParameterExpression entityParameter) : ExpressionVisitor
    {
        public bool CanTranslate { get; private set; } = true;

        protected override Expression VisitMember(MemberExpression node)
        {
            if (node.Expression == entityParameter)
            {
                return node;
            }

            return base.VisitMember(node);
        }

        public override Expression? Visit(Expression? node)
        {
            if (node is ParameterExpression pe && pe == entityParameter)
            {
                CanTranslate = false;
            }

            return base.Visit(node);
        }
    }
}
