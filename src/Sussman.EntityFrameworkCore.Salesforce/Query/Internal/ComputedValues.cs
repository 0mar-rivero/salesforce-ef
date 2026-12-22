using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Sussman.EntityFrameworkCore.Salesforce.Query.Expressions.Internal;

namespace Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

/// <summary>
/// Compiles an <c>ExecuteUpdate</c> value computed from the record (<c>o =&gt; o.Amount * 1.1m</c>,
/// <c>c =&gt; c.FirstName + " " + c.LastName</c>, <c>o =&gt; o.Name.Length</c>, <c>c =&gt; c.Account.Name</c>) into a
/// client-side function of the fields it reads (the record's and its parents'), which the update queries with the Ids.
/// </summary>
internal static class ComputedValues
{
    public static bool TryCompile(
        Expression value, SoqlTranslator translator, Expression entity, IReadOnlyCollection<Expression> parents, string description,
        out SoqlComputedValue computed, out string error)
    {
        var inputs = Expression.Parameter(typeof(object?[]), "inputs");
        var parameters = Expression.Parameter(typeof(IReadOnlyDictionary<string, object?>), "parameters");
        var rewriter = new Rewriter(translator, entity, parents, inputs, parameters);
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

    /// <summary>The same field read through the same parent type.</summary>
    public static bool SameInput(SoqlField a, SoqlField b)
        => string.Equals(a.Name, b.Name, StringComparison.OrdinalIgnoreCase) && a.PolymorphicType == b.PolymorphicType;

    /// <param name="parents">The parents joined into the update's query (c.Account): their fields can be read too.</param>
    private sealed class Rewriter(
        SoqlTranslator translator, Expression entity, IReadOnlyCollection<Expression> parents, ParameterExpression inputs, ParameterExpression parameters)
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
                case var _ when parents.Contains(node):
                    Error ??= "it uses a parent itself, not one of its fields: compare the foreign key (c.AccountId == null), not the parent (c.Account == null).";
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

            // The same field of different polymorphic parents (What.Name of an Account, of an Opportunity) are different inputs.
            var index = Fields.FindIndex(f => SameInput(f, field));
            if (index < 0)
            {
                index = Fields.Count;
                Fields.Add(field);
            }

            var input = Expression.ArrayIndex(inputs, Expression.Constant(index));

            // A missing parent's field is null: for a non-nullable type, its default (as reading the entity gives).
            return member.Type.IsValueType && Nullable.GetUnderlyingType(member.Type) == null && field.Name.Contains('.', StringComparison.Ordinal)
                ? Expression.Condition(Expression.Equal(input, Expression.Constant(null)), Expression.Default(member.Type), Expression.Convert(input, member.Type))
                : Expression.Convert(input, member.Type);
        }

        /// <summary>A member access (or EF.Property) whose chain starts at the record.</summary>
        private bool IsOnEntity(Expression expression)
        {
            while (true)
            {
                switch (expression)
                {
                    // The record, or a parent joined in (c.Account): its fields are read through the relationship.
                    case var e when e == entity || parents.Contains(e):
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
