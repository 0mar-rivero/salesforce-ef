using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Query;

namespace Salesforce.EntityFrameworkCore.Query.Internal;

/// <summary>
/// Keeps Salesforce functions such as <c>EF.Functions.DateLiteral(...)</c> in the query instead of letting EF Core
/// evaluate them on the client as parameters.
/// </summary>
public class SalesforceEvaluatableExpressionFilterPlugin : IEvaluatableExpressionFilterPlugin
{
    public bool IsEvaluatableExpression(Expression expression)
        => expression is not MethodCallExpression { Method.DeclaringType: var type } || type != typeof(SalesforceDbFunctionsExtensions);
}
