using System.Collections;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests.Live.Differential;

/// <summary>
/// LINQ to objects over rows in memory, with the semantics the provider documents for Salesforce, so a differential
/// case can run one query against the org and against the rows read from it:
/// <list type="bullet">
/// <item>a member of a null (a missing parent, no child) is null, as on EF Core's providers, where LINQ to objects throws;</item>
/// <item>text compares ignoring case as Salesforce's <c>=</c> and <c>LIKE</c> do (<see cref="SalesforceCaseMapping"/>:
/// full case mapping, <c>Straße</c> = <c>STRASSE</c>): <c>==</c>, <c>!=</c>, <c>Equals</c>,
/// <c>StartsWith</c>/<c>EndsWith</c>/<c>Contains</c> (false for a null), <c>Contains</c> of a list and
/// <c>EF.Functions.Like</c>; <c>GroupBy</c> and <c>Distinct</c> by text ignore the case of ASCII letters only, as
/// <c>GROUP BY</c> does; <c>string.Compare</c>/<c>CompareTo</c> (a null first) and orderings compare ordinally ignoring
/// case.</item>
/// </list>
/// Salesforce orders text by the org's collation, so accents and punctuation may sort differently: that's what the
/// differential tests report, not what this approximates.
/// </summary>
public sealed class SalesforceSemanticsQueryable<T> : IOrderedQueryable<T>
{
    public SalesforceSemanticsQueryable(IEnumerable<T> rows)
    {
        Rows = rows;
        Expression = Expression.Constant(this);
    }

    internal SalesforceSemanticsQueryable(Expression expression) => Expression = expression;

    internal IEnumerable<T>? Rows { get; }

    public Type ElementType => typeof(T);
    public Expression Expression { get; }
    public IQueryProvider Provider => SalesforceSemanticsProvider.Instance;

    public IEnumerator<T> GetEnumerator() => SalesforceSemanticsProvider.Instance.Execute<IEnumerable<T>>(Expression).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

internal sealed class SalesforceSemanticsProvider : IQueryProvider
{
    public static readonly SalesforceSemanticsProvider Instance = new();

    private static readonly IQueryProvider Enumerable = new EnumerableQuery<object>([]);

    public IQueryable CreateQuery(Expression expression)
        => (IQueryable)Activator.CreateInstance(
            typeof(SalesforceSemanticsQueryable<>).MakeGenericType(ElementType(expression.Type)),
            BindingFlags.NonPublic | BindingFlags.Instance, null, [expression], null)!;

    public IQueryable<TElement> CreateQuery<TElement>(Expression expression) => new SalesforceSemanticsQueryable<TElement>(expression);

    public object? Execute(Expression expression) => Enumerable.Execute(new SalesforceSemanticsRewriter().Visit(expression));

    public TResult Execute<TResult>(Expression expression)
    {
        var rewritten = new SalesforceSemanticsRewriter().Visit(expression);
        return typeof(IEnumerable).IsAssignableFrom(typeof(TResult)) && typeof(TResult) != typeof(string) && rewritten.Type.IsAssignableTo(typeof(IQueryable))
            ? (TResult)Enumerable.CreateQuery(rewritten)
            : Enumerable.Execute<TResult>(rewritten);
    }

    private static Type ElementType(Type sequence)
        => sequence.GetInterfaces().Append(sequence).First(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>)).GetGenericArguments()[0];
}

/// <summary>Text as the provider documents Salesforce compares it, for <see cref="SalesforceSemanticsQueryable{T}"/>.</summary>
public static class SalesforceText
{
    public static bool Equal(string? left, string? right) => SalesforceCaseMapping.AreEqual(left, right);

    public static int Compare(string? left, string? right) => string.Compare(left, right, StringComparison.OrdinalIgnoreCase);

    public static bool StartsWith(string? text, string? value) => text != null && value != null && SalesforceCaseMapping.StartsWith(text, value);

    public static bool EndsWith(string? text, string? value) => text != null && value != null && SalesforceCaseMapping.EndsWith(text, value);

    public static bool Contains(string? text, string? value) => text != null && value != null && SalesforceCaseMapping.Contains(text, value);

    /// <summary>
    /// SOQL's <c>LIKE</c>: <c>%</c> any text, <c>_</c> one character, <c>\</c> escapes; ignoring case as Salesforce does
    /// (both uppercased by <see cref="SalesforceCaseMapping.ToUpper"/>, <c>_</c> one character of the uppercased text);
    /// false for a null.
    /// </summary>
    public static bool Like(string? text, string? pattern)
    {
        if (text == null || pattern == null)
        {
            return false;
        }

        (text, pattern) = (SalesforceCaseMapping.ToUpper(text), SalesforceCaseMapping.ToUpper(pattern));
        var regex = new StringBuilder("^");
        for (var i = 0; i < pattern.Length; i++)
        {
            regex.Append(pattern[i] switch
            {
                '\\' when i + 1 < pattern.Length => Regex.Escape(pattern[++i].ToString()),
                '%' => SalesforceClientText.LikeCharacter + "*",
                // One code point (a surrogate pair is one).
                '_' => SalesforceClientText.LikeCharacter,
                var c => Regex.Escape(c.ToString())
            });
        }

        return Regex.IsMatch(text, regex.Append('$').ToString(), RegexOptions.Singleline | RegexOptions.CultureInvariant);
    }
}

internal sealed class SalesforceSemanticsRewriter : ExpressionVisitor
{
    private static readonly MethodInfo LikeMethod = typeof(DbFunctionsExtensions).GetMethod(nameof(DbFunctionsExtensions.Like), [typeof(DbFunctions), typeof(string), typeof(string)])!;

    private static MethodInfo Text(string name) => typeof(SalesforceText).GetMethod(name)!;

    protected override Expression VisitConstant(ConstantExpression node)
    {
        // The root: the rows, as LINQ to objects.
        if (node.Value?.GetType() is { IsGenericType: true } type && type.GetGenericTypeDefinition() == typeof(SalesforceSemanticsQueryable<>)
            && type.GetProperty("Rows", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(node.Value) is IEnumerable rows)
        {
            var element = type.GetGenericArguments()[0];
            return Expression.Constant(Queryable.AsQueryable(rows), typeof(IQueryable<>).MakeGenericType(element));
        }

        return base.VisitConstant(node);
    }

    protected override Expression VisitMember(MemberExpression node)
    {
        var instance = Visit(node.Expression);
        var member = node.Update(instance);
        return instance is null or ConstantExpression || instance.Type.IsValueType || !CanBeNull(node.Type)
            ? member
            : Expression.Condition(Expression.Equal(instance, Expression.Constant(null, instance.Type)), Expression.Default(node.Type), member);
    }

    protected override Expression VisitBinary(BinaryExpression node)
    {
        if (node.NodeType is ExpressionType.Equal or ExpressionType.NotEqual && node.Left.Type == typeof(string) && node.Right.Type == typeof(string)
            && !IsNull(node.Left) && !IsNull(node.Right))
        {
            Expression equal = Expression.Call(Text(nameof(SalesforceText.Equal)), Visit(node.Left), Visit(node.Right));
            return node.NodeType == ExpressionType.Equal ? equal : Expression.Not(equal);
        }

        return base.VisitBinary(node);
    }

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        var instance = Visit(node.Object);
        var arguments = node.Arguments.Select(a => Visit(a)!).ToList();
        var method = node.Method;

        if (method.DeclaringType == typeof(string))
        {
            // Only the overloads without a comparison, or ignoring case (the provider refuses a case-sensitive one).
            bool IgnoringCase(int plain) => arguments.Count == plain
                                            || arguments.Count == plain + 1 && arguments[plain] is ConstantExpression
                                            {
                                                Value: true or StringComparison.OrdinalIgnoreCase or StringComparison.InvariantCultureIgnoreCase
                                                or StringComparison.CurrentCultureIgnoreCase
                                            };

            switch (method.Name)
            {
                case nameof(string.StartsWith) or nameof(string.EndsWith) or nameof(string.Contains)
                    when instance != null && arguments.Count >= 1 && arguments[0].Type == typeof(string) && IgnoringCase(1):
                    return Expression.Call(Text(method.Name), instance, arguments[0]);
                case nameof(string.Equals) when instance != null && arguments.Count >= 1 && arguments[0].Type == typeof(string) && IgnoringCase(1):
                    return Expression.Call(Text(nameof(SalesforceText.Equal)), instance, arguments[0]);
                case nameof(string.Equals) when instance == null && arguments.Count >= 2 && IgnoringCase(2):
                    return Expression.Call(Text(nameof(SalesforceText.Equal)), arguments[0], arguments[1]);
                case nameof(string.Compare) when instance == null && arguments.Count >= 2 && arguments[1].Type == typeof(string) && IgnoringCase(2):
                    return Expression.Call(Text(nameof(SalesforceText.Compare)), arguments[0], arguments[1]);
                case nameof(string.CompareTo) when instance != null && arguments[0].Type == typeof(string):
                    return Expression.Call(Text(nameof(SalesforceText.Compare)), instance, arguments[0]);
            }
        }

        if (method == LikeMethod)
        {
            return Expression.Call(Text(nameof(SalesforceText.Like)), arguments[1], arguments[2]);
        }

        if (method.DeclaringType == typeof(Queryable) || method.DeclaringType == typeof(Enumerable))
        {
            var generic = method.IsGenericMethod ? method.GetGenericArguments() : [];
            var (withComparer, comparer) = method.Name switch
            {
                "OrderBy" or "OrderByDescending" or "ThenBy" or "ThenByDescending" when arguments.Count == 2 && generic[1] == typeof(string)
                    => (typeof(IComparer<string>), (object)StringComparer.OrdinalIgnoreCase),
                // GROUP BY: ignoring the case of ASCII letters only.
                "GroupBy" when arguments.Count == 2 && generic[1] == typeof(string) => (typeof(IEqualityComparer<string>), SalesforceCaseMapping.GroupKeyComparer),
                "Distinct" when arguments.Count == 1 && generic[0] == typeof(string) => (typeof(IEqualityComparer<string>), SalesforceCaseMapping.GroupKeyComparer),
                // IN: as =.
                "Contains" when arguments.Count == 2 && generic[0] == typeof(string) => (typeof(IEqualityComparer<string>), SalesforceCaseMapping.Comparer),
                _ => ((Type?)null, (object?)null)
            };
            if (withComparer != null)
            {
                var overload = method.DeclaringType!.GetMethods()
                    .Single(m => m.Name == method.Name && m.GetParameters().Length == arguments.Count + 1
                                 && m.GetParameters()[^1].ParameterType.IsGenericType
                                 && m.GetParameters()[^1].ParameterType.GetGenericTypeDefinition() == withComparer.GetGenericTypeDefinition()
                                 && m.GetGenericArguments().Length == generic.Length)
                    .MakeGenericMethod(generic);
                return Expression.Call(overload, arguments.Append(Expression.Constant(comparer, withComparer)));
            }
        }

        // list.Contains(text), and array.Contains(text) (C# 14 binds it to MemoryExtensions.Contains of a span): as
        // Enumerable.Contains, ignoring case as IN does.
        var (list, item) = method.Name != nameof(List<string>.Contains) ? (null, null)
            : instance != null && arguments.Count == 1 ? (instance, arguments[0])
            : instance == null && method.DeclaringType == typeof(MemoryExtensions) && arguments.Count == 2 ? (Unspan(arguments[0]), arguments[1])
            : ((Expression?)null, (Expression?)null);
        if (list != null && item!.Type == typeof(string) && list.Type.IsAssignableTo(typeof(IEnumerable<string>)))
        {
            var contains = typeof(Enumerable).GetMethods().Single(m => m.Name == nameof(Enumerable.Contains) && m.GetParameters().Length == 3).MakeGenericMethod(typeof(string));
            return Expression.Call(contains, list, item, Expression.Constant(SalesforceCaseMapping.Comparer, typeof(IEqualityComparer<string>)));
        }

        var call = node.Update(instance, arguments);

        // A method of a null (c.Title.ToUpper()) is null, as a member is.
        return instance is null or ConstantExpression || instance.Type.IsValueType || !CanBeNull(node.Type)
            ? call
            : Expression.Condition(Expression.Equal(instance, Expression.Constant(null, instance.Type)), Expression.Default(node.Type), call);
    }

    protected override Expression VisitUnary(UnaryExpression node)
    {
        // (int?)c.Title.Length: null when the instance is, as on EF Core's providers.
        if (node.NodeType == ExpressionType.Convert && Nullable.GetUnderlyingType(node.Type) == node.Operand.Type
            && node.Operand is MemberExpression { Expression: { } instance } member && instance is not ConstantExpression && CanBeNull(instance.Type))
        {
            var visited = Visit(instance);
            return Expression.Condition(Expression.Equal(visited, Expression.Constant(null, visited.Type)), Expression.Default(node.Type),
                Expression.Convert(member.Update(visited), node.Type));
        }

        return base.VisitUnary(node);
    }

    /// <summary>The array or list a span was made of (<c>op_Implicit(array)</c>), or the expression.</summary>
    private static Expression Unspan(Expression expression)
        => expression switch
        {
            MethodCallExpression { Method.Name: "op_Implicit", Arguments: [var source] } => source,
            UnaryExpression { NodeType: ExpressionType.Convert, Operand: var source } => source,
            _ => expression
        };

    private static bool CanBeNull(Type type) => !type.IsValueType || Nullable.GetUnderlyingType(type) != null;

    private static bool IsNull(Expression expression) => expression is ConstantExpression { Value: null };
}
