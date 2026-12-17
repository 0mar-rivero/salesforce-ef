using System.Collections.Generic;
using System.Collections.Immutable;
using System.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Sussman.EntityFrameworkCore.Salesforce.CodeFixes;

/// <summary>
/// For SFEF101 (operators whose message suggests the client: <c>Union</c>, <c>Concat</c>, <c>SkipWhile</c>, ...) and SFEF102
/// (filters whose message suggests the client: arithmetic, two fields, <c>Length</c>, ...): evaluates the operator on the
/// client, inserting <c>AsEnumerable()</c> before it. The query up to there still runs in Salesforce. Where the query is
/// awaited (<c>await ...ToListAsync()</c>), EF Core's <c>AsAsyncEnumerable()</c> instead, the rest then bound to
/// <c>System.Linq.AsyncEnumerable</c> (in .NET 10's libraries).
/// </summary>
/// <remarks>
/// Offered only where that keeps the code compiling and meaning the same:
/// <list type="bullet">
/// <item>The operator then binds to <c>Enumerable</c>'s (<c>AsyncEnumerable</c>'s), and nothing after it is a query again (<c>AsQueryable()</c>).</item>
/// <item>
/// The whole expression keeps its type (async, the awaited value's: EF Core's <c>Task&lt;T&gt;</c> becomes a <c>ValueTask&lt;T&gt;</c>), or is a
/// <c>foreach</c>'s collection, and its statement has no new errors (so no operator lacks a counterpart: <c>ForEachAsync</c>, ...).
/// </item>
/// <item>It isn't inside another query's lambda.</item>
/// <item>
/// Every argument that moves to the client (the filter's, and those of operators after it that would have been translated)
/// is a lambda, which doesn't read a navigation or complex property (not loaded on the client), doesn't call a member of a
/// nullable field (it would throw where SOQL reads null), and doesn't compare or pass text it reads (SOQL compares text
/// case-insensitively, .NET case-sensitively). The lambdas of a SFEF101 operator itself are left alone: SOQL has no meaning
/// for them, only .NET's.
/// </item>
/// </list>
/// </remarks>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(SalesforceClientEvaluationCodeFix)), Shared]
public sealed class SalesforceClientEvaluationCodeFix : CodeFixProvider
{
    internal const string Title = "Evaluate on the client (AsEnumerable())";
    internal const string AsyncTitle = "Evaluate on the client (AsAsyncEnumerable())";

    public override ImmutableArray<string> FixableDiagnosticIds { get; } = ImmutableArray.Create("SFEF101", "SFEF102");

    public override FixAllProvider GetFixAllProvider() => WellKnownFixAllProviders.BatchFixer;

    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        foreach (var diagnostic in context.Diagnostics)
        {
            if (!diagnostic.Properties.ContainsKey(SalesforceDiagnosticProperties.ClientEvaluation))
            {
                continue;
            }

            // AsEnumerable() where the query is enumerated synchronously, AsAsyncEnumerable() where it's awaited.
            if (await FixAsync(context.Document, diagnostic, context.CancellationToken).ConfigureAwait(false) is ({ } fixedDocument, var async))
            {
                var title = async ? AsyncTitle : Title;
                context.RegisterCodeFix(CodeAction.Create(title, _ => Task.FromResult(fixedDocument), equivalenceKey: title), diagnostic);
            }
        }
    }

    private static async Task<(Document? Document, bool Async)> FixAsync(Document document, Diagnostic diagnostic, CancellationToken cancellationToken)
    {
        if (await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false) is not { } root
            || await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false) is not { } model)
        {
            return default;
        }

        // The operator's name (SFEF102 carries it as its additional location), in receiver.Operator(...).
        var span = (diagnostic.AdditionalLocations.FirstOrDefault() ?? diagnostic.Location).SourceSpan;
        if (root.FindNode(span, getInnermostNodeForTie: true) is not SimpleNameSyntax name
            || name.Parent is not MemberAccessExpressionSyntax { RawKind: (int)SyntaxKind.SimpleMemberAccessExpression, Parent: InvocationExpressionSyntax invocation } access
            || access.Name != name)
        {
            return default;
        }

        // Inside another query's lambda (an expression tree), AsEnumerable would change what's translated.
        if (invocation.Ancestors().Any(n => n is QueryExpressionSyntax
                || n is AnonymousFunctionExpressionSyntax && model.GetTypeInfo(n, cancellationToken).ConvertedType is INamedTypeSymbol { Name: "Expression" } expression
                && InNamespace(expression, "System", "Linq", "Expressions")))
        {
            return default;
        }

        // The whole fluent chain from the operator on (receiver.Operator(...).ToList()...).
        ExpressionSyntax outer = invocation;
        while (outer.Parent is MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax next } member && member.Expression == outer)
        {
            outer = next;
        }

        // Awaited (also through ConfigureAwait, or in await foreach): async LINQ. Not when the task is blocked on
        // (.GetAwaiter().GetResult()) or held, as AsyncEnumerable's ValueTask can't be.
        var async = outer.Parent is AwaitExpressionSyntax || outer.Parent is ForEachStatementSyntax loop && loop.AwaitKeyword.IsKind(SyntaxKind.AwaitKeyword);

        // What moves to the client: the filter's arguments (SFEF102), and those of the operators after it not already Enumerable's.
        // Async, EF Core's aggregates of a selector (SumAsync(a => a.Amount)) become a Select and the aggregate (AsyncEnumerable
        // has no selector overloads), their cancellation tokens are named where AsyncEnumerable takes a comparer before them
        // (ContainsAsync(item, comparer, token), and Min/Max, ToDictionary, ToHashSet), and
        // an AsAsyncEnumerable() already there (await foreach) goes, as the query now ends before the operator.
        var selectorAggregates = new List<InvocationExpressionSyntax>();
        var tokens = new List<ArgumentSyntax>();
        var asAsyncEnumerables = new List<InvocationExpressionSyntax>();
        for (SyntaxNode? step = invocation; step != null && step != outer.Parent; step = step.Parent)
        {
            if (step is not InvocationExpressionSyntax call)
            {
                continue;
            }

            if (model.GetOperation(call, cancellationToken) is not IInvocationOperation operation)
            {
                return default;
            }

            if (call == invocation ? diagnostic.Id == "SFEF102" : !IsEnumerable(operation.TargetMethod) && !IsAsyncEnumerable(operation.TargetMethod))
            {
                if (operation.Arguments.Skip(operation.TargetMethod.IsExtensionMethod ? 1 : 0).Any(a => !SameOnTheClient(a.Value)))
                {
                    return default;
                }
            }

            if (async && call != invocation && IsEntityFrameworkAsAsyncEnumerable(operation.TargetMethod) && call.Expression is MemberAccessExpressionSyntax)
            {
                asAsyncEnumerables.Add(call);
            }
            else if (async && InNamespace(operation.TargetMethod, "Microsoft", "EntityFrameworkCore"))
            {
                if (operation.TargetMethod.Name is "SumAsync" or "AverageAsync" or "MinAsync" or "MaxAsync"
                    && operation.TargetMethod.Parameters.Length > 1 && operation.TargetMethod.Parameters[1].Name == "selector")
                {
                    selectorAggregates.Add(call);
                }

                if (operation.TargetMethod.Name is "ContainsAsync" or "MinAsync" or "MaxAsync" or "ToDictionaryAsync" or "ToHashSetAsync")
                {
                    tokens.AddRange(operation.Arguments
                        .Where(a => a is { ArgumentKind: ArgumentKind.Explicit, Parameter.Type.Name: "CancellationToken" } && a.Syntax is ArgumentSyntax { NameColon: null })
                        .Select(a => (ArgumentSyntax)a.Syntax));
                }
            }
        }

        // The statement's (or member's) errors before and after: with the chain's type kept, the rest of the code binds as before.
        // Async, the awaited value's type (EF Core's Task<T> becomes AsyncEnumerable's ValueTask<T>).
        var scope = outer.AncestorsAndSelf().FirstOrDefault(n => n is StatementSyntax or MemberDeclarationSyntax or ArrowExpressionClauseSyntax) ?? outer;
        ExpressionSyntax typed = outer.Parent is AwaitExpressionSyntax awaited ? awaited : outer;
        var oldType = outer.Parent is ForEachStatementSyntax ? null : model.GetTypeInfo(typed, cancellationToken).Type;
        var oldErrors = model.GetDiagnostics(scope.Span, cancellationToken).Count(d => d.Severity == DiagnosticSeverity.Error);

        return (await RewriteAsync().ConfigureAwait(false), async);

        async Task<Document?> RewriteAsync()
        {
            // receiver.Operator(...) -> receiver.AsEnumerable().Operator(...), the receiver's trailing trivia (a line break) kept after it.
            var operatorAnnotation = new SyntaxAnnotation();
            var asEnumerableAnnotation = new SyntaxAnnotation();
            var outerAnnotation = new SyntaxAnnotation();
            var scopeAnnotation = new SyntaxAnnotation();
            var typedAnnotation = new SyntaxAnnotation();
            var aggregateAnnotation = new SyntaxAnnotation();
            var tokenAnnotation = new SyntaxAnnotation();
            var removedAnnotation = new SyntaxAnnotation();
            var annotations = new (SyntaxNode Node, SyntaxAnnotation Annotation)[]
                {
                    (scope, scopeAnnotation), (typed, typedAnnotation), (outer, outerAnnotation), (invocation, operatorAnnotation)
                }
                .Concat(selectorAggregates.Select(a => (Node: (SyntaxNode)a, Annotation: aggregateAnnotation)))
                .Concat(tokens.Select(t => (Node: (SyntaxNode)t, Annotation: tokenAnnotation)))
                .Concat(asAsyncEnumerables.Select(a => (Node: (SyntaxNode)a, Annotation: removedAnnotation)))
                .ToList();
            var marked = root.ReplaceNodes(annotations.Select(p => p.Node).Distinct(), (original, rewritten) => rewritten.WithAdditionalAnnotations(
                annotations.Where(p => p.Node == original).Select(p => p.Annotation)));

            // ContainsAsync(item, token) -> ContainsAsync(item, cancellationToken: token).
            marked = marked.ReplaceNodes(marked.GetAnnotatedNodes(tokenAnnotation), (_, token) => ((ArgumentSyntax)token)
                .WithNameColon(SyntaxFactory.NameColon("cancellationToken").WithTrailingTrivia(SyntaxFactory.Space)));

            // q.SumAsync(a => a.Amount, token) -> q.Select(a => a.Amount).SumAsync(token).
            marked = marked.ReplaceNodes(marked.GetAnnotatedNodes(aggregateAnnotation), (_, rewritten) =>
            {
                var aggregate = (InvocationExpressionSyntax)rewritten;
                var aggregateAccess = (MemberAccessExpressionSyntax)aggregate.Expression;
                var arguments = aggregate.ArgumentList.Arguments;
                var select = SyntaxFactory.InvocationExpression(
                    aggregateAccess.WithName(SyntaxFactory.IdentifierName("Select")),
                    SyntaxFactory.ArgumentList(SyntaxFactory.SingletonSeparatedList(arguments[0])));
                return aggregate.WithExpression(aggregateAccess.WithExpression(select))
                    .WithArgumentList(aggregate.ArgumentList.WithArguments(SyntaxFactory.SeparatedList(arguments.Skip(1))));
            });

            // q.Where(...).AsAsyncEnumerable() -> q.AsAsyncEnumerable().Where(...), the call's other annotations (the chain's end) kept.
            marked = marked.ReplaceNodes(marked.GetAnnotatedNodes(removedAnnotation), (_, rewritten) =>
                ((MemberAccessExpressionSyntax)((InvocationExpressionSyntax)rewritten).Expression).Expression
                .WithTriviaFrom(rewritten)
                .WithAdditionalAnnotations(new[] { outerAnnotation, typedAnnotation }.Where(rewritten.HasAnnotation)));

            var markedInvocation = (InvocationExpressionSyntax)marked.GetAnnotatedNodes(operatorAnnotation).Single();
            var receiver = ((MemberAccessExpressionSyntax)markedInvocation.Expression).Expression;
            var asEnumerable = SyntaxFactory.InvocationExpression(
                    SyntaxFactory.MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, receiver.WithoutTrailingTrivia(),
                        SyntaxFactory.IdentifierName(async ? "AsAsyncEnumerable" : "AsEnumerable")))
                .WithTrailingTrivia(receiver.GetTrailingTrivia())
                .WithAdditionalAnnotations(asEnumerableAnnotation);
            var newDocument = document.WithSyntaxRoot(marked.ReplaceNode(receiver, asEnumerable));

            if (await newDocument.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false) is not { } newModel
                || await newDocument.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false) is not { } fixedRoot)
            {
                return null;
            }

            var newOperator = fixedRoot.GetAnnotatedNodes(operatorAnnotation).Single();
            var newOuter = fixedRoot.GetAnnotatedNodes(outerAnnotation).Single();
            var newScope = fixedRoot.GetAnnotatedNodes(scopeAnnotation).Single();
            var newAsEnumerable = newModel.GetSymbolInfo(fixedRoot.GetAnnotatedNodes(asEnumerableAnnotation).Single(), cancellationToken).Symbol;
            if (!(async ? IsAsyncEnumerable(newModel.GetSymbolInfo(newOperator, cancellationToken).Symbol) : IsEnumerable(newModel.GetSymbolInfo(newOperator, cancellationToken).Symbol))
                || !(async ? IsEntityFrameworkAsAsyncEnumerable(newAsEnumerable) : IsEnumerable(newAsEnumerable))
                || oldType != null && newModel.GetTypeInfo(fixedRoot.GetAnnotatedNodes(typedAnnotation).Single(), cancellationToken).Type?.ToDisplayString() != oldType.ToDisplayString()
                || newModel.GetDiagnostics(newScope.Span, cancellationToken).Count(d => d.Severity == DiagnosticSeverity.Error) > oldErrors)
            {
                return null;
            }

            // Nothing after it a query again (AsQueryable() over the client's objects: EnumerableQuery, which EF Core's operators refuse).
            for (var step = newOperator; step != newOuter.Parent && step != null; step = step.Parent)
            {
                if (step is InvocationExpressionSyntax && IsQueryable(newModel.GetTypeInfo(step, cancellationToken).Type))
                {
                    return null;
                }
            }

            return newDocument;
        }
    }

    /// <summary>Whether an argument means the same evaluated on the client: a lambda (or a value that isn't code) whose reads are.</summary>
    private static bool SameOnTheClient(IOperation argument)
    {
        var value = argument;
        while (value is IConversionOperation or IDelegateCreationOperation)
        {
            value = value is IConversionOperation conversion ? conversion.Operand : ((IDelegateCreationOperation)value).Target;
        }

        // A method group or a delegate (or expression) held elsewhere: what it reads can't be checked here.
        if (value is not IAnonymousFunctionOperation && argument.Type is INamedTypeSymbol type
            && (type.TypeKind == TypeKind.Delegate || type.Name == "Expression" && InNamespace(type, "System", "Linq", "Expressions")))
        {
            return false;
        }

        foreach (var operation in argument.DescendantsAndSelf())
        {
            switch (operation)
            {
                case IMethodReferenceOperation:
                    return false;
                case IPropertyReferenceOperation { Property: var property } when !Loaded(property, property.Type):
                case IFieldReferenceOperation { Field: var field } when !Loaded(field, field.Type):
                    return false;

                // a.Site.Trim(), a.Site.Length: throws on the client for a null field, which SOQL reads as null.
                case IInvocationOperation { Instance: { } instance } when NullableField(instance):
                case IPropertyReferenceOperation { Instance: { } owner } when NullableField(owner):
                    return false;

                // Text the record has, compared or passed on (==, Equals, StartsWith, Contains, a list's Contains): SOQL compares it case-insensitively.
                case IBinaryOperation binary when IsText(binary.LeftOperand) && ReadsRecord(binary.LeftOperand) || IsText(binary.RightOperand) && ReadsRecord(binary.RightOperand):
                case IIsPatternOperation pattern when IsText(pattern.Value) && ReadsRecord(pattern.Value):
                case ISwitchExpressionOperation @switch when IsText(@switch.Value) && ReadsRecord(@switch.Value):
                case IInvocationOperation call when (call.Instance is { } i && IsText(i) && ReadsRecord(i)) || call.Arguments.Any(a => IsText(a.Value) && ReadsRecord(a.Value)):
                    return false;
            }
        }

        return true;
    }

    private static bool IsText(IOperation operation) => operation.Type?.SpecialType == SpecialType.System_String;

    // Whether an operand reads a lambda's parameter (the record, or a row of the query).
    private static bool ReadsRecord(IOperation operation)
        => operation.DescendantsAndSelf().OfType<IParameterReferenceOperation>().Any(p => p.Parameter.ContainingSymbol is IMethodSymbol { MethodKind: MethodKind.AnonymousFunction });

    // A nullable field (or one whose nullability isn't known) of a reference type, read without ?.
    private static bool NullableField(IOperation instance)
    {
        while (instance is IConversionOperation conversion)
        {
            instance = conversion.Operand;
        }

        // The member's declared type (a.Site! still reads a field that may be null).
        var type = instance switch
        {
            IPropertyReferenceOperation property => property.Property.Type,
            IFieldReferenceOperation field => field.Field.Type,
            _ => null
        };
        return type is { IsReferenceType: true, NullableAnnotation: not NullableAnnotation.NotAnnotated };
    }

    // System.Linq.Enumerable's (LINQ to objects).
    private static bool IsEnumerable(ISymbol? symbol)
        => symbol is IMethodSymbol { ContainingType: { Name: "Enumerable" } type } && InNamespace(type, "System", "Linq");

    // System.Linq.AsyncEnumerable's (LINQ to objects over IAsyncEnumerable: the BCL's from .NET 10, or System.Linq.Async's).
    private static bool IsAsyncEnumerable(ISymbol? symbol)
        => symbol is IMethodSymbol { ContainingType: { Name: "AsyncEnumerable" } type } && InNamespace(type, "System", "Linq");

    // EF Core's AsAsyncEnumerable() (EntityFrameworkQueryableExtensions', or DbSet's own), which runs the query.
    private static bool IsEntityFrameworkAsAsyncEnumerable(ISymbol? symbol)
        => symbol is IMethodSymbol { Name: "AsAsyncEnumerable", ContainingType: { } type } && InNamespace(type, "Microsoft", "EntityFrameworkCore");

    private static bool IsQueryable(ITypeSymbol? type)
        => type != null && (type is INamedTypeSymbol { Name: "IQueryable" } && InNamespace(type, "System", "Linq")
                            || type.AllInterfaces.Any(i => i.Name == "IQueryable" && InNamespace(i, "System", "Linq")));

    private static bool InNamespace(ISymbol symbol, params string[] names)
    {
        var ns = symbol.ContainingNamespace;
        for (var i = names.Length - 1; i >= 0; i--, ns = ns.ContainingNamespace)
        {
            if (ns == null || ns.Name != names[i])
            {
                return false;
            }
        }

        return ns is { IsGlobalNamespace: true };
    }

    /// <summary>
    /// Whether a member read on the client has what the query would have read: a framework type's (<c>string.Length</c>,
    /// <c>IGrouping.Key</c>), or a plain value (not a navigation or complex property, which aren't loaded).
    /// </summary>
    private static bool Loaded(ISymbol member, ITypeSymbol memberType)
    {
        if (InSystem(member.ContainingType.ContainingNamespace))
        {
            return true;
        }

        var type = memberType is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
            ? nullable.TypeArguments[0]
            : memberType;
        return type.SpecialType != SpecialType.None || type.TypeKind == TypeKind.Enum
               || type is IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_Byte }
               || type is INamedTypeSymbol { IsValueType: true, Arity: 0 } && InSystem(type.ContainingNamespace);   // Guid, DateTimeOffset, DateOnly, ...

        static bool InSystem(INamespaceSymbol? ns)
        {
            for (; ns is { IsGlobalNamespace: false }; ns = ns.ContainingNamespace)
            {
                if (ns.ContainingNamespace.IsGlobalNamespace)
                {
                    return ns.Name == "System";
                }
            }

            return false;
        }
    }
}
