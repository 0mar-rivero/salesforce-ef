using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Sussman.EntityFrameworkCore.Salesforce.Metadata.Internal;

namespace Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

/// <summary>Enables <c>EF.Constant(...)</c>: the value is inlined into the SOQL text instead of being a parameter.</summary>
public class SalesforceQueryTranslationPreprocessor(
    QueryTranslationPreprocessorDependencies dependencies,
    QueryCompilationContext queryCompilationContext)
    : QueryTranslationPreprocessor(dependencies, queryCompilationContext)
{
    // Every value is inlined as an escaped literal anyway, so a constant changes only the compiled-query cache key.
    protected override bool IsEfConstantSupported => true;

    /// <summary>
    /// Query tag prefix asking to include a polymorphic lookup property of the queried entity type, followed by the
    /// type's full name and the property: <c>Salesforce:include:Crm.SalesforceTask:What</c>.
    /// </summary>
    public const string PolymorphicIncludeTag = "Salesforce:include:";

    public static string IncludeTag(Type entityType, string property) => $"{PolymorphicIncludeTag}{entityType.FullName}:{property}";

    /// <summary>
    /// <c>Include(t =&gt; t.What)</c> of a polymorphic lookup property, which isn't an EF Core navigation, becomes a query
    /// tag before EF Core's navigation expansion would reject it. The provider then selects the parent with TYPEOF.
    /// </summary>
    public override Expression Process(Expression query)
        => base.Process(new CountOrderingRemover().Visit(new PolymorphicIncludeRewriter().Visit(query)));

    /// <summary>
    /// <c>Take(5).OrderBy(o =&gt; o.Date).Count()</c>: an ordering doesn't change how many rows there are (nor whether any
    /// match), so it's dropped before <c>Count</c>, <c>LongCount</c>, <c>Any</c> and <c>All</c>. SOQL can't order a page
    /// after its <c>LIMIT</c>, and needn't.
    /// </summary>
    private sealed class CountOrderingRemover : ExpressionVisitor
    {
        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node.Method.DeclaringType == typeof(Queryable)
                && node.Method.Name is nameof(Queryable.Count) or nameof(Queryable.LongCount) or nameof(Queryable.Any) or nameof(Queryable.All)
                && node.Arguments.Count > 0)
            {
                var source = node.Arguments[0];
                while (source is MethodCallExpression
                       {
                           Method.Name: nameof(Queryable.OrderBy) or nameof(Queryable.OrderByDescending) or nameof(Queryable.ThenBy) or nameof(Queryable.ThenByDescending)
                       } ordering
                       && ordering.Method.DeclaringType == typeof(Queryable)
                       && ordering.Arguments.Count == 2)
                {
                    source = ordering.Arguments[0];
                }

                if (source != node.Arguments[0])
                {
                    node = node.Update(node.Object, [source, ..node.Arguments.Skip(1)]);
                }
            }

            return base.VisitMethodCall(node);
        }
    }

    private sealed class PolymorphicIncludeRewriter : ExpressionVisitor
    {
        private static readonly System.Reflection.MethodInfo TagWith
            = typeof(EntityFrameworkQueryableExtensions).GetMethod(nameof(EntityFrameworkQueryableExtensions.TagWith))!;

        // The entity type of a query, also when it's typed more loosely (IQueryable<object>): the DbSet's, under operators
        // that keep their source's elements (Include("What").Include("Who") on an IQueryable<object>).
        private static Type? ElementType(Expression source)
        {
            var type = QueryableElementType(source.Type);
            return type == typeof(object)
                   && source is MethodCallExpression { Arguments: [var inner, ..] } call
                   && QueryableElementType(call.Method.GetParameters()[0].ParameterType) == typeof(object)
                ? ElementType(inner)
                : type;
        }

        private static Type? QueryableElementType(Type type)
            => type.GetInterfaces().Append(type)
                .FirstOrDefault(t => t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IQueryable<>))
                ?.GetGenericArguments()[0];

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node.Method.DeclaringType == typeof(EntityFrameworkQueryableExtensions) && node.Method.IsGenericMethod)
            {
                if (node.Method.Name == nameof(EntityFrameworkQueryableExtensions.Include)
                    && node.Arguments is [var source, UnaryExpression { Operand: LambdaExpression { Body: MemberExpression { Member: System.Reflection.PropertyInfo property } member } }]
                    && member.Expression is ParameterExpression { Type: var entityType }
                    && SalesforcePolymorphicProperty.FindAll(entityType).Any(p => p.Property.Name == property.Name))
                {
                    return Expression.Call(
                        TagWith.MakeGenericMethod(node.Method.GetGenericArguments()[0]),
                        Visit(source),
                        Expression.Constant(IncludeTag(entityType, property.Name)));
                }

                // Include("What"): the string form, for a polymorphic lookup property of the queried type.
                if (node.Method.Name == nameof(EntityFrameworkQueryableExtensions.Include)
                    && node.Arguments is [var stringSource, ConstantExpression { Value: string path }]
                    && ElementType(stringSource) is { } elementType
                    && SalesforcePolymorphicProperty.FindAll(elementType).Any(p => p.Property.Name == path))
                {
                    return Expression.Call(
                        TagWith.MakeGenericMethod(node.Method.GetGenericArguments()[0]),
                        Visit(stringSource),
                        Expression.Constant(IncludeTag(elementType, path)));
                }

                // Include(a => a.Tasks).ThenInclude(t => t.What): only the queried entity's lookups can be included.
                if (node.Method.Name == nameof(EntityFrameworkQueryableExtensions.ThenInclude)
                    && node.Arguments[1] is UnaryExpression { Operand: LambdaExpression { Body: MemberExpression { Member: System.Reflection.PropertyInfo thenProperty }, Parameters: [var thenParameter] } }
                    && SalesforcePolymorphicProperty.FindAll(thenParameter.Type).Any(p => p.Property.Name == thenProperty.Name))
                {
                    throw new InvalidOperationException(
                        $"Including the polymorphic lookup '{thenParameter.Type.Name}.{thenProperty.Name}' through another relationship isn't supported: "
                        + "SOQL only allows TYPEOF in the top-level query. Query that entity type itself with Include(...).");
                }

                if (node.Method.Name == nameof(EntityFrameworkQueryableExtensions.ThenInclude)
                    && node.Arguments[0] is MethodCallExpression { Method.Name: nameof(EntityFrameworkQueryableExtensions.Include) } include
                    && Visit(include) is MethodCallExpression { Method.Name: nameof(EntityFrameworkQueryableExtensions.TagWith) })
                {
                    throw new InvalidOperationException(
                        "ThenInclude after including a polymorphic lookup isn't supported: SOQL's TYPEOF only selects the parent's own fields.");
                }
            }

            return base.VisitMethodCall(node);
        }
    }
}

public class SalesforceQueryTranslationPreprocessorFactory(QueryTranslationPreprocessorDependencies dependencies)
    : IQueryTranslationPreprocessorFactory
{
    public virtual QueryTranslationPreprocessor Create(QueryCompilationContext queryCompilationContext)
        => new SalesforceQueryTranslationPreprocessor(dependencies, queryCompilationContext);
}
