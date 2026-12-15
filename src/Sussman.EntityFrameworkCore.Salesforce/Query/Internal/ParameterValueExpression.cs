using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Query;

namespace Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

/// <summary>
/// Values computed only from query parameters and constants, such as <c>@id + "KI"</c> (EF Core keeps them as
/// expressions when part of them must stay a constant, e.g. with <c>EF.Constant</c>). They're evaluated when the SOQL
/// is generated, with that execution's parameter values.
/// </summary>
public static class ParameterValueExpression
{
    /// <summary>Whether the expression uses query parameters, and nothing from the query itself.</summary>
    public static bool IsComputedValue(Expression expression)
    {
        var checker = new Checker();
        checker.Visit(expression);
        return checker is { Valid: true, HasParameter: true };
    }

    /// <summary>Whether the expression reads nothing of the query: only constants and query parameters.</summary>
    public static bool IsQueryIndependent(Expression expression)
    {
        var checker = new Checker();
        checker.Visit(expression);
        return checker.Valid;
    }

    public static IEnumerable<QueryParameterExpression> Parameters(Expression expression)
    {
        var checker = new Checker();
        checker.Visit(expression);
        return checker.Found;
    }

    public static object? Evaluate(Expression expression, IReadOnlyDictionary<string, object?> parameterValues)
    {
        var body = new Binder(parameterValues).Visit(expression)!;
        return Expression.Lambda<Func<object?>>(Expression.Convert(body, typeof(object))).Compile(preferInterpretation: true)();
    }

    private sealed class Checker : ExpressionVisitor
    {
        public bool Valid { get; private set; } = true;
        public bool HasParameter => Found.Count > 0;
        public List<QueryParameterExpression> Found { get; } = [];

        // Variables of a block in the value (a value read once to check it for null), not rows of the query.
        private readonly HashSet<ParameterExpression> _variables = [];

        public override Expression? Visit(Expression? node)
        {
            switch (node)
            {
                case QueryParameterExpression parameter:
                    Found.Add(parameter);
                    return node;
                case BlockExpression block:
                    _variables.UnionWith(block.Variables);
                    return base.Visit(node);
                case ParameterExpression variable when _variables.Contains(variable):
                    return node;
                // Lambda parameters and EF Core's query nodes (shapers, query roots) reference rows of the query.
                case ParameterExpression or LambdaExpression:
                case { NodeType: ExpressionType.Extension }:
                    Valid = false;
                    return node;
                default:
                    return base.Visit(node);
            }
        }
    }

    private sealed class Binder(IReadOnlyDictionary<string, object?> parameterValues) : ExpressionVisitor
    {
        protected override Expression VisitExtension(Expression node)
            => node is QueryParameterExpression parameter
                ? Expression.Constant(
                    parameterValues.TryGetValue(parameter.Name, out var value)
                        ? value
                        : throw new InvalidOperationException($"No value was supplied for query parameter '{parameter.Name}'."),
                    parameter.Type)
                : base.VisitExtension(node);
    }
}
