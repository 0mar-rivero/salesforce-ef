using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Salesforce.EntityFrameworkCore.Query.Expressions;

namespace Salesforce.EntityFrameworkCore.Query.Internal;

/// <summary>
/// Compiles an <c>ExecuteUpdate</c> value computed from the record (<c>o =&gt; o.Amount * 1.1m</c>,
/// <c>c =&gt; c.FirstName + " " + c.LastName</c>, <c>o =&gt; o.Name.Length</c>, <c>c =&gt; c.Account.Name</c>) into a
/// client-side function of the fields it reads (the record's and its parents'), which the update queries with the Ids.
/// </summary>
internal static class ComputedValues
{
    public static bool TryCompile(
        Expression value, SoqlTranslator translator, Expression entity, string description,
        out SoqlComputedValue computed, out string error)
    {
        var inputs = Expression.Parameter(typeof(object?[]), "inputs");
        var parameters = Expression.Parameter(typeof(IReadOnlyDictionary<string, object?>), "parameters");
        var rewriter = new Rewriter(translator, entity, inputs, parameters);
        var body = rewriter.Visit(value);

        if (rewriter.Error != null)
        {
            computed = null!;
            error = rewriter.Error;
            return false;
        }

        var compute = Expression.Lambda<Func<object?[], IReadOnlyDictionary<string, object?>, object?>>(
                Expression.Convert(body, typeof(object)), inputs, parameters)
            .Compile();
        computed = new SoqlComputedValue(rewriter.Fields, compute, description);
        error = null!;
        return true;
    }

    private sealed class Rewriter(SoqlTranslator translator, Expression entity, ParameterExpression inputs, ParameterExpression parameters)
        : ExpressionVisitor
    {
        public List<SoqlField> Fields { get; } = [];

        public string? Error { get; private set; }

        // A field (o.Name) is an input; a member of a field (o.Name.Length, o.CloseDate.Year) is computed from it.
        protected override Expression VisitMember(MemberExpression node)
            => IsOnEntity(node) && IsField(node) ? Input(node) : base.VisitMember(node);

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node.Method.DeclaringType == typeof(EF) && node.Method.Name == nameof(EF.Property) && IsOnEntity(node.Arguments[0]))
            {
                return Input(node);
            }

            // EF.Functions only mean something in SOQL.
            if (node.Method.DeclaringType == typeof(SalesforceDbFunctionsExtensions) || node.Method.DeclaringType == typeof(DbFunctionsExtensions)
                || node.Arguments.Any(a => a.Type == typeof(DbFunctions)) || node.Object?.Type == typeof(DbFunctions))
            {
                Error ??= $"'{node.Method.Name}' can only be used in a query's SOQL, not to compute a value on the client.";
                return Expression.Default(node.Type);
            }

            return base.VisitMethodCall(node);
        }

        private bool IsField(Expression member) => translator.TranslateField(member) is { IsPlainField: true, Property: not null };

        protected override Expression VisitExtension(Expression node)
        {
            switch (node)
            {
                case QueryParameterExpression parameter:
                    // The query's parameter (a captured variable), from the values the query runs with.
                    return Expression.Convert(
                        Expression.Property(parameters, "Item", Expression.Constant(parameter.Name)),
                        parameter.Type);
                case var _ when node == entity:
                    Error ??= "it uses the record itself, not one of its fields.";
                    return Expression.Default(node.Type);
                default:
                    Error ??= $"it uses '{node}', which can't be computed on the client.";
                    return Expression.Default(node.Type);
            }
        }

        /// <summary>A field of the record or of a parent, read from the queried record.</summary>
        private Expression Input(Expression member)
        {
            if (translator.TranslateField(member) is not { IsPlainField: true, Property: not null } field)
            {
                Error ??= $"'{member}' isn't a field of the record or of one of its parents.";
                return Expression.Default(member.Type);
            }

            var index = Fields.FindIndex(f => string.Equals(f.Name, field.Name, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                index = Fields.Count;
                Fields.Add(field);
            }

            return Expression.Convert(Expression.ArrayIndex(inputs, Expression.Constant(index)), member.Type);
        }

        /// <summary>A member access (or EF.Property) whose chain starts at the record.</summary>
        private bool IsOnEntity(Expression expression)
        {
            while (true)
            {
                switch (expression)
                {
                    // The record, or a parent joined in (c.Account): its fields are read through the relationship.
                    case var e when e == entity || e is StructuralTypeShaperExpression:
                        return true;
                    case MemberExpression { Expression: { } inner }:
                        expression = inner;
                        break;
                    case MethodCallExpression { Method.Name: nameof(EF.Property) } call when call.Method.DeclaringType == typeof(EF):
                        expression = call.Arguments[0];
                        break;
                    case UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.TypeAs } unary:
                        expression = unary.Operand;
                        break;
                    default:
                        return false;
                }
            }
        }
    }
}
