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
/// <item><c>.Value</c> of a nullable value is the nullable field itself, as the provider (and EF Core's relational providers)
/// translate it, where LINQ to objects throws for a null: compared (<c>o.Amount.Value &gt; 1</c>, <c>c.Birthdate.Value.Year
/// &gt; 1990</c>) as the nullable value is, tested with <c>Contains</c> (a null isn't in the list), ordered (nulls first) and
/// summed (nulls left out);</item>
/// <item>text compares ignoring case as Salesforce's <c>=</c> and <c>LIKE</c> do (<see cref="SalesforceCaseMapping"/>:
/// full case mapping, <c>Straße</c> = <c>STRASSE</c>): <c>==</c>, <c>!=</c>, <c>Equals</c>,
/// <c>StartsWith</c>/<c>EndsWith</c>/<c>Contains</c> (false for a null), <c>Contains</c> of a list and
/// <c>EF.Functions.Like</c>; <c>GroupBy</c> and <c>Distinct</c> by text ignore the case of ASCII letters only, as
/// <c>GROUP BY</c> does; <c>string.Compare</c>/<c>CompareTo</c> (a null first) and orderings compare as Salesforce
/// orders text (<see cref="SalesforceCollation"/>: ASCII first, its letters ignoring case, then other characters by code
/// point, checked in an <c>en_US</c> org).</item>
/// </list>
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

    public static int Compare(string? left, string? right) => SalesforceCollation.Compare(left, right);

    public static bool StartsWith(string? text, string? value) => text != null && value != null && SalesforceCaseMapping.StartsWith(text, value);

    public static bool EndsWith(string? text, string? value) => text != null && value != null && SalesforceCaseMapping.EndsWith(text, value);

    public static bool Contains(string? text, string? value) => text != null && value != null && SalesforceCaseMapping.Contains(text, value);

    // Of a case conversion (a.Name.ToLower() == "acme"): as LINQ to objects compares the converted text, ordinally (false
    // for a null, as the provider's LIKE).
    public static bool OrdinalStartsWith(string? text, string? value) => text != null && value != null && text.StartsWith(value, StringComparison.Ordinal);

    public static bool OrdinalEndsWith(string? text, string? value) => text != null && value != null && text.EndsWith(value, StringComparison.Ordinal);

    public static bool OrdinalContains(string? text, string? value) => text != null && value != null && text.Contains(value, StringComparison.Ordinal);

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

    private static bool IsCaseConversion(Expression expression)
        => expression is MethodCallExpression { Method.Name: "ToLower" or "ToUpper" or "ToLowerInvariant" or "ToUpperInvariant", Method.DeclaringType: var type }
           && type == typeof(string);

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
        // o.Amount.Value > 1: as o.Amount > 1, lifted (false for a null, != true).
        if (node.NodeType is ExpressionType.Equal or ExpressionType.NotEqual or ExpressionType.LessThan or ExpressionType.LessThanOrEqual
                or ExpressionType.GreaterThan or ExpressionType.GreaterThanOrEqual
            && (Lift(node.Left) ?? Lift(node.Right)) != null)
        {
            var (left, right) = (Lift(node.Left) ?? AsNullable(Visit(node.Left)), Lift(node.Right) ?? AsNullable(Visit(node.Right)));
            return Expression.MakeBinary(node.NodeType, left, right);
        }

        if (node.NodeType is ExpressionType.Equal or ExpressionType.NotEqual && node.Left.Type == typeof(string) && node.Right.Type == typeof(string)
            && !IsNull(node.Left) && !IsNull(node.Right))
        {
            Expression equal = IsCaseConversion(node.Left) || IsCaseConversion(node.Right)
                ? Expression.Equal(Visit(node.Left), Visit(node.Right))
                : Expression.Call(Text(nameof(SalesforceText.Equal)), Visit(node.Left), Visit(node.Right));
            return node.NodeType == ExpressionType.Equal ? equal : Expression.Not(equal);
        }

        return base.VisitBinary(node);
    }

    /// <summary>
    /// Whether an ordering's key is an Id or lookup (a member named <c>Id</c> or ending in <c>Id</c>), also the key of groups
    /// made by one (<c>GroupBy(o =&gt; o.AccountId)...ThenBy(g =&gt; g.Key)</c>).
    /// </summary>
    private static bool ReadsId(Expression keySelector, Expression source)
    {
        static bool IsId(Expression body) => body is MemberExpression { Member.Name: var name } && name.EndsWith("Id", StringComparison.Ordinal);
        if (UnquoteLambda(keySelector) is not { } key)
        {
            return false;
        }

        if (IsId(key.Body))
        {
            return true;
        }

        if (key.Body is not MemberExpression { Member.Name: "Key", Expression: ParameterExpression })
        {
            return false;
        }

        // The GroupBy the groups come from, through the operators between them.
        for (var current = source; current is MethodCallExpression call && call.Arguments.Count > 0; current = call.Arguments[0])
        {
            if (call.Method.Name == "GroupBy" && call.Arguments.Count > 1)
            {
                return UnquoteLambda(call.Arguments[1]) is { } groupKey && IsId(groupKey.Body);
            }
        }

        return false;
    }

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        // OrderBy(o => o.Amount.Value): by the nullable value (nulls first, as Salesforce orders them ascending).
        // Sum(o => o.Amount.Value): of the values, nulls left out.
        if ((node.Method.DeclaringType == typeof(Queryable) || node.Method.DeclaringType == typeof(Enumerable))
            && node.Arguments is [var source, var argument] && UnquoteLambda(argument) is { Body: MemberExpression { Member.Name: "Value", Expression: { } nullable } } lambda
            && Nullable.GetUnderlyingType(nullable.Type) != null)
        {
            if (node.Method.Name is "OrderBy" or "OrderByDescending" or "ThenBy" or "ThenByDescending")
            {
                var key = Expression.Lambda(nullable, lambda.Parameters);
                var ordering = node.Method.GetGenericMethodDefinition().MakeGenericMethod(node.Method.GetGenericArguments()[0], nullable.Type);
                return Visit(Expression.Call(ordering, source, argument is UnaryExpression { NodeType: ExpressionType.Quote } ? Expression.Quote(key) : key));
            }

            if (node.Method.Name == "Sum")
            {
                var values = Expression.Lambda(Expression.Call(nullable, nullable.Type.GetMethod(nameof(Nullable<int>.GetValueOrDefault), Type.EmptyTypes)!), lambda.Parameters);
                return Visit(node.Update(null, [source, argument is UnaryExpression { NodeType: ExpressionType.Quote } ? Expression.Quote(values) : values]));
            }
        }

        // new[] { ... }.Contains(o.Stage.Value): false for a null, which isn't in the list.
        if (node.Method.Name == "Contains" && node.Arguments.Count > 0 && Lift(node.Arguments[^1]) is { } liftedItem)
        {
            return Expression.AndAlso(
                Expression.NotEqual(liftedItem, Expression.Constant(null, liftedItem.Type)),
                node.Update(Visit(node.Object), node.Arguments.Select(a => Visit(a)!)));
        }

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
                // c.Email.ToLower().Contains("x"), without a comparison: as LINQ to objects, of the converted text.
                case nameof(string.StartsWith) or nameof(string.EndsWith) or nameof(string.Contains)
                    when instance != null && arguments.Count == 1 && arguments[0].Type == typeof(string) && IsCaseConversion(node.Object!):
                    return Expression.Call(Text("Ordinal" + method.Name), instance, arguments[0]);
                case nameof(string.StartsWith) or nameof(string.EndsWith) or nameof(string.Contains)
                    when instance != null && arguments.Count >= 1 && arguments[0].Type == typeof(string) && IgnoringCase(1):
                    return Expression.Call(Text(method.Name), instance, arguments[0]);
                // c.FirstName.ToLower().Equals("ana"), string.Equals(c.FirstName.ToLower(), "ana"): as LINQ to objects.
                case nameof(string.Equals) when instance != null && arguments.Count == 1 && arguments[0].Type == typeof(string)
                                                && (IsCaseConversion(node.Object!) || IsCaseConversion(node.Arguments[0])):
                    return Expression.Call(typeof(string).GetMethod(nameof(string.Equals), [typeof(string), typeof(string)])!, instance, arguments[0]);
                case nameof(string.Equals) when instance == null && arguments.Count == 2 && arguments[0].Type == typeof(string) && arguments[1].Type == typeof(string)
                                                && (IsCaseConversion(node.Arguments[0]) || IsCaseConversion(node.Arguments[1])):
                    return Expression.Call(typeof(string).GetMethod(nameof(string.Equals), [typeof(string), typeof(string)])!, arguments[0], arguments[1]);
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
                // Ids and lookups ordinally: SOQL orders them case-sensitively (seen in an org: ...cZAAR before ...cfAAB).
                "OrderBy" or "OrderByDescending" or "ThenBy" or "ThenByDescending" when arguments.Count == 2 && generic[1] == typeof(string)
                    => (typeof(IComparer<string>), ReadsId(node.Arguments[1], node.Arguments[0]) ? StringComparer.Ordinal : (object)SalesforceCollation.Comparer),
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

    /// <summary>
    /// The nullable value an operand is the <c>.Value</c> of (<c>o.Amount.Value</c>, <c>(int)o.Stage.Value</c>, a member
    /// of it: <c>c.Birthdate.Value.Year</c>, null for a null), or null when it isn't one.
    /// </summary>
    private Expression? Lift(Expression operand)
    {
        switch (operand)
        {
            case MemberExpression { Member.Name: "Value", Expression: { } nullable } when Nullable.GetUnderlyingType(nullable.Type) != null:
                return Visit(nullable);
            case UnaryExpression { NodeType: ExpressionType.Convert, Operand: var inner } convert when Lift(inner) is { } lifted:
                return Expression.Convert(lifted, NullableOf(convert.Type));
            case MemberExpression { Expression: MemberExpression { Member.Name: "Value", Expression: { } nullable } value } member
                when Nullable.GetUnderlyingType(nullable.Type) != null && member.Type.IsValueType:
            {
                var visited = Visit(nullable);
                var resultType = NullableOf(member.Type);
                return Expression.Condition(Expression.Equal(visited, Expression.Constant(null, visited.Type)), Expression.Constant(null, resultType),
                    Expression.Convert(member.Update(Expression.Property(visited, "Value")), resultType));
            }
            default:
                return null;
        }
    }

    private static Type NullableOf(Type type)
        => type.IsValueType && Nullable.GetUnderlyingType(type) == null ? typeof(Nullable<>).MakeGenericType(type) : type;

    private static Expression AsNullable(Expression expression)
        => NullableOf(expression.Type) == expression.Type ? expression : Expression.Convert(expression, NullableOf(expression.Type));

    private static LambdaExpression? UnquoteLambda(Expression expression)
        => expression switch
        {
            UnaryExpression { NodeType: ExpressionType.Quote, Operand: LambdaExpression quoted } => quoted,
            LambdaExpression lambda => lambda,
            _ => null
        };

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
