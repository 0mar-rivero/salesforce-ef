using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Sussman.EntityFrameworkCore.Salesforce.Generators;

/// <summary>
/// Flags LINQ that the Salesforce provider can't translate to SOQL, as it's written rather than when the query runs:
/// operators SOQL has no equivalent for (set operations, <c>Reverse</c>, <c>SkipWhile</c>, ...), <c>Last</c> without an
/// order, groups returned as such, and filters SOQL can't express (two fields compared, computed or transformed fields).
/// </summary>
/// <remarks>
/// Only queries written directly on a context's <c>DbSet</c> (or <c>Set&lt;T&gt;()</c>) are checked, and only for contexts
/// over Salesforce: every context, in a project that references no other EF Core database provider; otherwise those
/// configured with <c>UseSalesforce</c> in the project (their <c>OnConfiguring</c>, or <c>AddDbContext&lt;T&gt;</c> and
/// the like). Everything else is left to the provider's own errors when the query runs.
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class SalesforceQueryAnalyzer : DiagnosticAnalyzer
{
    private const string Category = "Sussman.EntityFrameworkCore.Salesforce";

    internal static readonly DiagnosticDescriptor UnsupportedOperator = new(
        "SFEF101", "LINQ operator can't be translated to SOQL",
        "{0} can't be translated to SOQL: {1}",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true);

    internal static readonly DiagnosticDescriptor UntranslatableFilter = new(
        "SFEF102", "Filter can't be translated to SOQL",
        "This filter can't be translated to SOQL: {0}",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true);

    internal static readonly DiagnosticDescriptor LastWithoutOrder = new(
        "SFEF103", "Last needs an order",
        "{0} needs an order: SOQL has no last row otherwise. Add OrderBy(...) before it, or use First with the order reversed.",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(UnsupportedOperator, UntranslatableFilter, LastWithoutOrder);

    // Operators SOQL has nothing for (the provider refuses them).
    private static readonly Dictionary<string, string> Operators = new()
    {
        ["Union"] = "SOQL has no UNION. Combine the filters in one query (with ||), or combine the results on the client (AsEnumerable().Union(...))",
        ["UnionBy"] = "SOQL has no UNION. Combine the filters in one query (with ||), or combine the results on the client",
        ["Concat"] = "SOQL has no UNION ALL. Run the queries separately and concatenate the results on the client",
        ["Intersect"] = "SOQL has no INTERSECT. Combine the filters in one query (with &&)",
        ["IntersectBy"] = "SOQL has no INTERSECT. Combine the filters in one query (with &&)",
        ["Except"] = "SOQL has no EXCEPT. Combine the filters in one query (with && and !)",
        ["ExceptBy"] = "SOQL has no EXCEPT. Combine the filters in one query (with && and !)",
        ["Reverse"] = "SOQL has no row order to reverse. Order by the opposite direction (OrderByDescending)",
        ["SkipWhile"] = "SOQL can't skip rows by a condition. Filter with Where, or skip on the client after AsEnumerable()",
        ["TakeWhile"] = "SOQL can't stop at a condition. Filter with Where, or take on the client after AsEnumerable()",
        ["TakeLast"] = "SOQL has no last rows. Order the other way and use Take",
        ["SkipLast"] = "SOQL can't skip the last rows. Order the other way and use Skip",
        ["Append"] = "a query can't add rows. Add them on the client after AsEnumerable()",
        ["Prepend"] = "a query can't add rows. Add them on the client after AsEnumerable()",
        ["Zip"] = "SOQL can't pair rows of two queries. Pair them on the client",
        ["Aggregate"] = "SOQL has no custom aggregates. Use Sum, Count, Min, Max or Average, or aggregate on the client"
    };

    // Methods taking a predicate, whose lambda becomes the query's WHERE.
    private static readonly HashSet<string> PredicateMethods =
    [
        "Where", "Any", "All", "Count", "LongCount", "First", "FirstOrDefault", "Single", "SingleOrDefault", "Last", "LastOrDefault",
        "AnyAsync", "AllAsync", "CountAsync", "LongCountAsync", "FirstAsync", "FirstOrDefaultAsync", "SingleAsync", "SingleOrDefaultAsync",
        "LastAsync", "LastOrDefaultAsync"
    ];

    // String methods on a field the provider translates (prefixes, parts, comparisons).
    private static readonly HashSet<string> StringMethods = ["StartsWith", "EndsWith", "Contains", "Equals", "CompareTo", "ToString", "GetHashCode"];

    // Case conversions, which SOQL doesn't need: it compares text case-insensitively (the provider refuses them).
    private static readonly HashSet<string> CaseConversions = ["ToUpper", "ToLower", "ToUpperInvariant", "ToLowerInvariant"];

    // Materializing groups (GroupBy without a Select of the key and aggregates).
    private static readonly HashSet<string> Materializing =
    [
        "ToList", "ToArray", "ToListAsync", "ToArrayAsync", "AsEnumerable", "AsAsyncEnumerable", "First", "FirstOrDefault", "Single", "SingleOrDefault",
        "FirstAsync", "FirstOrDefaultAsync", "SingleAsync", "SingleOrDefaultAsync", "ToDictionary", "ToDictionaryAsync", "ToLookup"
    ];

    // EF Core database providers other than Salesforce's: with one referenced, only contexts seen configured for Salesforce are checked.
    private static readonly string[] OtherProviders =
    [
        "Microsoft.EntityFrameworkCore.SqlServer", "Microsoft.EntityFrameworkCore.Sqlite", "Microsoft.EntityFrameworkCore.InMemory",
        "Microsoft.EntityFrameworkCore.Cosmos", "Npgsql.EntityFrameworkCore.PostgreSQL", "Pomelo.EntityFrameworkCore.MySql", "MySql.EntityFrameworkCore",
        "Oracle.EntityFrameworkCore", "MongoDB.EntityFrameworkCore", "FirebirdSql.EntityFrameworkCore.Firebird", "EntityFrameworkCore.Jet",
        "IBM.EntityFrameworkCore", "Microsoft.EntityFrameworkCore.SqlServer.Abstractions"
    ];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var compilation = start.Compilation;
            if (compilation.GetTypeByMetadataName("Microsoft.EntityFrameworkCore.DbContext") is not { } dbContext
                || compilation.GetTypeByMetadataName("Microsoft.EntityFrameworkCore.DbSet`1") is not { } dbSet
                || compilation.GetTypeByMetadataName("System.Linq.Queryable") is not { } queryable)
            {
                return;
            }

            // Only where the Salesforce provider is referenced.
            if (!compilation.ReferencedAssemblyNames.Any(a => a.Name == "Sussman.EntityFrameworkCore.Salesforce"))
            {
                return;
            }

            var onlyConfigured = compilation.ReferencedAssemblyNames.Any(a => OtherProviders.Contains(a.Name));
            var salesforceContexts = onlyConfigured ? SalesforceContexts(compilation, dbContext, start.CancellationToken) : null;
            var analyzer = new QueryAnalysis(dbContext, dbSet, queryable, salesforceContexts);
            start.RegisterOperationAction(analyzer.Analyze, OperationKind.Invocation);
        });
    }

    /// <summary>The contexts configured with <c>UseSalesforce</c>... in the compilation (in a project with other providers too).</summary>
    private static HashSet<INamedTypeSymbol> SalesforceContexts(Compilation compilation, INamedTypeSymbol dbContext, System.Threading.CancellationToken cancellationToken)
    {
        var contexts = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var tree in compilation.SyntaxTrees)
        {
            var text = tree.GetText(cancellationToken).ToString();
            if (!text.Contains("UseSalesforce") && !text.Contains("SalesforceDbContext"))
            {
                continue;
            }

            // Once, before the operations are analyzed, and only for files that configure Salesforce: so that diagnostics
            // are reported as code is edited (a compilation end action would only report them on full builds).
#pragma warning disable RS1030
            var model = compilation.GetSemanticModel(tree);
#pragma warning restore RS1030
            foreach (var invocation in tree.GetRoot(cancellationToken).DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                var name = invocation.Expression switch
                {
                    MemberAccessExpressionSyntax member => member.Name.Identifier.Text,
                    SimpleNameSyntax simple => simple.Identifier.Text,
                    _ => null
                };
                if (name is "AddSalesforceDbContext" or "AddKeyedSalesforceDbContext" or "EnrichSalesforceDbContext"
                    && model.GetSymbolInfo(invocation, cancellationToken).Symbol is IMethodSymbol { TypeArguments.Length: 1 } registration
                    && registration.TypeArguments[0] is INamedTypeSymbol registered)
                {
                    contexts.Add(registered);
                    continue;
                }

                if (name is not ("UseSalesforce" or "UseSalesforceInMemory"))
                {
                    continue;
                }

                // In a context's OnConfiguring, or a lambda passed to AddDbContext<T>(...) and the like, or a DbContextOptionsBuilder<T>.
                foreach (var ancestor in invocation.Ancestors())
                {
                    if (ancestor is MethodDeclarationSyntax { Identifier.Text: "OnConfiguring" } method
                        && model.GetDeclaredSymbol(method, cancellationToken)?.ContainingType is { } owner && Derives(owner, dbContext))
                    {
                        contexts.Add(owner);
                        break;
                    }

                    if (ancestor is InvocationExpressionSyntax outer && outer != invocation
                        && model.GetSymbolInfo(outer, cancellationToken).Symbol is IMethodSymbol { TypeArguments.Length: > 0 } generic
                        && generic.TypeArguments.OfType<INamedTypeSymbol>().FirstOrDefault(t => Derives(t, dbContext)) is { } configured)
                    {
                        contexts.Add(configured);
                        break;
                    }
                }

                if (model.GetTypeInfo(invocation, cancellationToken).Type is INamedTypeSymbol { TypeArguments.Length: 1 } builder
                    && builder.TypeArguments[0] is INamedTypeSymbol builderOf && Derives(builderOf, dbContext))
                {
                    contexts.Add(builderOf);
                }
            }
        }

        return contexts;
    }

    private static bool Derives(ITypeSymbol type, INamedTypeSymbol baseType)
    {
        for (var current = type.BaseType; current != null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, baseType))
            {
                return true;
            }
        }

        return false;
    }

    private sealed class QueryAnalysis(INamedTypeSymbol dbContext, INamedTypeSymbol dbSet, INamedTypeSymbol queryable, HashSet<INamedTypeSymbol>? salesforceContexts)
    {
        public void Analyze(OperationAnalysisContext context)
        {
            var invocation = (IInvocationOperation)context.Operation;
            var method = invocation.TargetMethod;
            if (!IsQueryOperator(method) || Root(invocation) is not { } root || !IsSalesforce(root))
            {
                return;
            }

            var location = (invocation.Syntax as InvocationExpressionSyntax)?.Expression is MemberAccessExpressionSyntax member
                ? member.Name.GetLocation()
                : invocation.Syntax.GetLocation();

            if (Operators.TryGetValue(method.Name, out var reason) && SymbolEqualityComparer.Default.Equals(method.ContainingType, queryable))
            {
                context.ReportDiagnostic(Diagnostic.Create(UnsupportedOperator, location, method.Name, reason));
                return;
            }

            if (method.Name is "Last" or "LastOrDefault" or "LastAsync" or "LastOrDefaultAsync" && !IsOrdered(invocation))
            {
                context.ReportDiagnostic(Diagnostic.Create(LastWithoutOrder, location, method.Name));
            }

            if (method.Name == "GroupBy" && method.Parameters.Length == 2
                && Consumer(invocation) is { } consumer && Materializing.Contains(consumer.TargetMethod.Name))
            {
                context.ReportDiagnostic(Diagnostic.Create(UnsupportedOperator, location, "GroupBy",
                    "SOQL can't return groups of records. Follow GroupBy with a Select of the key and aggregates, e.g. .Select(g => new { g.Key, Count = g.Count() })"));
            }

            if (PredicateMethods.Contains(method.Name) && invocation.Arguments.Length > 1
                && invocation.Arguments[1].Value.DescendantsAndSelf().OfType<IAnonymousFunctionOperation>().FirstOrDefault() is { Symbol.Parameters.Length: 1 } predicate)
            {
                var parameter = predicate.Symbol.Parameters[0];
                foreach (var problem in Filters(predicate, parameter).Take(1))
                {
                    context.ReportDiagnostic(Diagnostic.Create(UntranslatableFilter, problem.Location, problem.Reason));
                }
            }
        }

        // Extension methods of IQueryable<T> (Queryable's, EF Core's, the provider's): the query's operators.
        private static bool IsQueryOperator(IMethodSymbol method)
            => method.IsExtensionMethod && method.Parameters.Length > 0
               && method.Parameters[0].Type is INamedTypeSymbol { Name: "IQueryable" or "IOrderedQueryable" or "DbSet" or "IIncludableQueryable" };

        /// <summary>The context type a query starts from (its DbSet property, or Set&lt;T&gt;()), or null.</summary>
        private INamedTypeSymbol? Root(IInvocationOperation invocation)
        {
            IOperation? current = invocation;
            while (current is IInvocationOperation { TargetMethod: var method } call && IsQueryOperator(method) && call.Arguments.Length > 0)
            {
                current = Unwrap(call.Arguments[0].Value);
            }

            return current switch
            {
                IPropertyReferenceOperation { Type: INamedTypeSymbol type, Instance.Type: INamedTypeSymbol owner }
                    when SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, dbSet) && Derives(owner, dbContext) => owner,
                IInvocationOperation { TargetMethod.Name: "Set", Type: INamedTypeSymbol type, Instance.Type: INamedTypeSymbol owner }
                    when SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, dbSet) && Derives(owner, dbContext) => owner,
                _ => null
            };
        }

        private bool IsSalesforce(INamedTypeSymbol contextType)
            => salesforceContexts == null || salesforceContexts.Contains(contextType)
               || salesforceContexts.Any(c => Derives(contextType, c));

        private static bool IsOrdered(IInvocationOperation invocation)
        {
            IOperation? current = invocation;
            while (current is IInvocationOperation call && call.Arguments.Length > 0)
            {
                if (call != invocation && call.TargetMethod.Name is "OrderBy" or "OrderByDescending" or "ThenBy" or "ThenByDescending" or "Order" or "OrderDescending")
                {
                    return true;
                }

                current = Unwrap(call.Arguments[0].Value);
            }

            return false;
        }

        /// <summary>The call the result of <paramref name="invocation"/> is passed to (through conversions), or null.</summary>
        private static IInvocationOperation? Consumer(IOperation invocation)
        {
            var parent = invocation.Parent;
            while (parent is IConversionOperation)
            {
                parent = parent.Parent;
            }

            return parent is IArgumentOperation { Parent: IInvocationOperation consumer } ? consumer : null;
        }

        private static IOperation Unwrap(IOperation operation)
        {
            while (operation is IConversionOperation conversion)
            {
                operation = conversion.Operand;
            }

            return operation;
        }

        /// <summary>The parts of a predicate SOQL can't express (the first, which the provider would report).</summary>
        private static IEnumerable<(Location Location, string Reason)> Filters(IAnonymousFunctionOperation predicate, IParameterSymbol parameter)
        {
            const string Instead = "add a formula field that computes it and filter by that, or filter on the client";
            foreach (var operation in Own(predicate.Body))
            {
                if (operation is IBinaryOperation { OperatorKind: var kind } comparison && IsComparison(kind))
                {
                    var left = Reads(comparison.LeftOperand, parameter);
                    var right = Reads(comparison.RightOperand, parameter);
                    if (left && right)
                    {
                        yield return (comparison.Syntax.GetLocation(),
                            "SOQL compares a field with a value, not with another field: add a formula field that compares them (a checkbox) and filter by it, or filter on the client");
                        continue;
                    }

                    var side = left ? comparison.LeftOperand : right ? comparison.RightOperand : null;
                    if (side != null && Computed(Unwrap(side), parameter, Instead) is { } reason)
                    {
                        yield return (side.Syntax.GetLocation(), reason);
                    }
                }
            }
        }

        /// <summary>Why a side of a comparison that reads a field isn't a field SOQL can compare, or null.</summary>
        private static string? Computed(IOperation side, IParameterSymbol parameter, string instead) => side switch
        {
            IBinaryOperation { OperatorKind: BinaryOperatorKind.Add or BinaryOperatorKind.Subtract or BinaryOperatorKind.Multiply or BinaryOperatorKind.Divide or BinaryOperatorKind.Remainder } arithmetic
                when arithmetic.Type?.SpecialType != SpecialType.System_String
                => $"SOQL filters can't compute with fields (arithmetic): {instead}",
            IPropertyReferenceOperation { Property.Name: "Length", Instance.Type.SpecialType: SpecialType.System_String }
                => $"SOQL has no string length (LEN only exists in formulas): {instead}",
            IInvocationOperation { TargetMethod: { ContainingType.SpecialType: SpecialType.System_String, IsStatic: false, Name: var conversion } }
                when CaseConversions.Contains(conversion)
                => $"SOQL compares text case-insensitively already: compare the field itself, without {conversion}()",
            IInvocationOperation { TargetMethod: { ContainingType.SpecialType: SpecialType.System_String, IsStatic: false, Name: var name } }
                when !StringMethods.Contains(name)
                => $"SOQL can't apply string.{name}() to a field in a filter: {instead} (or, for prefixes and parts, use StartsWith, EndsWith or Contains)",
            IInvocationOperation { TargetMethod.ContainingType: { Name: "Math", ContainingNamespace.Name: "System" } }
                => $"SOQL has no math functions in filters: {instead}",
            IConditionalOperation => "SOQL can't filter by a conditional (?:) of fields: write the condition with && and ||",
            _ => null
        };

        private static bool IsComparison(BinaryOperatorKind kind)
            => kind is BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals or BinaryOperatorKind.LessThan or BinaryOperatorKind.LessThanOrEqual
                or BinaryOperatorKind.GreaterThan or BinaryOperatorKind.GreaterThanOrEqual;

        /// <summary>The predicate's own operations: not those of lambdas in it (subqueries over child relationships, with their own rules).</summary>
        private static IEnumerable<IOperation> Own(IOperation root)
        {
            var stack = new Stack<IOperation>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var operation = stack.Pop();
                yield return operation;
                foreach (var child in operation.ChildOperations)
                {
                    if (child is not IAnonymousFunctionOperation)
                    {
                        stack.Push(child);
                    }
                }
            }
        }

        /// <summary>Whether an operand reads the record (the predicate's parameter), outside nested lambdas.</summary>
        private static bool Reads(IOperation operand, IParameterSymbol parameter)
            => Own(operand).OfType<IParameterReferenceOperation>().Any(p => SymbolEqualityComparer.Default.Equals(p.Parameter, parameter));
    }
}
