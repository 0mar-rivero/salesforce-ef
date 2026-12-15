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
/// client, inserting <c>AsEnumerable()</c> before it. The query up to there still runs in Salesforce.
/// </summary>
/// <remarks>
/// Offered only where that keeps the code compiling and meaning the same:
/// <list type="bullet">
/// <item>The operator then binds to <c>Enumerable</c>'s, and nothing after it is a query again (<c>AsQueryable()</c>).</item>
/// <item>The whole expression keeps its type (or is a <c>foreach</c>'s collection), and its statement has no new errors (so no async operator follows).</item>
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
                || n is AnonymousFunctionExpressionSyntax && model.GetTypeInfo(n, cancellationToken).ConvertedType is INamedTypeSymbol { Name: "Expression" } expression
                && InNamespace(expression, "System", "Linq", "Expressions")))
        {
            return null;
        }

        // The whole fluent chain from the operator on (receiver.Operator(...).ToList()...).
        ExpressionSyntax outer = invocation;
        while (outer.Parent is MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax next } member && member.Expression == outer)
        {
            outer = next;
        }

        // What moves to the client: the filter's arguments (SFEF102), and those of the operators after it not already Enumerable's.
        for (SyntaxNode? step = invocation; step != null && step != outer.Parent; step = step.Parent)
        {
            if (step is not InvocationExpressionSyntax call)
            {
                continue;
            }

            if (model.GetOperation(call, cancellationToken) is not IInvocationOperation operation)
            {
                return null;
            }

            if (call == invocation ? diagnostic.Id == "SFEF102" : !IsEnumerable(operation.TargetMethod))
            {
                if (operation.Arguments.Skip(operation.TargetMethod.IsExtensionMethod ? 1 : 0).Any(a => !SameOnTheClient(a.Value)))
                {
                    return null;
                }
            }
        }

        // The statement's (or member's) errors before and after: with the chain's type kept, the rest of the code binds as before.
        var scope = outer.AncestorsAndSelf().FirstOrDefault(n => n is StatementSyntax or MemberDeclarationSyntax or ArrowExpressionClauseSyntax) ?? outer;
        var oldType = outer.Parent is ForEachStatementSyntax ? null : model.GetTypeInfo(outer, cancellationToken).Type;
        var oldErrors = model.GetDiagnostics(scope.Span, cancellationToken).Count(d => d.Severity == DiagnosticSeverity.Error);

        // receiver.Operator(...) -> receiver.AsEnumerable().Operator(...), the receiver's trailing trivia (a line break) kept after it.
        var operatorAnnotation = new SyntaxAnnotation();
        var asEnumerableAnnotation = new SyntaxAnnotation();
        var outerAnnotation = new SyntaxAnnotation();
        var scopeAnnotation = new SyntaxAnnotation();
        var marked = root.ReplaceNodes(new SyntaxNode[] { scope, outer, invocation }.Distinct(), (original, rewritten) => rewritten.WithAdditionalAnnotations(
            new[] { (scope, scopeAnnotation), (outer, outerAnnotation), (invocation, operatorAnnotation) }.Where(p => p.Item1 == original).Select(p => p.Item2)));
        var markedInvocation = (InvocationExpressionSyntax)marked.GetAnnotatedNodes(operatorAnnotation).Single();
        var receiver = ((MemberAccessExpressionSyntax)markedInvocation.Expression).Expression;
        var asEnumerable = SyntaxFactory.InvocationExpression(
                SyntaxFactory.MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, receiver.WithoutTrailingTrivia(), SyntaxFactory.IdentifierName("AsEnumerable")))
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
        if (!IsEnumerable(newModel.GetSymbolInfo(newOperator, cancellationToken).Symbol)
            || !IsEnumerable(newModel.GetSymbolInfo(fixedRoot.GetAnnotatedNodes(asEnumerableAnnotation).Single(), cancellationToken).Symbol)
            || oldType != null && newModel.GetTypeInfo(newOuter, cancellationToken).Type?.ToDisplayString() != oldType.ToDisplayString()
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
