using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Query;
using Salesforce.EntityFrameworkCore.Query.Expressions;

namespace Salesforce.EntityFrameworkCore.Query.Internal;

public class SalesforceShapedQueryCompilingExpressionVisitor : ShapedQueryCompilingExpressionVisitor
{
    public SalesforceShapedQueryCompilingExpressionVisitor(
        ShapedQueryCompilingExpressionVisitorDependencies dependencies,
        QueryCompilationContext queryCompilationContext)
        : base(dependencies, queryCompilationContext)
    {
    }

    protected override Expression VisitShapedQuery(ShapedQueryExpression shapedQueryExpression)
    {
        var shaper = shapedQueryExpression.ShaperExpression;
        if (shaper is LambdaExpression lambda)
        {
            shaper = lambda.Body;
        }

        var shaperLambda = Expression.Lambda(
            shaper,
            QueryCompilationContext.QueryContextParameter,
            shapedQueryExpression.ShaperExpression is LambdaExpression l ? l.Parameters[0] : (ParameterExpression)shapedQueryExpression.ShaperExpression);

        return Expression.New(
            typeof(SalesforceQueryingEnumerable<>).MakeGenericType(shaper.Type).GetConstructors()[0],
            Expression.Convert(QueryCompilationContext.QueryContextParameter, typeof(SalesforceQueryContext)),
            Expression.Constant(shapedQueryExpression.QueryExpression),
            Expression.Constant(shaperLambda.Compile()));
    }
}
