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

namespace Sussman.EntityFrameworkCore.Salesforce.CodeFixes;

/// <summary>
/// For SFEF101 (operators whose message suggests the client: <c>Union</c>, <c>Concat</c>, <c>SkipWhile</c>, ...) and SFEF102
/// (filters): evaluates the operator on the client, inserting <c>AsEnumerable()</c> before it. The query up to there still
/// runs in Salesforce.
/// </summary>
/// <remarks>
/// Offered only where that keeps the code's meaning and compiling: the operator then binds to <c>Enumerable</c>'s, the
/// whole expression keeps its type (or is a <c>foreach</c>'s collection), the code has no new errors (so no async operator
/// follows), it isn't inside another query's lambda, and no lambda from there on reads a property of a non-framework type
/// that isn't a plain value (a navigation or complex property, which isn't loaded on the client).
/// </remarks>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(SalesforceClientEvaluationCodeFix)), Shared]
public sealed class SalesforceClientEvaluationCodeFix : CodeFixProvider
{
    internal const string Title = "Evaluate on the client (AsEnumerable())";

    // The analyzer's property for diagnostics where evaluating on the client is what the message suggests.
    private const string ClientEvaluationProperty = "ClientEvaluation";

    public override ImmutableArray<string> FixableDiagnosticIds { get; } = ImmutableArray.Create("SFEF101", "SFEF102");

    public override FixAllProvider GetFixAllProvider() => WellKnownFixAllProviders.BatchFixer;

    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        foreach (var diagnostic in context.Diagnostics)
        {
            if (!diagnostic.Properties.ContainsKey(ClientEvaluationProperty))
            {
                continue;
            }

            var fixedDocument = await FixAsync(context.Document, diagnostic, context.CancellationToken).ConfigureAwait(false);
            if (fixedDocument != null)
            {
                context.RegisterCodeFix(CodeAction.Create(Title, _ => Task.FromResult(fixedDocument), equivalenceKey: Title), diagnostic);
            }
        }
    }

    private static async Task<Document?> FixAsync(Document document, Diagnostic diagnostic, CancellationToken cancellationToken)
    {
        if (await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false) is not { } root
            || await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false) is not { } model)
        {
            return null;
        }

        // The operator's name (SFEF102 carries it as its additional location), in receiver.Operator(...).
        var span = (diagnostic.AdditionalLocations.FirstOrDefault() ?? diagnostic.Location).SourceSpan;
        if (root.FindNode(span, getInnermostNodeForTie: true) is not SimpleNameSyntax name
            || name.Parent is not MemberAccessExpressionSyntax { RawKind: (int)SyntaxKind.SimpleMemberAccessExpression, Parent: InvocationExpressionSyntax invocation } access
            || access.Name != name)
        {
            return null;
        }

        // Inside another query's lambda (an expression tree), AsEnumerable would change what's translated.
        if (invocation.Ancestors().Any(n => n is QueryExpressionSyntax
                || n is AnonymousFunctionExpressionSyntax && model.GetTypeInfo(n, cancellationToken).ConvertedType is INamedTypeSymbol
                    { Name: "Expression", ContainingNamespace: { Name: "Expressions", ContainingNamespace: { Name: "Linq", ContainingNamespace.Name: "System" } } }))
        {
            return null;
        }

        // The whole fluent chain from the operator on (receiver.Operator(...).ToList()...), whose lambdas will run on the client.
        ExpressionSyntax outer = invocation;
        while (outer.Parent is MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax next } member && member.Expression == outer)
        {
            outer = next;
        }

        for (SyntaxNode? step = invocation; step != null && step != outer.Parent; step = step.Parent)
        {
            if (step is InvocationExpressionSyntax call
                && call.ArgumentList.Arguments.SelectMany(a => a.DescendantNodesAndSelf()).OfType<AnonymousFunctionExpressionSyntax>()
                    .SelectMany(l => l.Body.DescendantNodesAndSelf()).OfType<MemberAccessExpressionSyntax>()
                    .Any(m => model.GetSymbolInfo(m, cancellationToken).Symbol is IPropertySymbol property && !Loaded(property)))
            {
                return null;
            }
        }

        var oldType = outer.Parent is ForEachStatementSyntax ? null : model.GetTypeInfo(outer, cancellationToken).Type;
        var oldErrors = model.GetDiagnostics(cancellationToken: cancellationToken).Count(d => d.Severity == DiagnosticSeverity.Error);

        // receiver.Operator(...) -> receiver.AsEnumerable().Operator(...), the receiver's trailing trivia (a line break) kept after it.
        var operatorAnnotation = new SyntaxAnnotation();
        var asEnumerableAnnotation = new SyntaxAnnotation();
        var outerAnnotation = new SyntaxAnnotation();
        var receiver = access.Expression;
        var asEnumerable = SyntaxFactory.InvocationExpression(
                SyntaxFactory.MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, receiver.WithoutTrailingTrivia(), SyntaxFactory.IdentifierName("AsEnumerable")))
            .WithTrailingTrivia(receiver.GetTrailingTrivia())
            .WithAdditionalAnnotations(asEnumerableAnnotation);
        var marked = root.ReplaceNodes([outer, invocation], (original, rewritten) => original == invocation && original == outer
            ? rewritten.WithAdditionalAnnotations(operatorAnnotation, outerAnnotation)
            : rewritten.WithAdditionalAnnotations(original == invocation ? operatorAnnotation : outerAnnotation));
        var markedInvocation = (InvocationExpressionSyntax)marked.GetAnnotatedNodes(operatorAnnotation).Single();
        var newRoot = marked.ReplaceNode(((MemberAccessExpressionSyntax)markedInvocation.Expression).Expression, asEnumerable);
        var newDocument = document.WithSyntaxRoot(newRoot);

        if (await newDocument.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false) is not { } newModel
            || await newDocument.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false) is not { } fixedRoot)
        {
            return null;
        }

        var newOperator = fixedRoot.GetAnnotatedNodes(operatorAnnotation).Single();
        var newAsEnumerable = fixedRoot.GetAnnotatedNodes(asEnumerableAnnotation).Single();
        var newOuter = fixedRoot.GetAnnotatedNodes(outerAnnotation).Single();
        if (!IsEnumerable(newModel.GetSymbolInfo(newOperator, cancellationToken).Symbol)
            || !IsEnumerable(newModel.GetSymbolInfo(newAsEnumerable, cancellationToken).Symbol)
            || oldType != null && newModel.GetTypeInfo(newOuter, cancellationToken).Type?.ToDisplayString() != oldType.ToDisplayString()
            || newModel.GetDiagnostics(cancellationToken: cancellationToken).Count(d => d.Severity == DiagnosticSeverity.Error) > oldErrors)
        {
            return null;
        }

        return newDocument;
    }

    // System.Linq.Enumerable's (LINQ to objects).
    private static bool IsEnumerable(ISymbol? symbol)
        => symbol is IMethodSymbol { ContainingType: { Name: "Enumerable", ContainingNamespace: { Name: "Linq", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } } };

    /// <summary>
    /// Whether a property read on the client has what the query would have read: a framework type's (<c>string.Length</c>,
    /// <c>IGrouping.Key</c>), or a plain value (not a navigation or complex property, which aren't loaded).
    /// </summary>
    private static bool Loaded(IPropertySymbol property)
    {
        if (InSystem(property.ContainingType.ContainingNamespace))
        {
            return true;
        }

        var type = property.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
            ? nullable.TypeArguments[0]
            : property.Type;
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
