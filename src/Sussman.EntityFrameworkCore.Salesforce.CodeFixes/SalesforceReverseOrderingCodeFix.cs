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

namespace Sussman.EntityFrameworkCore.Salesforce.CodeFixes;

/// <summary>
/// For SFEF101 on <c>Reverse()</c> right after an ordering: orders the other way instead.
/// <c>OrderBy(a =&gt; a.Name).ThenByDescending(a =&gt; a.Site).Reverse()</c> becomes
/// <c>OrderByDescending(a =&gt; a.Name).ThenBy(a =&gt; a.Site)</c>.
/// </summary>
/// <remarks>
/// That's the same rows in the same order: nulls sort first ascending and last descending (in LINQ, and in Salesforce
/// as the provider sends descending orderings, with NULLS LAST), so reversing each
/// direction moves them as reversing the rows does, and the order of rows with equal keys isn't defined either way (a query
/// has no order besides its ORDER BY). Offered only when <c>Reverse()</c> directly follows <c>OrderBy</c>/<c>ThenBy</c> (or
/// <c>Order</c>) calls of <c>Queryable</c> (or of <c>Enumerable</c>, on a child relationship in a query:
/// <c>a.Contacts.OrderBy(...).Reverse()</c>), with nothing between them, and where the code keeps compiling with the type it
/// had: <c>var q = query.OrderBy(...).Reverse()</c> would become an <c>IOrderedQueryable</c>.
/// </remarks>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(SalesforceReverseOrderingCodeFix)), Shared]
public sealed class SalesforceReverseOrderingCodeFix : CodeFixProvider
{
    internal const string Title = "Order the other way instead of Reverse()";

    private static readonly Dictionary<string, string> Opposites = new()
    {
        ["OrderBy"] = "OrderByDescending",
        ["OrderByDescending"] = "OrderBy",
        ["ThenBy"] = "ThenByDescending",
        ["ThenByDescending"] = "ThenBy",
        ["Order"] = "OrderDescending",
        ["OrderDescending"] = "Order"
    };

    public override ImmutableArray<string> FixableDiagnosticIds { get; } = ImmutableArray.Create("SFEF101");

    public override FixAllProvider GetFixAllProvider() => WellKnownFixAllProviders.BatchFixer;

    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        foreach (var diagnostic in context.Diagnostics)
        {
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

        // receiver.Reverse(), the receiver a chain of orderings: x.OrderBy(...).ThenBy(...).
        if (root.FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true) is not SimpleNameSyntax { Identifier.Text: "Reverse" } name
            || name.Parent is not MemberAccessExpressionSyntax { RawKind: (int)SyntaxKind.SimpleMemberAccessExpression, Parent: InvocationExpressionSyntax { ArgumentList.Arguments.Count: 0 } reverse } access
            || access.Name != name
            || Linq(model.GetSymbolInfo(reverse, cancellationToken).Symbol) is not { } linq)
        {
            return null;
        }

        var orderings = new List<SimpleNameSyntax>();
        for (var current = access.Expression; ; )
        {
            if (current is not InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { RawKind: (int)SyntaxKind.SimpleMemberAccessExpression } member } call
                || !Opposites.ContainsKey(member.Name.Identifier.Text)
                || member.Name is not IdentifierNameSyntax and not GenericNameSyntax
                || Linq(model.GetSymbolInfo(call, cancellationToken).Symbol) != linq)
            {
                return null;
            }

            orderings.Add(member.Name);
            if (!member.Name.Identifier.Text.StartsWith("ThenBy", System.StringComparison.Ordinal))
            {
                break;   // OrderBy, OrderByDescending, Order or OrderDescending: the chain's first ordering.
            }

            current = member.Expression;
        }

        // The type the whole chain ends up as (what it's converted to: a declared local, an argument, ...), and the errors around it.
        ExpressionSyntax outer = reverse;
        while (outer.Parent is MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax next } following && following.Expression == outer)
        {
            outer = next;
        }

        var scope = outer.AncestorsAndSelf().FirstOrDefault(n => n is StatementSyntax or MemberDeclarationSyntax or ArrowExpressionClauseSyntax) ?? outer;
        // A foreach's collection only needs to stay enumerable (checked with the errors).
        var oldType = outer.Parent is ForEachStatementSyntax ? null : model.GetTypeInfo(outer, cancellationToken).ConvertedType?.ToDisplayString();
        var oldErrors = model.GetDiagnostics(scope.Span, cancellationToken).Count(d => d.Severity == DiagnosticSeverity.Error);

        var outerAnnotation = new SyntaxAnnotation();
        var scopeAnnotation = new SyntaxAnnotation();
        var reverseAnnotation = new SyntaxAnnotation();
        var marked = root.ReplaceNodes(new SyntaxNode[] { scope, outer, reverse }.Distinct(), (original, rewritten) => rewritten.WithAdditionalAnnotations(
            new[] { (scope, scopeAnnotation), (outer, outerAnnotation), (reverse, reverseAnnotation) }.Where(p => p.Item1 == original).Select(p => p.Item2)));

        // Each ordering the other way, then the receiver in place of receiver.Reverse() (keeping Reverse()'s trailing trivia).
        var markedReverse = (InvocationExpressionSyntax)marked.GetAnnotatedNodes(reverseAnnotation).Single();
        var receiver = ((MemberAccessExpressionSyntax)markedReverse.Expression).Expression;
        var names = receiver.DescendantNodesAndSelf().OfType<SimpleNameSyntax>()
            .Where(n => orderings.Any(o => o.Span == n.Span && o.Identifier.Text == n.Identifier.Text) && n.Parent is MemberAccessExpressionSyntax m && m.Name == n);
        var reordered = receiver.ReplaceNodes(names, (original, _) => original.WithIdentifier(
            SyntaxFactory.Identifier(original.Identifier.LeadingTrivia, Opposites[original.Identifier.Text], original.Identifier.TrailingTrivia)));
        var newDocument = document.WithSyntaxRoot(marked.ReplaceNode(markedReverse,
            markedReverse.CopyAnnotationsTo(reordered.WithTrailingTrivia(markedReverse.GetTrailingTrivia()))!));

        if (await newDocument.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false) is not { } newModel
            || await newDocument.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false) is not { } fixedRoot)
        {
            return null;
        }

        var newOuter = (ExpressionSyntax)fixedRoot.GetAnnotatedNodes(outerAnnotation).Single();
        var newScope = fixedRoot.GetAnnotatedNodes(scopeAnnotation).Single();
        var newOrdering = fixedRoot.GetAnnotatedNodes(reverseAnnotation).Single();
        return Linq(newModel.GetSymbolInfo(newOrdering, cancellationToken).Symbol) == linq
               && (oldType == null || newModel.GetTypeInfo(newOuter, cancellationToken).ConvertedType?.ToDisplayString() == oldType)
               && newModel.GetDiagnostics(newScope.Span, cancellationToken).Count(d => d.Severity == DiagnosticSeverity.Error) <= oldErrors
            ? newDocument
            : null;
    }

    // System.Linq.Queryable's, or Enumerable's (the analyzer reports those only on a child relationship in a query, which
    // the provider translates as a subquery).
    private static string? Linq(ISymbol? symbol)
        => symbol is IMethodSymbol { ContainingType: { Name: "Queryable" or "Enumerable", ContainingNamespace: { Name: "Linq", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } } type }
            ? type.Name
            : null;
}
