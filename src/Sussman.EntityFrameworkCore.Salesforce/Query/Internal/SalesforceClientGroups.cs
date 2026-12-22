using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;

namespace Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

/// <summary>
/// The operators composed onto the groups of a final <c>GroupBy</c> (see <see cref="Expressions.Internal.SoqlClientGroupsExpression"/>),
/// built as LINQ to Objects over the groups the client makes from the rows.
/// </summary>
public static class SalesforceClientGroups
{
    /// <summary>The element type of a sequence type.</summary>
    public static Type ElementType(Type sequence)
        => new[] { sequence }.Concat(sequence.GetInterfaces())
            .First(t => t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IEnumerable<>)).GetGenericArguments()[0];

    /// <summary><c>Enumerable.<paramref name="name"/></c> applied to <paramref name="source"/> and the other arguments.</summary>
    public static Expression Call(string name, Expression source, params Expression[] arguments)
    {
        var element = ElementType(source.Type);
        var method = typeof(Enumerable).GetMethods(BindingFlags.Public | BindingFlags.Static).Single(m =>
            m.Name == name
            && m.IsGenericMethodDefinition
            && m.GetParameters() is var parameters
            && parameters.Length == arguments.Length + 1
            && parameters.Skip(1).Zip(arguments).All(p => p.First.ParameterType == typeof(int)
                ? p.Second.Type == typeof(int)
                : p.First.ParameterType.IsGenericType && p.First.ParameterType.GetGenericTypeDefinition() == typeof(IComparer<>)
                    ? typeof(IComparer<string>).IsAssignableFrom(p.Second.Type)
                    : p.First.ParameterType.IsGenericType && p.First.ParameterType.GetGenericTypeDefinition() == typeof(Func<,>)
                      && p.Second is LambdaExpression { Parameters.Count: 1 }));
        var typeArguments = method.GetGenericArguments().Length == 1
            ? new[] { element }
            : new[] { element, ((LambdaExpression)arguments[0]).ReturnType };

        // An ordering's source is ordered: ThenBy needs the IOrderedEnumerable OrderBy returned.
        return Expression.Call(method.MakeGenericMethod(typeArguments), [source, ..arguments]);
    }

    /// <summary>
    /// <c>OrderBy</c>, <c>ThenBy</c> (or descending) of the groups by <paramref name="key"/>: text as Salesforce orders it
    /// (<see cref="SalesforceCollation"/>), the same on every machine (not by the current culture); a string picklist whose
    /// values the model lists in <paramref name="picklist"/>'s order (<see cref="Storage.Internal.SalesforcePicklistOrder"/>),
    /// as Salesforce sorts it.
    /// </summary>
    public static Expression Ordering(string method, Expression source, LambdaExpression key, IComparer<string?>? picklist = null)
        => key.ReturnType == typeof(string)
            ? Call(method, source, key, Expression.Constant(picklist ?? SalesforceCollation.Comparer, typeof(IComparer<string>)))
            : Call(method, source, key);

    /// <summary>
    /// The text stored for an enum mapped to a text field: its value converter's, or its picklist value
    /// (<see cref="SalesforcePicklist.ToStoreValue"/>); null for a null. The groups ordered by such a key are ordered by it,
    /// as Salesforce orders the field.
    /// </summary>
    public static string? StoredText(object? value, ValueConverter? converter)
        => value == null ? null
            : converter != null ? converter.ConvertToProvider(value) as string
            : SalesforcePicklist.ToStoreValue((Enum)value);

    /// <summary>The method <see cref="StoredText"/>.</summary>
    public static readonly MethodInfo StoredTextMethod = typeof(SalesforceClientGroups).GetMethod(nameof(StoredText))!;

    /// <summary>
    /// <c>Min</c> or <c>Max</c> (<paramref name="name"/>) of <paramref name="source"/>'s values of an enum mapped to a text
    /// field (<paramref name="selector"/>), by the text stored for them (<see cref="StoredText"/>), as Salesforce orders
    /// the field: a sequence of the one result converted to <paramref name="resultType"/>.
    /// </summary>
    public static Expression StoredTextAggregate(string name, Expression source, LambdaExpression selector, ValueConverter? converter, Type resultType)
    {
        var values = Call(nameof(Enumerable.Select), source, selector);
        Expression value = Expression.Call(
            MinOrMaxByStoredTextMethod.MakeGenericMethod(selector.ReturnType),
            values, Expression.Constant(converter, typeof(ValueConverter)), Expression.Constant(name == nameof(Enumerable.Max)));
        return Single(value.Type == resultType ? value : Expression.Convert(value, resultType));
    }

    /// <summary>
    /// The least (or, with <paramref name="max"/>, greatest) of <paramref name="values"/> by the text stored for them,
    /// the first of those that tie, with LINQ's semantics otherwise: nulls are skipped, and with none left the result is
    /// null for a nullable type, while a non-nullable one throws.
    /// </summary>
    public static T MinOrMaxByStoredText<T>(IEnumerable<T> values, ValueConverter? converter, bool max)
    {
        var found = false;
        var best = default(T)!;
        string? bestText = null;
        foreach (var value in values)
        {
            if (value == null)
            {
                continue;
            }

            var text = StoredText(value, converter);
            if (!found || SalesforceCollation.Compare(text, bestText) is var comparison && (max ? comparison > 0 : comparison < 0))
            {
                (found, best, bestText) = (true, value, text);
            }
        }

        return found || default(T) == null ? best : throw new InvalidOperationException("Sequence contains no elements");
    }

    private static readonly MethodInfo MinOrMaxByStoredTextMethod = typeof(SalesforceClientGroups).GetMethod(nameof(MinOrMaxByStoredText))!;

    /// <summary>A single value as a sequence of it, the result of <c>Count</c>, <c>Any</c> or <c>All</c> of the groups.</summary>
    public static Expression Single(Expression value) => Expression.NewArrayInit(value.Type, value);

    /// <summary>
    /// <c>Sum</c>, <c>Average</c>, <c>Min</c> or <c>Max</c> (<paramref name="name"/>) of <paramref name="source"/>, of
    /// <paramref name="selector"/>'s values or its own, as a sequence of the one result converted to
    /// <paramref name="resultType"/>; LINQ to Objects' semantics (<c>Max</c> of no values throws unless the type is
    /// nullable). Text's <c>Min</c> and <c>Max</c> compare as the groups are ordered (<see cref="SalesforceCollation"/>). Null when
    /// <c>Enumerable</c> has no such aggregate of the values' type.
    /// </summary>
    public static Expression? Aggregate(string name, Expression source, LambdaExpression? selector, Type resultType)
    {
        if ((selector?.ReturnType ?? ElementType(source.Type)) == typeof(string) && name is nameof(Enumerable.Min) or nameof(Enumerable.Max))
        {
            var texts = selector == null ? source : Call(nameof(Enumerable.Select), source, selector);
            var withComparer = Methods(name, 2).Single(m => m.IsGenericMethodDefinition
                                                           && m.GetParameters()[1].ParameterType.IsGenericType
                                                           && m.GetParameters()[1].ParameterType.GetGenericTypeDefinition() == typeof(IComparer<>));
            return Result(Expression.Call(
                withComparer.MakeGenericMethod(typeof(string)), texts, Expression.Constant(SalesforceCollation.Comparer, typeof(IComparer<string>))));
        }

        var element = ElementType(source.Type);
        MethodInfo? method;
        if (selector == null)
        {
            // Max(IEnumerable<int>), else Max<T>(IEnumerable<T>).
            method = Methods(name, 1).FirstOrDefault(m => !m.IsGenericMethodDefinition && m.GetParameters()[0].ParameterType == typeof(IEnumerable<>).MakeGenericType(element))
                     ?? (name is nameof(Enumerable.Min) or nameof(Enumerable.Max) && Comparable(element)
                         ? Methods(name, 1).Single(m => m.IsGenericMethodDefinition).MakeGenericMethod(element)
                         : null);
            return method == null ? null : Result(Expression.Call(method, source));
        }

        // Max<T>(IEnumerable<T>, Func<T, int>), else Max<T, TResult>(IEnumerable<T>, Func<T, TResult>).
        var selectors = Methods(name, 2).Where(m => m.IsGenericMethodDefinition
                                                    && m.GetParameters()[1].ParameterType is { IsGenericType: true } func
                                                    && func.GetGenericTypeDefinition() == typeof(Func<,>)).ToList();
        method = selectors.FirstOrDefault(m => m.GetGenericArguments().Length == 1 && m.GetParameters()[1].ParameterType.GetGenericArguments()[1] == selector.ReturnType)
                     ?.MakeGenericMethod(element)
                 ?? (name is nameof(Enumerable.Min) or nameof(Enumerable.Max) && Comparable(selector.ReturnType)
                     ? selectors.Single(m => m.GetGenericArguments().Length == 2).MakeGenericMethod(element, selector.ReturnType)
                     : null);
        return method == null ? null : Result(Expression.Call(method, source, selector));

        Expression Result(Expression value) => Single(value.Type == resultType ? value : Expression.Convert(value, resultType));

        // Min and Max compare the values: they must be comparable (not groups, entities or anonymous objects).
        static bool Comparable(Type type)
        {
            var value = Nullable.GetUnderlyingType(type) ?? type;
            return typeof(IComparable).IsAssignableFrom(value) || typeof(IComparable<>).MakeGenericType(value).IsAssignableFrom(value);
        }

        static IEnumerable<MethodInfo> Methods(string name, int parameters)
            => typeof(Enumerable).GetMethods(BindingFlags.Public | BindingFlags.Static).Where(m => m.Name == name && m.GetParameters().Length == parameters);
    }

    /// <summary>A type as C# writes it (<c>IGrouping&lt;string, Account&gt;</c>), for messages.</summary>
    public static string DisplayName(Type type)
    {
        if (Nullable.GetUnderlyingType(type) is { } underlying)
        {
            return DisplayName(underlying) + "?";
        }

        if (type.IsGenericType && !type.Name.StartsWith("<>", StringComparison.Ordinal))
        {
            return type.Name[..type.Name.IndexOf('`')] + "<" + string.Join(", ", type.GetGenericArguments().Select(DisplayName)) + ">";
        }

        return type.Name.StartsWith("<>", StringComparison.Ordinal) ? "an anonymous type" : type.Name;
    }

    /// <summary>
    /// <c>ElementAt(index)</c>/<c>ElementAtOrDefault(index)</c> of the groups, as the one group at <paramref name="index"/>
    /// or none: a negative index throws for <c>ElementAt</c> as LINQ's does, and is none for <c>ElementAtOrDefault</c>.
    /// </summary>
    public static IEnumerable<T> At<T>(IEnumerable<T> source, int index, bool orDefault)
        => index >= 0 ? source.Skip(index).Take(1)
            : orDefault ? []
            : throw new ArgumentOutOfRangeException(nameof(index), index, "ElementAt's index can't be negative.");

    /// <summary><see cref="At{T}"/>.</summary>
    public static readonly MethodInfo AtMethod = typeof(SalesforceClientGroups).GetMethod(nameof(At))!;

    /// <summary>
    /// Whether a condition on a group's key evaluates over the rows in SOQL as the client evaluates it over the groups:
    /// <c>==</c>, <c>!=</c> and <c>Equals</c> (text ignoring case both ways), <c>StartsWith</c>/<c>EndsWith</c>/<c>Contains</c>
    /// of text (ignoring case, false for a null), null checks, ranges of numbers, dates and checkboxes, text compared with
    /// <c>string.Compare</c>/<c>CompareTo</c> and 0 (<paramref name="isText"/>: not Ids, lookups or picklists; a range as
    /// Salesforce orders text, <see cref="SalesforceCollation"/>, and a key's rows differ at most in the case of ASCII
    /// letters, which it ignores; <c>== 0</c> as <c>=</c>), with <c>&amp;&amp;</c>, <c>||</c> and <c>!</c>. Not other
    /// methods, which stay on the client.
    /// </summary>
    public static bool SameInSoql(LambdaExpression predicate, Func<Expression, bool> isText)
    {
        var checker = new SoqlSemanticsChecker(isText);
        checker.Visit(predicate.Body);
        return checker.Same;
    }

    private sealed class SoqlSemanticsChecker(Func<Expression, bool> isText) : ExpressionVisitor
    {
        public bool Same { get; private set; } = true;

        public override Expression? Visit(Expression? node)
        {
            if (!Same || node == null)
            {
                return node;
            }

            // string.Compare(g.Key, "M") > 0: a range (or = / !=) of text, the same in SOQL; not of Ids or picklists.
            if (node is BinaryExpression comparison && TextComparison(comparison) is var (first, second, _))
            {
                Same = IsTextComparison(first, second, isText);
                Visit(first);
                Visit(second);
                return node;
            }

            switch (node)
            {
                case BinaryExpression { NodeType: ExpressionType.AndAlso or ExpressionType.OrElse or ExpressionType.Equal or ExpressionType.NotEqual }:
                case UnaryExpression { NodeType: ExpressionType.Not or ExpressionType.Convert or ExpressionType.ConvertChecked }:
                case MemberExpression or ParameterExpression or ConstantExpression or QueryParameterExpression:
                    break;
                case BinaryExpression { NodeType: ExpressionType.LessThan or ExpressionType.LessThanOrEqual or ExpressionType.GreaterThan or ExpressionType.GreaterThanOrEqual } range:
                    Same = Ranged(range.Left.Type) && Ranged(range.Right.Type);
                    break;
                case MethodCallExpression { Method: { DeclaringType: var type, Name: var name } } call when type == typeof(string):
                    Same = name switch
                    {
                        nameof(string.Equals) => call.Arguments.All(a => a.Type == typeof(string)),
                        nameof(string.StartsWith) or nameof(string.EndsWith) or nameof(string.Contains)
                            => call is { Object: not null, Arguments: [{ Type: var argument }] } && argument == typeof(string),
                        _ => false
                    };
                    break;
                default:
                    Same = false;
                    break;
            }

            return Same ? base.Visit(node) : node;
        }

        protected override Expression VisitExtension(Expression node) => node;

        // Numbers, dates, times and checkboxes order the same in SOQL and LINQ; text and enums (picklists) don't.
        private static bool Ranged(Type type)
        {
            var value = Nullable.GetUnderlyingType(type) ?? type;
            return value != typeof(string) && !value.IsEnum && (value.IsPrimitive || value == typeof(decimal) || value == typeof(DateTime)
                || value == typeof(DateTimeOffset) || value == typeof(DateOnly) || value == typeof(TimeOnly));
        }
    }

    /// <summary>
    /// The text compared by <c>string.Compare(x, y) op 0</c> or <c>x.CompareTo(y) op 0</c> (or <c>0 op ...</c>, the
    /// operator then mirrored), as SOQL translates them, or null.
    /// </summary>
    private static (Expression First, Expression Second, ExpressionType Operator)? TextComparison(BinaryExpression comparison)
    {
        if (comparison.NodeType is not (ExpressionType.Equal or ExpressionType.NotEqual or ExpressionType.LessThan or ExpressionType.LessThanOrEqual
            or ExpressionType.GreaterThan or ExpressionType.GreaterThanOrEqual))
        {
            return null;
        }

        static bool IsZero(Expression e) => e is ConstantExpression { Value: 0 };
        if (IsZero(comparison.Right) && comparison.Left is MethodCallExpression left && SalesforceClientText.CompareOperands(left) is var (a, b))
        {
            return (a, b, comparison.NodeType);
        }

        if (IsZero(comparison.Left) && comparison.Right is MethodCallExpression right && SalesforceClientText.CompareOperands(right) is var (c, d))
        {
            return (c, d, comparison.NodeType switch
            {
                ExpressionType.LessThan => ExpressionType.GreaterThan,
                ExpressionType.LessThanOrEqual => ExpressionType.GreaterThanOrEqual,
                ExpressionType.GreaterThan => ExpressionType.LessThan,
                ExpressionType.GreaterThanOrEqual => ExpressionType.LessThanOrEqual,
                var same => same
            });
        }

        return null;
    }

    // A comparison of text fields (isText: not Ids, lookups or picklists) with each other or with values.
    private static bool IsTextComparison(Expression first, Expression second, Func<Expression, bool> isText)
    {
        static bool IsValue(Expression e) => e is ConstantExpression or QueryParameterExpression;
        return (isText(first) || IsValue(first)) && (isText(second) || IsValue(second)) && !(IsValue(first) && IsValue(second));
    }

    /// <summary>Whether <paramref name="result"/> (over the groups) only filters and orders them: a key filter can then run before them.</summary>
    public static bool OnlyFiltersAndOrders(LambdaExpression result)
    {
        var current = result.Body;
        while (current is MethodCallExpression { Method.DeclaringType: var type, Method.Name: var name, Arguments: [var source, ..] }
               && type == typeof(Enumerable)
               && name is nameof(Enumerable.Where) or nameof(Enumerable.OrderBy) or nameof(Enumerable.OrderByDescending)
                   or nameof(Enumerable.ThenBy) or nameof(Enumerable.ThenByDescending))
        {
            current = source;
        }

        return current == result.Parameters[0];
    }

    /// <summary>Whether <paramref name="result"/> (over the groups) orders them (<c>OrderBy</c>, <c>OrderByDescending</c>).</summary>
    public static bool Orders(LambdaExpression result)
    {
        for (var current = result.Body; current is MethodCallExpression call && call.Arguments.Count > 0; current = call.Arguments[0])
        {
            if (call.Method.DeclaringType == typeof(Enumerable) && call.Method.Name is nameof(Enumerable.OrderBy) or nameof(Enumerable.OrderByDescending))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether <paramref name="lambda"/>, over a group, reads only its key (<c>g =&gt; g.Key == "Tech"</c>).</summary>
    public static bool ReadsOnlyKey(LambdaExpression lambda, Type groupingType)
    {
        var finder = new ElementReadFinder(groupingType);
        finder.Visit(lambda.Body);
        return !finder.Found;
    }

    /// <summary>
    /// The lambda of an operator over the groups, for LINQ to Objects: text compared with <c>==</c>, <c>!=</c> or
    /// <c>Equals</c> ignoring case as SOQL's <c>=</c> does, also in <c>HAVING</c> (<see cref="SalesforceCaseMapping"/>: so
    /// <c>g.Key == "Acme"</c> matches the group of <c>ACME</c>, and <c>g.Key == "STRASSE"</c> the group of <c>Straße</c>),
    /// and <c>StartsWith</c>, <c>EndsWith</c> and <c>Contains</c> of text the same way and false for a null (as SOQL's
    /// LIKE, in a group filter). Null, with the reason, for what LINQ to Objects can't evaluate over the
    /// materialized rows: a query, a function only translated to SOQL, a navigation (not loaded with the rows).
    /// </summary>
    public static LambdaExpression? Prepare(LambdaExpression lambda, IModel model, Func<Expression, bool> isText, out string? problem)
    {
        var rewriter = new LambdaRewriter(model, isText);
        var rewritten = (LambdaExpression)rewriter.Visit(lambda);
        problem = rewriter.Problem;
        return problem == null ? rewritten : null;
    }

    /// <summary>
    /// Whether the result reads the groups' elements (not only their keys): when it doesn't, the rows are read for the
    /// key alone.
    /// </summary>
    public static bool ReadsElements(LambdaExpression result, Type groupingType)
    {
        if (ElementType(result.ReturnType) == groupingType)
        {
            return true;
        }

        var finder = new ElementReadFinder(groupingType);
        finder.Visit(result.Body);
        return finder.Found;
    }

    /// <summary>The body of <paramref name="lambda"/>, over a group, with its key (<c>g.Key</c>) replaced by <paramref name="key"/>.</summary>
    public static Expression ReplaceKey(LambdaExpression lambda, Expression key)
        => new KeyReplacer(lambda.Parameters[0], key).Visit(lambda.Body);

    private sealed class KeyReplacer(ParameterExpression group, Expression key) : ExpressionVisitor
    {
        protected override Expression VisitMember(MemberExpression node)
            => node is { Member.Name: nameof(IGrouping<object, object>.Key) } && node.Expression == group ? key : base.VisitMember(node);
    }

    private static readonly HashSet<string> Aggregates =
        [nameof(Enumerable.Count), nameof(Enumerable.LongCount), nameof(Enumerable.Sum), nameof(Enumerable.Min), nameof(Enumerable.Max), nameof(Enumerable.Average)];

    /// <summary>
    /// Whether a selector of a group (<c>g =&gt; new { g.Key, Names = g.Select(...).ToList() }</c>) reads its elements other
    /// than through an aggregate of them (<c>g.Count()</c>, <c>g.Sum(a =&gt; a.Amount)</c>), which SOQL's GROUP BY may compute.
    /// </summary>
    public static bool ReadsElementsBeyondAggregates(LambdaExpression selector)
    {
        var finder = new ElementReadFinder(selector.Parameters[0].Type, skipAggregates: true);
        finder.Visit(selector.Body);
        return finder.Found;
    }

    private sealed class ElementReadFinder(Type groupingType, bool skipAggregates = false) : ExpressionVisitor
    {
        public bool Found { get; private set; }

        // A lambda's own parameters are declared, not read.
        protected override Expression VisitLambda<T>(Expression<T> node)
        {
            Visit(node.Body);
            return node;
        }

        protected override Expression VisitMember(MemberExpression node)
            => node is { Member.Name: nameof(IGrouping<object, object>.Key), Expression: ParameterExpression parameter } && parameter.Type == groupingType
                ? node
                : base.VisitMember(node);

        protected override Expression VisitParameter(ParameterExpression node)
        {
            Found |= node.Type == groupingType;
            return node;
        }

        // An aggregate of the group (g.Count(), g.AsQueryable().Sum(a => a.Amount)), when skipping them: its own lambdas only.
        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (skipAggregates && (node.Method.DeclaringType == typeof(Enumerable) || node.Method.DeclaringType == typeof(Queryable))
                && Aggregates.Contains(node.Method.Name) && node.Arguments.Count > 0 && IsGroup(node.Arguments[0]))
            {
                foreach (var argument in node.Arguments.Skip(1))
                {
                    Visit(argument);
                }

                return node;
            }

            return base.VisitMethodCall(node);
        }

        private bool IsGroup(Expression expression)
            => expression switch
            {
                ParameterExpression parameter => parameter.Type == groupingType,
                UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.Quote } unary => IsGroup(unary.Operand),
                MethodCallExpression { Method.Name: nameof(Queryable.AsQueryable), Arguments: [var source] } => IsGroup(source),
                _ => false
            };
    }

    private sealed class LambdaRewriter(IModel model, Func<Expression, bool> isText) : ExpressionVisitor
    {

        public string? Problem { get; private set; }

        protected override Expression VisitBinary(BinaryExpression node)
        {
            // string.Compare(a, b) op 0, a.CompareTo(b) op 0 of text (not Ids, lookups or picklists, which stay .NET's): a
            // range as Salesforce orders text (SalesforceCollation, a null first), as the groups are ordered and SOQL's ranges
            // compare; == 0 and != 0 as SOQL's = compares text (full case mapping), as the same filter sent as SOQL does.
            if (TextComparison(node) is var (first, second, op) && IsTextComparison(first, second, isText))
            {
                var (left, right) = (Visit(first), Visit(second));
                return op switch
                {
                    ExpressionType.Equal => Folded(first, second, IgnoringCase(left, right)),
                    ExpressionType.NotEqual => Expression.Not(Folded(first, second, IgnoringCase(left, right))),
                    _ => Expression.MakeBinary(op, Expression.Call(SalesforceClientText.CollationCompareMethod, left, right), Expression.Constant(0))
                };
            }

            if (node.NodeType is ExpressionType.Equal or ExpressionType.NotEqual && node.Left.Type == typeof(string) && node.Right.Type == typeof(string))
            {
                var equal = Folded(node.Left, node.Right, IgnoringCase(Visit(node.Left), Visit(node.Right)));
                return node.NodeType == ExpressionType.Equal ? equal : Expression.Not(equal);
            }

            return base.VisitBinary(node);
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            // a.Equals(b), string.Equals(a, b), also with a comparison ignoring case (as SOQL translates it): ignoring case as
            // Salesforce does (null-safe, as == is). A case-sensitive comparison stays .NET's.
            if (node.Method.DeclaringType == typeof(string) && node.Method.Name == nameof(string.Equals) && IgnoresCase(node))
            {
                if (node is { Object: { } instance, Arguments: [{ Type: var argumentType } argument, ..] } && argumentType == typeof(string))
                {
                    return WithoutComparison(node) ? Folded(instance, argument, IgnoringCase(Visit(instance), Visit(argument))) : IgnoringCase(Visit(instance), Visit(argument));
                }

                if (node is { Object: null, Arguments: [var first, var second, ..] } && first.Type == typeof(string) && second.Type == typeof(string))
                {
                    return WithoutComparison(node) ? Folded(first, second, IgnoringCase(Visit(first), Visit(second))) : IgnoringCase(Visit(first), Visit(second));
                }
            }

            // a.Name.StartsWith("x"): null-safe and ignoring case as Salesforce does, as LIKE 'x%' (false for a null, as for
            // the null key's group).
            if (node.Method.DeclaringType == typeof(string)
                && node.Method.Name is nameof(string.StartsWith) or nameof(string.EndsWith) or nameof(string.Contains)
                && node is { Object: { } text, Arguments: [{ Type: var patternType } pattern, ..] } && patternType == typeof(string)
                && IgnoresCase(node))
            {
                var kind = node.Method.Name switch
                {
                    nameof(string.StartsWith) => Expressions.Internal.SoqlLikeKind.StartsWith,
                    nameof(string.EndsWith) => Expressions.Internal.SoqlLikeKind.EndsWith,
                    _ => Expressions.Internal.SoqlLikeKind.Contains
                };
                var like = Expression.Call(SalesforceClientText.IsLikeMethod, Visit(text), Visit(pattern), Expression.Constant(kind));
                return WithoutComparison(node) && SoqlTranslator.CaseConversion(text) is (_, var lower, _)
                    ? Expression.AndAlso(SoqlTranslator.IsFolded(Visit(pattern), lower), like)
                    : like;
            }

            // c.Name.ToLower() of a null is null, as a field's is in SOQL (where LINQ to objects throws).
            if (node is { Method.Name: nameof(string.ToLower) or nameof(string.ToUpper) or nameof(string.ToLowerInvariant) or nameof(string.ToUpperInvariant), Object: { } converted }
                && node.Method.DeclaringType == typeof(string))
            {
                var visited = Visit(converted);
                return Expression.Condition(
                    Expression.Equal(visited, Expression.Constant(null, typeof(string))),
                    Expression.Constant(null, typeof(string)),
                    node.Update(visited, node.Arguments.Select(a => Visit(a)!)));
            }

            var declaringType = node.Method.DeclaringType;
            if (declaringType == typeof(Queryable) && node.Method.Name != nameof(Queryable.AsQueryable))
            {
                // g.AsQueryable().Count(), as EF Core writes g.Count(): LINQ to Objects' Count of the elements.
                var source = node.Arguments[0] is MethodCallExpression { Method.Name: nameof(Queryable.AsQueryable), Arguments: [var elements] } asQueryable
                             && asQueryable.Method.DeclaringType == typeof(Queryable)
                    ? Visit(elements)
                    : Visit(node.Arguments[0]);
                if (!typeof(IQueryable).IsAssignableFrom(source.Type) && EnumerableEquivalent(node.Method) is { } method)
                {
                    return Expression.Call(
                        method,
                        [source, ..node.Arguments.Skip(1).Select(a => Visit(a is UnaryExpression { NodeType: ExpressionType.Quote } quote ? quote.Operand : a))]);
                }

                Problem ??= $"it reads another query ({node.Method.Name}), which can't run there";
                return node;
            }
            else if (declaringType?.Assembly == typeof(EF).Assembly || declaringType?.Assembly == typeof(SalesforceDbFunctionsExtensions).Assembly)
            {
                Problem ??= $"'{declaringType.Name}.{node.Method.Name}' is only translated to SOQL";
            }

            return base.VisitMethodCall(node);
        }

        protected override Expression VisitMember(MemberExpression node)
        {
            if (node.Expression != null
                && model.FindEntityType(node.Expression.Type) is { } entityType
                && (entityType.FindNavigation(node.Member.Name) != null || entityType.FindSkipNavigation(node.Member.Name) != null))
            {
                Problem ??= $"the navigation '{entityType.DisplayName()}.{node.Member.Name}' isn't loaded with the rows";
            }

            return base.VisitMember(node);
        }

        protected override Expression VisitExtension(Expression node)
        {
            if (node is not QueryParameterExpression)
            {
                Problem ??= $"'{node}' can't be evaluated there";
            }

            return node;
        }

        // Queryable.Count<T>(IQueryable<T>, Expression<Func<T, bool>>) => Enumerable.Count<T>(IEnumerable<T>, Func<T, bool>).
        private static MethodInfo? EnumerableEquivalent(MethodInfo queryable)
        {
            var definition = queryable.IsGenericMethod ? queryable.GetGenericMethodDefinition() : queryable;
            var signature = Signature(definition, fromQueryable: true);
            var method = typeof(Enumerable).GetMethods(BindingFlags.Public | BindingFlags.Static).FirstOrDefault(m =>
                m.Name == definition.Name
                && m.IsGenericMethodDefinition == definition.IsGenericMethodDefinition
                && (!m.IsGenericMethodDefinition || m.GetGenericArguments().Length == definition.GetGenericArguments().Length)
                && Signature(m, fromQueryable: false) == signature);
            return method is { IsGenericMethodDefinition: true } ? method.MakeGenericMethod(queryable.GetGenericArguments()) : method;
        }

        private static string Signature(MethodInfo method, bool fromQueryable)
            => string.Join(",", method.GetParameters().Select(p => TypeName(p.ParameterType, fromQueryable)));

        private static string TypeName(Type type, bool fromQueryable)
        {
            if (type.IsGenericParameter)
            {
                return "!" + type.GenericParameterPosition;
            }

            if (!type.IsGenericType)
            {
                return type.FullName ?? type.Name;
            }

            var definition = type.GetGenericTypeDefinition();
            if (fromQueryable)
            {
                if (definition == typeof(Expression<>))
                {
                    return TypeName(type.GetGenericArguments()[0], fromQueryable);
                }

                definition = definition == typeof(IQueryable<>) ? typeof(IEnumerable<>)
                    : definition == typeof(IOrderedQueryable<>) ? typeof(IOrderedEnumerable<>)
                    : definition;
            }

            return definition.FullName + "[" + string.Join(",", type.GetGenericArguments().Select(a => TypeName(a, fromQueryable))) + "]";
        }

        // Without a comparison after the text arguments, or with a constant one ignoring case (what SOQL translates).
        private static bool IgnoresCase(MethodCallExpression call)
            => call.Arguments.SkipWhile(a => a.Type == typeof(string)).ToList() is var rest
               && (rest.Count == 0
                   || rest is [ConstantExpression { Value: StringComparison.OrdinalIgnoreCase or StringComparison.InvariantCultureIgnoreCase
                       or StringComparison.CurrentCultureIgnoreCase }]);

        // Without a StringComparison argument (under one ignoring case, a case conversion changes nothing).
        private static bool WithoutComparison(MethodCallExpression call) => call.Arguments.All(a => a.Type != typeof(StringComparison));

        // c.Name.ToLower() == value, as SOQL translates it: equal only when the value is in the case the conversion leaves
        // text in (a.Name.ToLower() == "Acme" holds for no row), then as SOQL's = compares text.
        private Expression Folded(Expression left, Expression right, Expression equal)
        {
            if (SoqlTranslator.CaseConversion(left) is (_, var leftLower, _))
            {
                equal = Expression.AndAlso(SoqlTranslator.IsFolded(Visit(right), leftLower), equal);
            }

            if (SoqlTranslator.CaseConversion(right) is (_, var rightLower, _))
            {
                equal = Expression.AndAlso(SoqlTranslator.IsFolded(Visit(left), rightLower), equal);
            }

            return equal;
        }

        // As SOQL's = (and HAVING's) compares text: ignoring case with full case mapping, a null equal only to a null.
        private static Expression IgnoringCase(Expression left, Expression right)
            => Expression.Call(SalesforceClientText.AreEqualMethod, left, right);
    }
}
