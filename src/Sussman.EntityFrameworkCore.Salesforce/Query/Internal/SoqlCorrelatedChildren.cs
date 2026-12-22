using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;

namespace Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

/// <summary>
/// A child relationship read in a projection whose filter, projection or aggregate reads the enclosing row's fields
/// (<c>a.Contacts.Count(c =&gt; c.CreatedDate &gt; a.CreatedDate)</c>, <c>a.Contacts.Where(c =&gt; c.OwnerId == a.OwnerId)</c>,
/// <c>a.Contacts.Select(c =&gt; new { c.LastName, a.Name })</c>). SOQL compares a field only with a value, also in a child
/// subquery (checked in an org: <c>(SELECT Id FROM Contacts WHERE OwnerId = Account.OwnerId)</c> is a MALFORMED_QUERY),
/// so the child subquery reads the children without those parts, selecting the child fields they use, and they're
/// applied to each row's children on the client, with the enclosing row's fields read from the row.
/// </summary>
/// <remarks>
/// The operators before the first one that reads the enclosing row stay in the subquery, and so do the filters and
/// orderings that don't read it while only filters are applied on the client (they commute with them). From a
/// <c>Select</c>, <c>Skip</c> or <c>Take</c> after a client filter on, the operators are applied on the client. A
/// condition evaluated on the client compares only what it compares as Salesforce would (Ids with Ids, checkboxes,
/// whole numbers, dates and date/times, and null checks), as LINQ to Objects evaluates it: text (Salesforce compares it
/// case-insensitively, by the org's collation), fractional numbers (currency fields compare converted amounts in
/// multi-currency orgs), picklists and values with a converter are refused, and so is an ordering by the enclosing
/// row's field. With <c>CompareTextOnClient</c>, text and picklists are compared too, with <c>==</c>, <c>!=</c>,
/// <c>Equals</c>, <c>StartsWith</c>, <c>EndsWith</c> and <c>Contains</c>, as <see cref="SalesforceClientText"/> does,
/// and text's ranges (<c>string.Compare</c>, <c>CompareTo</c>) as Salesforce orders text (<see cref="SalesforceCollation"/>);
/// not the ranges of picklists or Ids.
/// </remarks>
internal static class SoqlCorrelatedChildren
{
    /// <summary>The read rewritten into a child subquery and client operators over its rows, or why it can't be.</summary>
    public sealed record Result(Expression? Rewritten, string? Error);

    private static readonly HashSet<string> Aggregates =
    [
        nameof(Queryable.Count), nameof(Queryable.LongCount), nameof(Queryable.Any), nameof(Queryable.All),
        nameof(Queryable.Sum), nameof(Queryable.Min), nameof(Queryable.Max), nameof(Queryable.Average)
    ];

    private static readonly HashSet<string> Elements =
    [
        nameof(Queryable.First), nameof(Queryable.FirstOrDefault), nameof(Queryable.Single), nameof(Queryable.SingleOrDefault),
        nameof(Queryable.Last), nameof(Queryable.LastOrDefault), nameof(Queryable.ElementAt), nameof(Queryable.ElementAtOrDefault)
    ];

    private static readonly HashSet<string> Orderings =
    [
        nameof(Queryable.OrderBy), nameof(Queryable.OrderByDescending), nameof(Queryable.ThenBy), nameof(Queryable.ThenByDescending)
    ];

    /// <summary>
    /// The read of <paramref name="node"/> (an aggregate, element or <c>ToList</c> of a child query) rewritten, null when
    /// it doesn't read the enclosing row (or isn't a child query), or the reason it can't be read.
    /// </summary>
    /// <param name="node">The terminal operator over the child query.</param>
    /// <param name="enclosing">The enclosing query's entity type.</param>
    /// <param name="startsFromChildObject">Whether a query starts from an object of one of the enclosing object's child relationships.</param>
    /// <param name="compareText">Whether text is compared on the client (<c>CompareTextOnClient</c>).</param>
    public static Result? Rewrite(
        MethodCallExpression node, IEntityType enclosing, Func<Expression, bool> startsFromChildObject, bool compareText = false)
    {
        var name = node.Method.Name;
        var isSequence = name is nameof(Enumerable.ToList) or nameof(Enumerable.ToArray) or nameof(Enumerable.AsEnumerable)
                         && node.Method.DeclaringType == typeof(Enumerable);
        if (!node.Method.IsGenericMethod
            || (node.Method.DeclaringType != typeof(Queryable) && node.Method.DeclaringType != typeof(Enumerable))
            || (!isSequence && !Aggregates.Contains(name) && !Elements.Contains(name))
            || node.Arguments.Count == 0
            || !typeof(IQueryable).IsAssignableFrom(node.Arguments[0].Type)
            || !startsFromChildObject(node.Arguments[0]))
        {
            return null;
        }

        // The query's operators, from its root.
        var operators = new List<MethodCallExpression>();
        var source = node.Arguments[0];
        while (source is MethodCallExpression { Arguments.Count: > 0 } call && call.Method.DeclaringType == typeof(Queryable))
        {
            operators.Insert(0, call);
            source = call.Arguments[0];
        }

        // A child relationship's query starts with its correlation with the enclosing row (a.Id == c.AccountId); other
        // queries of the child object aren't child subqueries.
        if (source is not EntityQueryRootExpression root
            || !operators.Any(o => o.Method.Name == nameof(Queryable.Where) && Lambda(o.Arguments[1]) is { } filter && Conjuncts(filter.Body).Any(IsCorrelation))
            || !ReadsEnclosingRow(node))
        {
            return null;
        }

        var model = enclosing.Model;
        // The relationship the query is correlated by (of the lookup its correlation compares, of several to the parent).
        var relationship = operators
            .Where(o => o.Method.Name == nameof(Queryable.Where))
            .SelectMany(o => Lambda(o.Arguments[1]) is { } filter ? Conjuncts(filter.Body).Where(IsCorrelation) : [])
            .Select(c => CorrelatedForeignKey(c, root.EntityType, enclosing)?.PrincipalToDependent)
            .FirstOrDefault(n => n != null) is { } navigation
            ? navigation.GetSalesforceChildRelationshipName()
            : root.EntityType.DisplayName();
        var context = new Context(model, enclosing, root.EntityType, relationship, compareText);

        Expression server = root;
        var client = new List<(string Method, Expression[] Arguments)>();
        var onlyFilters = true;
        var ordered = false;

        // Count(c => ...), First(c => ...) and the like filter the children first.
        var terminalArguments = node.Arguments.Skip(1).ToArray();
        var elementType = node.Method.GetGenericArguments()[0];
        if ((name is nameof(Queryable.Count) or nameof(Queryable.LongCount) or nameof(Queryable.Any) || Elements.Contains(name))
            && terminalArguments is [var terminalLambda] && Lambda(terminalLambda) is { } terminalPredicate
            && terminalPredicate.ReturnType == typeof(bool) && terminalPredicate.Parameters.Count == 1)
        {
            operators.Add(Expression.Call(QueryableMethods.Where.MakeGenericMethod(elementType), node.Arguments[0], Expression.Quote(terminalPredicate)));
            terminalArguments = [];
        }

        for (var i = 0; i < operators.Count; i++)
        {
            var op = operators[i];
            var method = op.Method.Name;
            var lambdas = op.Arguments.Skip(1).Select(Lambda).ToList();
            var readsEnclosing = lambdas.Any(l => l != null && ReadsEnclosing(l.Body, method == nameof(Queryable.Where)));

            if (method == nameof(Queryable.Where) && lambdas is [{ } predicate])
            {
                var conjuncts = Conjuncts(predicate.Body);
                var serverConjuncts = client.Count == 0 || onlyFilters
                    ? conjuncts.Where(c => !ReadsEnclosing(c, isFilter: true)).ToList()
                    : [];
                var clientConjuncts = conjuncts.Except(serverConjuncts).ToList();
                if (serverConjuncts.Count > 0)
                {
                    server = Expression.Call(op.Method, server, Expression.Quote(Expression.Lambda(And(serverConjuncts), predicate.Parameters)));
                }

                if (clientConjuncts.Count > 0)
                {
                    var clientPredicate = Expression.Lambda(And(clientConjuncts), predicate.Parameters);
                    if (context.CheckCondition(clientPredicate.Body) is { } refused)
                    {
                        return new Result(null, refused);
                    }

                    client.Add((nameof(Enumerable.Where), [context.CompareText(clientPredicate)]));
                }

                continue;
            }

            if (Orderings.Contains(method))
            {
                if (readsEnclosing)
                {
                    return new Result(null, context.Ordering());
                }

                if (client.Count > 0 && !onlyFilters)
                {
                    return new Result(null, context.ClientOperator(method));
                }

                server = op.Update(op.Object, [server, ..op.Arguments.Skip(1)]);
                ordered = true;
                continue;
            }

            if (client.Count == 0 && !readsEnclosing)
            {
                server = op.Update(op.Object, [server, ..op.Arguments.Skip(1)]);
                continue;
            }

            switch (method)
            {
                // A nested query (c.Cases.Select(x => a.Name)) is the nested subquery's to translate (or refuse).
                case nameof(Queryable.Select) when lambdas is [{ Parameters.Count: 1 } selector] && HasQuery(selector.Body):
                    return null;
                case nameof(Queryable.Select) when lambdas is [{ Parameters.Count: 1 } selector]:
                    client.Add((nameof(Enumerable.Select), [selector]));
                    break;
                case nameof(Queryable.Skip) or nameof(Queryable.Take) when op.Arguments[1].Type == typeof(int):
                    client.Add((method, [op.Arguments[1]]));
                    break;
                default:
                    return new Result(null, context.ClientOperator(method));
            }

            onlyFilters = false;
        }

        if (name == nameof(Queryable.All) && terminalArguments is [var allLambda] && Lambda(allLambda) is { } allPredicate)
        {
            if (context.CheckCondition(allPredicate.Body) is { } refused)
            {
                return new Result(null, refused);
            }

            client.Add((nameof(Enumerable.All), [context.CompareText(allPredicate)]));
            terminalArguments = [];
        }
        else if (terminalArguments is [var selectorArgument] && Lambda(selectorArgument) is { Parameters.Count: 1 } valueSelector && !HasQuery(valueSelector.Body))
        {
            // Sum(c => c.Amount) and the like: the values selected, then aggregated.
            client.Add((nameof(Enumerable.Select), [valueSelector]));
            terminalArguments = [];
        }

        if (client.Count == 0)
        {
            return null;
        }

        // ElementAt's index is its only other argument (a comparer of Min or Max isn't applied on the client).
        if (terminalArguments.Length > (name is nameof(Queryable.ElementAt) or nameof(Queryable.ElementAtOrDefault) ? 1 : 0))
        {
            return new Result(null, context.ClientOperator($"{name} with these arguments"));
        }

        if (name is nameof(Queryable.Last) or nameof(Queryable.LastOrDefault) or nameof(Queryable.ElementAt) or nameof(Queryable.ElementAtOrDefault) && !ordered)
        {
            return new Result(null, $"{name} of the children ({relationship}) needs an order: SOQL returns rows in no particular order otherwise. Add OrderBy(...).");
        }

        return BuildClientRead(node, server, client, terminalArguments, context);
    }

    private static Result BuildClientRead(
        MethodCallExpression node, Expression server, List<(string Method, Expression[] Arguments)> client, Expression[] terminalArguments, Context context)
    {
        var rowType = server.Type.GetGenericArguments()[0];
        var name = node.Method.Name;

        // The client operators up to the first Select read the subquery's rows: of an entity (or a parent's, joined for
        // c.Account.Name), the fields they use are selected; of a projected value, the value itself.
        var firstSelect = client.FindIndex(c => c.Method == nameof(Enumerable.Select));
        var readsRow = firstSelect < 0 ? client.Count : firstSelect + 1;
        var needsElements = firstSelect < 0 && name is not (nameof(Queryable.Count) or nameof(Queryable.LongCount) or nameof(Queryable.Any) or nameof(Queryable.All));
        var isRecord = context.Model.FindEntityType(rowType) != null || rowType.Name.StartsWith("TransparentIdentifier", StringComparison.Ordinal);

        var row = Expression.Parameter(rowType, "child");
        Expression rows;
        Type element;
        if (isRecord)
        {
            var reads = new List<Expression>();
            for (var i = 0; i < readsRow; i++)
            {
                foreach (var lambda in client[i].Arguments.OfType<LambdaExpression>())
                {
                    reads.AddRange(RowReads(ReplacingExpressionVisitor.Replace(lambda.Parameters[0], row, lambda.Body), row));
                }
            }

            if (needsElements)
            {
                reads.Add(row);
            }

            // A condition of the parent's fields only (Any(c => a.IsActive)): the children's Ids, to have a row each.
            if (reads.Count == 0 && KeyRead(row, context.Model) is { } key)
            {
                reads.Add(key);
            }

            reads = reads.Distinct(ExpressionEqualityComparer.Instance).ToList();
            if (reads.Any(r => r == row) && context.Model.FindEntityType(rowType) == null)
            {
                return new Result(null, context.ClientOperator(name));
            }

            var values = Expression.Parameter(typeof(object[]), "values");
            var selected = Expression.Lambda(
                Expression.NewArrayInit(typeof(object), reads.Select(r => r.Type == typeof(object) ? r : Expression.Convert(r, typeof(object)))), row);
            rows = Expression.Call(
                ToList(typeof(object[])),
                Expression.Call(QueryableMethods.Select.MakeGenericMethod(rowType, typeof(object[])), server, Expression.Quote(selected)));
            element = typeof(object[]);

            // A lambda over the row reads its values from the array.
            Expression FromValues(LambdaExpression lambda, ParameterExpression valuesParameter)
            {
                var body = ReplacingExpressionVisitor.Replace(lambda.Parameters[0], row, lambda.Body);
                return new ValueReplacer(reads, valuesParameter).Visit(body);
            }

            for (var i = 0; i < readsRow; i++)
            {
                var (method, arguments) = client[i];
                client[i] = (method, arguments.Select(a => a is LambdaExpression lambda
                    ? Expression.Lambda(FromValues(lambda, values), values)
                    : a).ToArray());
            }

            if (needsElements)
            {
                var entity = reads.FindIndex(r => r == row);
                client.Add((nameof(Enumerable.Select), [Expression.Lambda(ValueReplacer.Read(values, entity, rowType), values)]));
            }
        }
        else
        {
            rows = Expression.Call(ToList(rowType), server);
            element = rowType;
        }

        // The client operators over the rows.
        Expression result = rows;
        foreach (var (method, arguments) in client)
        {
            if (method == nameof(Enumerable.All))
            {
                var predicate = (LambdaExpression)arguments[0];
                result = Expression.Call(EnumerableMethod(nameof(Enumerable.All), 2, element), result, predicate);
                return new Result(Convert(result, node.Type), null);
            }

            if (method == nameof(Enumerable.Select))
            {
                var selector = (LambdaExpression)arguments[0];
                result = Expression.Call(
                    typeof(Enumerable).GetMethods().Single(m => m.Name == nameof(Enumerable.Select) && m.GetParameters()[1].ParameterType.GetGenericArguments().Length == 2)
                        .MakeGenericMethod(element, selector.ReturnType),
                    result, selector);
                element = selector.ReturnType;
                continue;
            }

            result = method == nameof(Enumerable.Where)
                ? Expression.Call(
                    typeof(Enumerable).GetMethods().Single(m => m.Name == nameof(Enumerable.Where) && m.GetParameters()[1].ParameterType.GetGenericArguments().Length == 2)
                        .MakeGenericMethod(element),
                    result, arguments[0])
                : Expression.Call(EnumerableMethod(method, 2, element, typeof(int)), result, arguments[0]);
        }

        // The terminal operator; no child is null for First, Single, Last and ElementAt, as in the provider's other reads.
        var terminal = name switch
        {
            nameof(Queryable.First) or nameof(Queryable.Single) or nameof(Queryable.Last) => name + "OrDefault",
            nameof(Queryable.ElementAt) => nameof(Enumerable.ElementAtOrDefault),
            _ => name
        };
        result = terminal switch
        {
            nameof(Enumerable.ToList) or nameof(Enumerable.ToArray) => Expression.Call(EnumerableMethod(terminal, 1, element), result),
            nameof(Enumerable.AsEnumerable) => result,
            nameof(Enumerable.ElementAtOrDefault) => Expression.Call(EnumerableMethod(terminal, 2, element, typeof(int)), result, terminalArguments[0]),
            nameof(Enumerable.Sum) or nameof(Enumerable.Average) => Expression.Call(
                typeof(Enumerable).GetMethods().Single(m => m.Name == terminal && !m.IsGenericMethodDefinition
                    && m.GetParameters() is [var p] && p.ParameterType == typeof(IEnumerable<>).MakeGenericType(element)),
                result),
            _ => Expression.Call(EnumerableMethod(terminal, 1, element), result)
        };

        return new Result(Convert(result, node.Type), null);
    }

    private static Expression Convert(Expression expression, Type type)
        => expression.Type == type ? expression : Expression.Convert(expression, type);

    private static MethodInfo ToList(Type element) => EnumerableMethod(nameof(Enumerable.ToList), 1, element);

    private static MethodInfo EnumerableMethod(string name, int parameters, Type element, Type? second = null)
        => typeof(Enumerable).GetMethods()
            .Single(m => m.Name == name && m.IsGenericMethodDefinition && m.GetGenericArguments().Length == 1
                         && m.GetParameters() is var p && p.Length == parameters
                         && (second == null
                             ? parameters == 1 || p[1].ParameterType.IsGenericType && p[1].ParameterType.GetGenericTypeDefinition() == typeof(Func<,>)
                             : p[1].ParameterType == second))
            .MakeGenericMethod(element);

    private static LambdaExpression? Lambda(Expression argument)
        => argument is UnaryExpression { NodeType: ExpressionType.Quote, Operand: LambdaExpression quoted } ? quoted : argument as LambdaExpression;

    private static List<Expression> Conjuncts(Expression body)
        => body is BinaryExpression { NodeType: ExpressionType.AndAlso } and ? [..Conjuncts(and.Left), ..Conjuncts(and.Right)] : [body];

    private static Expression And(IReadOnlyList<Expression> conjuncts)
        => conjuncts.Skip(1).Aggregate(conjuncts[0], Expression.AndAlso);

    /// <summary>Whether the query reads the enclosing row anywhere but in its correlation with it (its filters' key comparisons).</summary>
    private static bool ReadsEnclosingRow(MethodCallExpression node)
    {
        var finder = new EnclosingRowFinder(skipCorrelations: true);
        finder.Visit(node);
        return finder.Found;
    }

    /// <summary>
    /// Whether an expression reads the enclosing row: its shaper, which EF Core leaves in the child query's lambdas. In a
    /// filter, the comparisons of the enclosing row's key (EF Core's correlation, <c>a.Id != null &amp;&amp; a.Id ==
    /// c.AccountId</c>) don't count.
    /// </summary>
    private static bool ReadsEnclosing(Expression expression, bool isFilter)
        => (isFilter ? Conjuncts(expression).Where(c => !IsCorrelation(c)) : [expression]).Any(e =>
        {
            var finder = new EnclosingRowFinder(skipCorrelations: true);
            finder.Visit(e);
            return finder.Found;
        });

    // a.Id != null, a.Id == c.AccountId, object.Equals(a.Id, c.AccountId): reads of the enclosing row's key only.
    private static bool IsCorrelation(Expression conjunct)
    {
        var finder = new EnclosingRowFinder(skipCorrelations: false, keyReadsCount: false);
        finder.Visit(conjunct);
        return !finder.Found && finder.FoundKey;
    }

    private static bool HasQuery(Expression expression)
    {
        var finder = new QueryFinder();
        finder.Visit(expression);
        return finder.Found;
    }

    /// <summary>The values read of the row (its members, or the row itself) by an expression over it.</summary>
    private static List<Expression> RowReads(Expression body, ParameterExpression row)
    {
        var collector = new RowReadCollector(row);
        collector.Visit(body);
        return collector.Reads;
    }

    /// <summary>The foreign key of the child's lookup a correlation compares with the enclosing row's key (c.AccountId).</summary>
    private static IForeignKey? CorrelatedForeignKey(Expression correlation, IEntityType child, IEntityType enclosing)
    {
        var finder = new ChildPropertyFinder(child);
        finder.Visit(correlation);
        return finder.Properties.SelectMany(p => p.GetContainingForeignKeys())
            .FirstOrDefault(fk => fk.PrincipalEntityType.IsAssignableFrom(enclosing) || enclosing.IsAssignableFrom(fk.PrincipalEntityType));
    }

    private sealed class ChildPropertyFinder(IEntityType child) : ExpressionVisitor
    {
        public List<IProperty> Properties { get; } = [];

        protected override Expression VisitMember(MemberExpression node)
        {
            if (node.Expression is { } instance && StripConvert(instance) is ParameterExpression && child.FindProperty(node.Member.Name) is { } property)
            {
                Properties.Add(property);
            }

            return base.VisitMember(node);
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (TryGetEFProperty(node, out var instance, out var name) && StripConvert(instance) is ParameterExpression && child.FindProperty(name) is { } property)
            {
                Properties.Add(property);
            }

            return base.VisitMethodCall(node);
        }

        protected override Expression VisitExtension(Expression node) => node;
    }

    /// <summary>The key of the row's entity (the child's, through the joins of its parents), read to have a value per child.</summary>
    private static Expression? KeyRead(Expression row, IModel model)
    {
        var entityType = model.FindEntityType(row.Type);
        while (entityType == null)
        {
            if (row.Type.GetProperty("Outer") is not { } outer)
            {
                return null;
            }

            row = Expression.Property(row, outer);
            entityType = model.FindEntityType(row.Type);
        }

        return entityType.FindPrimaryKey() is { Properties: [{ PropertyInfo: { } key }] } ? Expression.Property(row, key) : null;
    }

    /// <summary>
    /// Whether a read of the row goes through a parent (c.ReportsTo.CreatedDate: a navigation, or the parent of EF Core's
    /// join for it, TransparentIdentifier.Inner), which may be missing.
    /// </summary>
    private static bool IsThroughParent(Expression expression)
    {
        for (var current = StripConvert(expression); current is MemberExpression { Expression: { } instance } member; current = StripConvert(instance))
        {
            if (member != expression && (member.Member.Name == "Inner" && member.Member.DeclaringType?.Name.StartsWith("TransparentIdentifier", StringComparison.Ordinal) == true
                                         || !member.Type.IsValueType && member.Type != typeof(string) && !member.Type.IsArray && member.Member.Name != "Outer"))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsRootedAt(Expression expression, ParameterExpression row)
    {
        while (true)
        {
            expression = StripConvert(expression);
            switch (expression)
            {
                case ParameterExpression parameter:
                    return parameter == row;
                case MemberExpression { Expression: { } instance }:
                    expression = instance;
                    continue;
                case MethodCallExpression call when TryGetEFProperty(call, out var instance, out _):
                    expression = instance;
                    continue;
                default:
                    return false;
            }
        }
    }

    // EF.Property(instance, "Name")
    private static bool TryGetEFProperty(MethodCallExpression call, out Expression instance, out string name)
    {
        if (call is { Method.Name: nameof(EF.Property), Arguments: [var entity, ConstantExpression { Value: string property }] } && call.Method.DeclaringType == typeof(EF))
        {
            (instance, name) = (entity, property);
            return true;
        }

        (instance, name) = (null!, null!);
        return false;
    }

    private static Expression StripConvert(Expression expression)
    {
        while (expression is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert)
        {
            expression = convert.Operand;
        }

        return expression;
    }

    private sealed class EnclosingRowFinder(bool skipCorrelations, bool keyReadsCount = true) : ExpressionVisitor
    {
        public bool Found { get; private set; }
        public bool FoundKey { get; private set; }

        public override Expression? Visit(Expression? node)
        {
            if (Found || node == null)
            {
                return node;
            }

            // A filter's comparisons of the enclosing row's key (EF Core's correlation) aren't reads of its fields.
            if (skipCorrelations && node is MethodCallExpression { Method.Name: nameof(Queryable.Where), Arguments: [var filtered, var filter] } where
                && where.Method.DeclaringType == typeof(Queryable) && Lambda(filter) is { } predicate)
            {
                Visit(filtered);
                foreach (var conjunct in Conjuncts(predicate.Body).Where(c => !IsCorrelation(c)))
                {
                    Visit(conjunct);
                }

                return node;
            }

            if (!keyReadsCount && EnclosingProperty(node) is { } property && property.IsPrimaryKey())
            {
                FoundKey = true;
                return node;
            }

            if (node is StructuralTypeShaperExpression or ProjectionBindingExpression)
            {
                Found = true;
                return node;
            }

            return base.Visit(node);
        }

        protected override Expression VisitExtension(Expression node)
            => node is StructuralTypeShaperExpression or ProjectionBindingExpression ? node : base.VisitExtension(node);
    }

    /// <summary>The enclosing row's property an expression reads (<c>a.Name</c>, <c>EF.Property(a, "Name")</c>).</summary>
    private static IProperty? EnclosingProperty(Expression expression)
    {
        expression = StripConvert(expression);
        return expression switch
        {
            MemberExpression { Expression: { } instance, Member: var member } when StripConvert(instance) is StructuralTypeShaperExpression { StructuralType: IEntityType type }
                => type.FindProperty(member),
            MethodCallExpression call when TryGetEFProperty(call, out var instance, out var name)
                                           && StripConvert(instance) is StructuralTypeShaperExpression { StructuralType: IEntityType type }
                => type.FindProperty(name),
            _ => null
        };
    }

    private sealed class QueryFinder : ExpressionVisitor
    {
        public bool Found { get; private set; }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            Found |= node.Method.DeclaringType == typeof(Queryable);
            return base.VisitMethodCall(node);
        }

        protected override Expression VisitExtension(Expression node)
        {
            Found |= node is EntityQueryRootExpression;
            return node;
        }
    }

    private sealed class RowReadCollector(ParameterExpression row) : ExpressionVisitor
    {
        public List<Expression> Reads { get; } = [];

        public override Expression? Visit(Expression? node)
        {
            switch (node)
            {
                case MemberExpression or MethodCallExpression when IsRootedAt(node, row) && (node is MemberExpression || TryGetEFProperty((MethodCallExpression)node, out _, out _)):
                    Reads.Add(node);
                    return node;
                case ParameterExpression parameter when parameter == row:
                    Reads.Add(node);
                    return node;
                case StructuralTypeShaperExpression or ProjectionBindingExpression:
                    return node;
                default:
                    return base.Visit(node);
            }
        }

        protected override Expression VisitExtension(Expression node) => node;
    }

    /// <summary>Replaces the row's values with reads of the selected values' array.</summary>
    private sealed class ValueReplacer(List<Expression> reads, ParameterExpression values) : ExpressionVisitor
    {
        public static Expression Read(ParameterExpression values, int index, Type type)
        {
            var value = Expression.ArrayIndex(values, Expression.Constant(index));

            // A non-nullable value read as null (of a missing parent) is its default.
            return type.IsValueType && Nullable.GetUnderlyingType(type) == null
                ? Expression.Condition(Expression.TypeIs(value, type), Expression.Convert(value, type), Expression.Default(type))
                : Expression.Convert(value, type);
        }

        public override Expression? Visit(Expression? node)
        {
            if (node == null || node is StructuralTypeShaperExpression or ProjectionBindingExpression)
            {
                return node;
            }

            // (DateTime?)c.ReportsTo.CreatedDate: null for a missing parent.
            if (node is UnaryExpression { NodeType: ExpressionType.Convert, Operand: var operand } lifted && Nullable.GetUnderlyingType(lifted.Type) == operand.Type
                && reads.FindIndex(r => ExpressionEqualityComparer.Instance.Equals(r, operand)) is var liftedIndex and >= 0)
            {
                return Read(values, liftedIndex, lifted.Type);
            }

            var index = reads.FindIndex(r => ExpressionEqualityComparer.Instance.Equals(r, node));
            return index >= 0 ? Read(values, index, node.Type) : base.Visit(node);
        }

        protected override Expression VisitExtension(Expression node) => node;
    }

    /// <summary>The checks of what's evaluated on the client, and the messages of what isn't.</summary>
    private sealed class Context(IModel model, IEntityType enclosing, IEntityType child, string relationship, bool compareText)
    {
        private string Exact => !compareText
            ? "Ids, checkboxes, whole numbers, dates and date/times"
            : "Ids, checkboxes, whole numbers, dates and date/times, and text and picklists with CompareTextOnClient()";

        private const string TurnOn =
            "CompareTextOnClient() (UseSalesforce(..., o => o.CompareTextOnClient())) compares text and picklists on the client with ==, "
            + "!=, Equals, StartsWith, EndsWith and Contains, ignoring case as Salesforce does, and text's ranges (string.Compare, CompareTo) "
            + "as an en_US org orders text";

        public IModel Model => model;

        private string Suggestions(string? field)
            => "Compare with a variable instead, filter the children on the client after the query (select them with "
               + $"a.{relationship}.ToList(), or the fields needed), or add a formula field on {child.DisplayName()} that compares "
               + $"{(field == null ? "the values" : $"the child's field with the parent's {field}")} (a checkbox) and filter by it.";

        public string Ordering()
            => $"The children of {relationship} are ordered by a value of the enclosing {enclosing.DisplayName()} row, which SOQL can't "
               + "do in a child subquery (a child subquery reads only the children's fields and their parents'): order by the children's "
               + "own fields, or order them on the client after the query.";

        public string ClientOperator(string method)
            => $"The children of {relationship} are filtered or projected with the enclosing {enclosing.DisplayName()} row's fields, which "
               + "SOQL can't do in a child subquery, so the provider applies those parts on the client; it can't also apply "
               + $"{method} after them there. Read the children (a.{relationship}.ToList()) and apply the rest on the client after the query.";

        /// <summary>Why the condition can't be evaluated on the client as Salesforce evaluates conditions, or null.</summary>
        public string? CheckCondition(Expression condition)
        {
            condition = StripConvert(condition);
            switch (condition)
            {
                case BinaryExpression { NodeType: ExpressionType.AndAlso or ExpressionType.OrElse } logical:
                    return CheckCondition(logical.Left) ?? CheckCondition(logical.Right);
                case UnaryExpression { NodeType: ExpressionType.Not } not:
                    return CheckCondition(not.Operand);
                case BinaryExpression { NodeType: ExpressionType.Equal or ExpressionType.NotEqual } equality:
                    return CheckComparison(equality.Left, equality.Right, equality: true);
                // string.Compare(c.LastName, a.Name) < 0, c.LastName.CompareTo(a.Name) >= 0: a text range.
                case BinaryExpression { NodeType: ExpressionType.LessThan or ExpressionType.LessThanOrEqual or ExpressionType.GreaterThan or ExpressionType.GreaterThanOrEqual } range
                    when TextRange(range) is (var first, var second):
                    return CheckComparison(first, second, equality: false);
                case BinaryExpression { NodeType: ExpressionType.LessThan or ExpressionType.LessThanOrEqual or ExpressionType.GreaterThan or ExpressionType.GreaterThanOrEqual } range:
                    return CheckComparison(range.Left, range.Right, equality: false);
                case MethodCallExpression { Method.Name: nameof(Equals), Arguments: [var left, var right], Object: null }:
                    return CheckComparison(left, right, equality: true);
                case MethodCallExpression { Method.Name: nameof(Equals), Arguments: [var argument], Object: { } instance }:
                    return CheckComparison(instance, argument, equality: true);
                // a.Equals(b, StringComparison.OrdinalIgnoreCase), string.Equals(a, b, ...): of text, as SOQL translates them.
                case MethodCallExpression { Method.Name: nameof(Equals), Arguments: [var argument, var ignoring], Object: { } instance } when IgnoresCase(ignoring):
                    return CheckComparison(instance, argument, equality: true);
                case MethodCallExpression { Method.Name: nameof(Equals), Arguments: [var left, var right, var ignoring], Object: null } when IgnoresCase(ignoring):
                    return CheckComparison(left, right, equality: true);
                // Salesforce rejects LIKE of an Id, so there's no comparison of its to make on the client either.
                case MethodCallExpression { Object: { } id } like when IsLike(like) && IsIdField(Property(id)):
                    return $"The children of {relationship} are filtered with {like.Method.Name}() of the Id '{Property(id)!.Name}', which Salesforce "
                           + "can't filter with LIKE (it rejects LIKE of an Id or a lookup as an INVALID_QUERY_FILTER_OPERATOR), so the provider "
                           + $"doesn't evaluate it on the client as Salesforce would either: compare the Id with ==, or filter the children on the "
                           + $"client after the query (select them with a.{relationship}.ToList()).";
                case MethodCallExpression { Object: { } text } like when IsLike(like):
                    return !compareText
                        ? $"The children of {relationship} are filtered with the enclosing {enclosing.DisplayName()} row's fields, which SOQL "
                          + "can't do in a child subquery (it compares a field only with a value), so the provider evaluates that condition on "
                          + $"the client, which it does for text only with CompareTextOnClient(), not '{condition}': Salesforce compares text "
                          + $"case-insensitively and by the org's collation. {TurnOn}. {Suggestions(null)}"
                        : CheckComparison(text, like.Arguments[0], equality: true);
                case ConstantExpression:
                    return null;
                case var value when value.Type == typeof(bool) && ParameterValueExpression.IsQueryIndependent(value):
                    return null;
                case var checkbox when checkbox.Type == typeof(bool) && Property(checkbox) is { } property:
                    return Converted(property);
                default:
                    return $"The children of {relationship} are filtered with the enclosing {enclosing.DisplayName()} row's fields, which SOQL "
                           + "can't do in a child subquery (it compares a field only with a value), so the provider evaluates that condition on "
                           + $"the client, which it does only for comparisons of fields and values ({Exact}), not '{condition}'. "
                           + Suggestions(null);
            }
        }

        private string? CheckComparison(Expression left, Expression right, bool equality)
        {
            // A non-nullable value of a parent the child may not have (c.ReportsTo.CreatedDate) would be compared as its default.
            foreach (var operand in new[] { left, right })
            {
                if (StripConvert(operand) is var read && IsThroughParent(read) && read.Type.IsValueType && Nullable.GetUnderlyingType(read.Type) == null
                    && !(operand is UnaryExpression { NodeType: ExpressionType.Convert } lifted && Nullable.GetUnderlyingType(lifted.Type) == read.Type))
                {
                    return $"The children of {relationship} are filtered by a field of their parent ('{read}'), which is missing for the children "
                           + $"without that parent, and isn't nullable ({read.Type.Name}): cast it to a nullable type ((({read.Type.Name}?){read}), "
                           + "so that a child without the parent compares as null (false).";
                }
            }

            // The comparison's type, and each operand's (a whole number converted to compare with a decimal is a decimal comparison).
            var types = new[] { left.Type, right.Type };
            left = StripConvert(left);
            right = StripConvert(right);

            // Null checks.
            if (left is ConstantExpression { Value: null } || right is ConstantExpression { Value: null })
            {
                return null;
            }

            var leftProperty = Property(left);
            var rightProperty = Property(right);
            foreach (var (operand, property) in new[] { (left, leftProperty), (right, rightProperty) })
            {
                if (property == null && !ParameterValueExpression.IsQueryIndependent(operand))
                {
                    return Unsupported(operand);
                }

                if (property != null && Converted(property) is { } converted)
                {
                    return converted;
                }
            }

            var enclosingField = EnclosingProperty(left) ?? EnclosingProperty(right);
            var field = enclosingField == null ? null : $"{enclosing.DisplayName()}.{enclosingField.Name}";
            var why = types.Concat([left.Type, right.Type]).Select(t => Nullable.GetUnderlyingType(t) ?? t).Distinct()
                .Select(type => Why(type, equality, leftProperty, rightProperty, compareText)).FirstOrDefault(w => w != null);
            if (why == null && !equality && compareText && new[] { leftProperty, rightProperty }.FirstOrDefault(IsPicklist) is { } picklist)
            {
                why = $"'{picklist.Name}' is a picklist, whose ranges Salesforce evaluates inconsistently (compared as text, not in the "
                      + "values' order), so they aren't compared on the client: compare it for equality, or list the values";
            }

            return why == null
                ? null
                : $"The children of {relationship} are filtered by comparing with {(field == null ? "the enclosing row's fields" : $"the enclosing row's field {field}")}, "
                  + "which SOQL can't do in a child subquery (it compares a field only with a value), so the provider evaluates the "
                  + $"comparison on the client, which it does only for {Exact}: {why}. {Suggestions(enclosingField?.Name)}";
        }

        private static string? Why(Type type, bool equality, IProperty? leftProperty, IProperty? rightProperty, bool compareText)
            => type switch
            {
                _ when type == typeof(bool) => equality ? null : "checkboxes are compared only with == and !=",
                _ when type == typeof(int) || type == typeof(long) || type == typeof(short) || type == typeof(byte) || type == typeof(sbyte)
                       || type == typeof(ushort) || type == typeof(uint) => null,
                _ when type == typeof(DateOnly) || type == typeof(DateTime) || type == typeof(DateTimeOffset) => null,
                _ when type == typeof(string) => equality && (compareText || (IsId(leftProperty) && IsId(rightProperty)))
                    ? null
                    : equality
                        ? "Salesforce compares text case-insensitively and by the org's collation, so a comparison on the client could keep "
                          + $"other children than Salesforce would (only Ids, compared with Ids, are compared exactly). {TurnOn}"
                        : !compareText
                            ? "Salesforce orders text by the org's collation, so a range of text could keep other children on the client than "
                              + $"Salesforce would. {TurnOn}"
                            : IsIdField(leftProperty) || IsIdField(rightProperty)
                                ? "a range of Ids isn't compared on the client (how Salesforce orders Ids, of 15 and 18 characters, wasn't checked)"
                                : null,
                _ when type == typeof(decimal) || type == typeof(double) || type == typeof(float)
                    => "a fractional number may be a currency field, which Salesforce compares converted to the org's currency in multi-currency orgs",
                _ when type.IsEnum && SalesforceMultiSelect.IsFlagsEnum(type) => "a multi-select picklist isn't compared on the client as Salesforce compares it",
                _ when type.IsEnum => equality && compareText
                    ? null
                    : equality
                        ? $"a picklist isn't compared on the client as Salesforce compares it (ignoring case). {TurnOn}"
                        : "a picklist isn't compared on the client as Salesforce compares it (Salesforce orders picklist values as text)",
                _ when type == typeof(object) => null,
                _ => $"values of type {type.Name} aren't compared on the client as Salesforce compares them"
            };

        /// <summary>
        /// The condition with its text comparisons made on the client as Salesforce makes them (see
        /// <see cref="SalesforceClientText"/>), when text is compared there (<c>CompareTextOnClient</c>).
        /// </summary>
        public LambdaExpression CompareText(LambdaExpression condition)
            => compareText ? (LambdaExpression)new TextComparer(this).Visit(condition) : condition;

        /// <summary>
        /// <c>StartsWith</c>, <c>EndsWith</c> or <c>Contains</c> of text, without a comparison or with one ignoring case
        /// (what SOQL translates): all compared on the client as Salesforce compares text (<see cref="SalesforceClientText"/>),
        /// whichever is written.
        /// </summary>
        // A StringComparison ignoring case, written in the query.
        private static bool IgnoresCase(Expression comparison)
            => comparison is ConstantExpression
            {
                Value: StringComparison.OrdinalIgnoreCase or StringComparison.InvariantCultureIgnoreCase or StringComparison.CurrentCultureIgnoreCase
            };

        public static bool IsLike(MethodCallExpression call)
            => call.Method.DeclaringType == typeof(string)
               && call.Method.Name is nameof(string.StartsWith) or nameof(string.EndsWith) or nameof(string.Contains)
               && call is { Object: not null, Arguments: [{ Type: var patternType }, ..] }
               && patternType == typeof(string)
               && call.Arguments.Skip(1).All(a => a is ConstantExpression
               {
                   Value: StringComparison.OrdinalIgnoreCase or StringComparison.InvariantCultureIgnoreCase or StringComparison.CurrentCultureIgnoreCase
               });

        private sealed class TextComparer(Context context) : ExpressionVisitor
        {
            protected override Expression VisitBinary(BinaryExpression node)
                => node.NodeType is ExpressionType.Equal or ExpressionType.NotEqual
                   && node.Left.Type == typeof(string) && node.Right.Type == typeof(string)
                   && Equal(node.Left, node.Right) is { } equal
                    ? node.NodeType == ExpressionType.Equal ? equal : Expression.Not(equal)
                    : base.VisitBinary(node);

            protected override Expression VisitMethodCall(MethodCallExpression node)
            {
                // string.Compare(a, b), a.CompareTo(b) (compared with 0, CheckCondition checked): as Salesforce orders text, a null first.
                if (SalesforceClientText.CompareOperands(node) is (var compared, var with))
                {
                    return Expression.Call(SalesforceClientText.CollationCompareMethod, Visit(compared), Visit(with));
                }

                // a.Equals(b), string.Equals(a, b), object.Equals(a, b), a.Equals((object)b): of text, compared as text.
                // Also with a comparison ignoring case (as SOQL translates it): text ignoring case as Salesforce does, and Ids as
                // Ids (the Ids Salesforce returns are equal ignoring case only when they're equal).
                if (node.Method.Name == nameof(Equals)
                    && (node is { Object: { } instance, Arguments: [var argument, ..] } && node.Arguments.Count <= 2 && node.Arguments.Skip(1).All(IgnoresCase)
                        ? Equal(Text(instance), Text(argument))
                        : node is { Object: null, Arguments: [var first, var second, ..] } && node.Arguments.Count <= 3 && node.Arguments.Skip(2).All(IgnoresCase)
                            ? Equal(Text(first), Text(second))
                            : null) is { } equal)
                {
                    return equal;
                }

                if (node is { Object: { } text } && IsLike(node))
                {
                    var kind = node.Method.Name switch
                    {
                        nameof(string.StartsWith) => Expressions.Internal.SoqlLikeKind.StartsWith,
                        nameof(string.EndsWith) => Expressions.Internal.SoqlLikeKind.EndsWith,
                        _ => Expressions.Internal.SoqlLikeKind.Contains
                    };
                    // A field's null value is false, as LIKE of a null; a variable's fails, as the query does.
                    var pattern = node.Arguments[0];
                    return context.Property(pattern) != null
                        ? Expression.Call(SalesforceClientText.IsLikeMethod, text, pattern, Expression.Constant(kind))
                        : Expression.Call(SalesforceClientText.IsLikeOfValueMethod, text, pattern, Expression.Constant(kind),
                            Expression.Constant(context.Property(text)?.GetSalesforceFieldName() ?? text.ToString()));
                }

                return base.VisitMethodCall(node);
            }

            // An operand of text (boxed as an object for object.Equals), or null.
            private static Expression? Text(Expression operand)
                => StripConvert(operand) is { } text && text.Type == typeof(string) ? text : null;

            // Null checks stay as they are; Ids (and fields named as reference fields) are compared as Ids.
            private Expression? Equal(Expression? left, Expression? right)
                => left == null || right == null
                   || StripConvert(left) is ConstantExpression { Value: null } || StripConvert(right) is ConstantExpression { Value: null }
                    ? null
                    : IsIdField(context.Property(left)) || IsIdField(context.Property(right))
                        ? Expression.Call(SalesforceClientText.AreSameIdMethod, left, right)
                        : Expression.Call(SalesforceClientText.AreEqualMethod, left, right);
        }

        private string Unsupported(Expression operand)
            => $"The children of {relationship} are filtered with the enclosing {enclosing.DisplayName()} row's fields, which SOQL can't do "
               + "in a child subquery (it compares a field only with a value), so the provider evaluates that condition on the client, "
               + $"which it does only for comparisons of fields and values ({Exact}), not of the computed value '{operand}'. "
               + Suggestions(null);

        private static string? Converted(IProperty property)
            => property.GetTypeMapping().Converter == null
                ? null
                : $"'{property.Name}' is stored with a value converter, so it isn't compared on the client as Salesforce compares it: "
                  + "compare with a variable instead, or filter the children on the client after the query.";

        private static bool IsId(IProperty? property) => property != null && (property.IsPrimaryKey() || property.IsForeignKey());

        // A string picklist (IsSalesforcePicklist()): its ranges are refused, as the translator refuses them.
        private static bool IsPicklist(IProperty? property) => property?.IsSalesforcePicklist() == true;

        /// <summary>
        /// The operands of a text range written as <c>string.Compare(x, y) op 0</c> or <c>x.CompareTo(y) op 0</c> (or
        /// <c>0 op ...</c>), as SOQL translates them, or null.
        /// </summary>
        public static (Expression First, Expression Second)? TextRange(BinaryExpression range)
            => (StripConvert(range.Left), StripConvert(range.Right)) switch
            {
                (MethodCallExpression compare, ConstantExpression { Value: 0 }) when SalesforceClientText.CompareOperands(compare) is { } operands => operands,
                (ConstantExpression { Value: 0 }, MethodCallExpression compare) when SalesforceClientText.CompareOperands(compare) is { } operands => operands,
                _ => null
            };

        // A lookup (IsSalesforceReference): a key, a foreign key, a marked property, or, unmarked, one named as Salesforce's
        // lookups are (OwnerId, RecordTypeId), maybe not a foreign key in the model.
        private static bool IsIdField(IProperty? property) => property?.IsSalesforceReference() == true;

        // A field of the enclosing row or of a child (or of its parent, joined for c.Account.Name).
        public IProperty? Property(Expression expression)
        {
            expression = StripConvert(expression);
            if (EnclosingProperty(expression) is { } enclosingProperty)
            {
                return enclosingProperty;
            }

            return expression switch
            {
                MemberExpression { Expression: { } instance, Member: var member } => model.FindEntityType(StripConvert(instance).Type)?.FindProperty(member),
                MethodCallExpression call when TryGetEFProperty(call, out var instance, out var name)
                    => model.FindEntityType(StripConvert(instance).Type)?.FindProperty(name),
                _ => null
            };
        }
    }
}
