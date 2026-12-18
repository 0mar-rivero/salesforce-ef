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
    {
        var processed = ProcessQuery(query);

        // On the includes EF Core kept (not those of a Count or a Select, which it drops), after its own checks (a
        // no-tracking query's include cycle has its own error).
        return ParentChildrenIncludeFinder.Find(processed) is { } parentChildren ? throw new InvalidOperationException(parentChildren) : processed;
    }

    private Expression ProcessQuery(Expression query)
    {
        query = new GroupsDistinctRemover().Visit(new CountOrderingRemover().Visit(new PolymorphicIncludeRewriter().Visit(NullableMemberRewriter.Instance.Visit(query))));

        // GroupBy(...).Where(g => ...).Take(5): EF Core's navigation expansion rejects operators returning groups after a
        // GroupBy, so the GroupBy is processed as a final one and they're added back, evaluated over its groups on the
        // client (see SalesforceClientGroups).
        if (SplitGroupsTail(query) is var (groupBy, tail, options))
        {
            // The query's options (AsNoTracking, TagWith, ...) apply to the whole query wherever they're written: they're
            // processed with the GroupBy.
            var processed = base.Process(options.Aggregate(groupBy, (source, call) => call.Update(call.Object, [source, ..call.Arguments.Skip(1)])));
            if (groupBy.Type.IsAssignableFrom(processed.Type))
            {
                return tail.Aggregate(processed, (source, call) => call.Update(call.Object, [source, ..call.Arguments.Skip(1)]));
            }
        }

        return base.Process(query);
    }

    private static readonly HashSet<string> GroupsOperators =
    [
        nameof(Queryable.Where), nameof(Queryable.OrderBy), nameof(Queryable.OrderByDescending), nameof(Queryable.ThenBy),
        nameof(Queryable.ThenByDescending), nameof(Queryable.Skip), nameof(Queryable.Take)
    ];

    private static readonly HashSet<string> GroupOperators =
    [
        nameof(Queryable.First), nameof(Queryable.FirstOrDefault), nameof(Queryable.Single), nameof(Queryable.SingleOrDefault),
        nameof(Queryable.Last), nameof(Queryable.LastOrDefault), nameof(Queryable.ElementAt), nameof(Queryable.ElementAtOrDefault),
        nameof(Queryable.Sum), nameof(Queryable.Average), nameof(Queryable.Min), nameof(Queryable.Max)
    ];

    /// <summary>
    /// A query ending with operators of a GroupBy's groups that return groups (<c>Where</c>, <c>OrderBy</c>, <c>Skip</c>,
    /// <c>Take</c>, and last <c>First</c>, <c>Single</c>, <c>Last</c>, <c>ElementAt</c> or an aggregate of the groups,
    /// <c>Max(g =&gt; g.Count())</c>): the GroupBy (of a key and optionally an element selector),
    /// the operators, innermost first, and the query options among them (<c>AsNoTracking</c>, <c>TagWith</c>, ...),
    /// innermost first. Null for anything else.
    /// </summary>
    private static (Expression GroupBy, List<MethodCallExpression> Tail, List<MethodCallExpression> Options)? SplitGroupsTail(Expression query)
    {
        var tail = new List<MethodCallExpression>();
        var options = new List<MethodCallExpression>();
        var current = query;
        while (current is MethodCallExpression { Method: var method, Arguments.Count: > 0 } call)
        {
            if (IsQueryOption(call))
            {
                options.Insert(0, call);
            }
            else if (method.DeclaringType == typeof(Queryable)
                     && (GroupsOperators.Contains(method.Name) || (GroupOperators.Contains(method.Name) && tail.Count == 0 && options.Count == 0)))
            {
                tail.Insert(0, call);
            }
            else
            {
                break;
            }

            current = call.Arguments[0];
        }

        return tail.Count > 0
               && current is MethodCallExpression
               {
                   Method: { Name: nameof(Queryable.GroupBy), IsGenericMethod: true } groupBy,
                   Arguments: [_, UnaryExpression { Operand: LambdaExpression }, ..] arguments
               }
               && groupBy.DeclaringType == typeof(Queryable)
               // The key selector and an element selector: not a result selector (2 parameters) or a comparer.
               && arguments.Skip(2).All(a => a is UnaryExpression { Operand: LambdaExpression { Parameters.Count: 1 } })
            ? (current, tail, options)
            : null;
    }

    /// <summary>An option of the whole query, of the sequence it's written on (<c>AsNoTracking()</c>, <c>TagWith("x")</c>).</summary>
    private static bool IsQueryOption(MethodCallExpression call)
        => call.Method.DeclaringType == typeof(EntityFrameworkQueryableExtensions)
           && call.Method is { IsGenericMethod: true, Name: nameof(EntityFrameworkQueryableExtensions.AsNoTracking)
               or nameof(EntityFrameworkQueryableExtensions.AsNoTrackingWithIdentityResolution)
               or nameof(EntityFrameworkQueryableExtensions.AsTracking)
               or nameof(EntityFrameworkQueryableExtensions.TagWith)
               or nameof(EntityFrameworkQueryableExtensions.TagWithCallSite)
               or nameof(EntityFrameworkQueryableExtensions.IgnoreQueryFilters)
               or nameof(EntityFrameworkQueryableExtensions.IgnoreAutoIncludes) }
           && call.Type == call.Arguments[0].Type;

    /// <summary>
    /// <c>GroupBy(...).Distinct()</c>: each group has its own key, so groups are distinct (by their keys, and as objects, as
    /// in LINQ to Objects), and Distinct of them is dropped.
    /// </summary>
    private sealed class GroupsDistinctRemover : ExpressionVisitor
    {
        protected override Expression VisitMethodCall(MethodCallExpression node)
            => node is { Method.Name: nameof(Queryable.Distinct), Arguments: [var source] }
               && node.Method.DeclaringType == typeof(Queryable)
               && node.Method.GetGenericArguments()[0] is { IsGenericType: true } element
               && element.GetGenericTypeDefinition() == typeof(IGrouping<,>)
                ? Visit(source)
                : base.VisitMethodCall(node);
    }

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

    /// <summary>
    /// The members of a nullable value, in the forms every translation path (conditions, orderings, projections, groupings,
    /// aggregates, child subqueries, ExecuteUpdate values) already handles: <c>x.Value</c> becomes the cast <c>(T)x</c>
    /// (the same in LINQ: both throw for a null), <c>x.HasValue</c> becomes <c>x != null</c>,
    /// <c>x.GetValueOrDefault()</c> becomes <c>x ?? default(T)</c> and <c>x.GetValueOrDefault(y)</c> becomes <c>x ?? y</c>
    /// (compared with a constant, a ?? translates; elsewhere it's computed on the client or fails translation, as written).
    /// Translated, a cast of a field is the field itself, as on EF Core's relational providers: a condition on a null's
    /// <c>.Value</c> is evaluated as on the nullable field, where LINQ to objects would throw.
    /// </summary>
    private sealed class NullableMemberRewriter : ExpressionVisitor
    {
        public static readonly NullableMemberRewriter Instance = new();

        protected override Expression VisitMember(MemberExpression node)
        {
            if (node.Expression is { } instance && Nullable.GetUnderlyingType(instance.Type) is { } underlying)
            {
                switch (node.Member.Name)
                {
                    case nameof(Nullable<int>.Value):
                        return Expression.Convert(Visit(instance), underlying);
                    case nameof(Nullable<int>.HasValue):
                        return Expression.NotEqual(Visit(instance), Expression.Constant(null, instance.Type));
                }
            }

            return base.VisitMember(node);
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node is { Object: { } instance, Method.Name: nameof(Nullable<int>.GetValueOrDefault) }
                && Nullable.GetUnderlyingType(instance.Type) is { } underlying)
            {
                // The default as a constant: the translator compares a ?? of a constant (a default expression stands for
                // a read the shaper defaults, not a value).
                return Expression.Coalesce(Visit(instance), node.Arguments is [var value] ? Visit(value) : Expression.Constant(Activator.CreateInstance(underlying), underlying));
            }

            return base.VisitMethodCall(node);
        }
    }

    /// <summary>
    /// <c>Include(o =&gt; o.Account).ThenInclude(a =&gt; a.Contacts)</c> (also <c>Include("Account.Contacts")</c>, filtered or
    /// auto-included): children of a parent, which SOQL can't select (a child subquery is only allowed on the queried
    /// object; seen against an org as EF Core's untranslatable query error, naming neither the include nor what to write
    /// instead). Found on EF Core's expanded includes: a collection's included under a reference's. The error, or null.
    /// </summary>
    private sealed class ParentChildrenIncludeFinder : ExpressionVisitor
    {
        private string? _message;
        private int _underReference;

        public static string? Find(Expression query)
        {
            var finder = new ParentChildrenIncludeFinder();
            finder.Visit(query);
            return finder._message;
        }

        protected override Expression VisitExtension(Expression node)
        {
            if (node is not IncludeExpression include || _message != null)
            {
                return base.VisitExtension(node);
            }

            Visit(include.EntityExpression);
            if (include.Navigation is { IsCollection: true } children && _underReference > 0)
            {
                var parent = children.DeclaringEntityType.ClrType.Name;
                _message = $"Including '{parent}.{children.Name}' through a parent (Include(...).ThenInclude(p => p.{children.Name})) isn't "
                           + "supported: SOQL selects children (a child subquery) only of the queried object, not of a parent. Query the parent with "
                           + $"its children instead (context.Set<{parent}>().Include(p => p.{children.Name}).Where(p => p.Id == parentId)), "
                           + $"or load them afterwards (context.Entry(parent).Collection(p => p.{children.Name}).LoadAsync()).";
                return node;
            }

            var reference = !include.Navigation.IsCollection;
            _underReference += reference ? 1 : 0;
            Visit(include.NavigationExpression);
            _underReference -= reference ? 1 : 0;
            return node;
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
