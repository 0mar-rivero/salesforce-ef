using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Query;
using Sussman.Salesforce;
using Microsoft.EntityFrameworkCore;

namespace Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

/// <summary>
/// Keeps Salesforce functions such as <c>EF.Functions.DateLiteral(...)</c> in the query instead of letting EF Core
/// evaluate them on the client as parameters.
/// </summary>
public class SalesforceEvaluatableExpressionFilterPlugin : IEvaluatableExpressionFilterPlugin
{
    public bool IsEvaluatableExpression(Expression expression)
        => expression is not MethodCallExpression { Method.DeclaringType: var type } || type != typeof(SalesforceDbFunctionsExtensions);
}

/// <summary>
/// The current time (<c>DateTime.Now</c>, <c>UtcNow</c>, <c>Today</c>, <c>DateTimeOffset.Now</c>, <c>UtcNow</c>) is a
/// value in SOQL: evaluated on the client each time the query runs, as a parameter (SOQL has no function for it;
/// EF Core otherwise keeps it in the query for the database to evaluate).
/// </summary>
public class SalesforceEvaluatableExpressionFilter(
    EvaluatableExpressionFilterDependencies dependencies) : EvaluatableExpressionFilter(dependencies)
{
    public override bool IsEvaluatableExpression(Expression expression, Microsoft.EntityFrameworkCore.Metadata.IModel model)
        => expression is MemberExpression { Expression: null, Member: System.Reflection.PropertyInfo { DeclaringType: var type, Name: var name } }
           && ((type == typeof(DateTime) && name is nameof(DateTime.Now) or nameof(DateTime.UtcNow) or nameof(DateTime.Today))
               || (type == typeof(DateTimeOffset) && name is nameof(DateTimeOffset.Now) or nameof(DateTimeOffset.UtcNow)))
           || base.IsEvaluatableExpression(expression, model);
}
