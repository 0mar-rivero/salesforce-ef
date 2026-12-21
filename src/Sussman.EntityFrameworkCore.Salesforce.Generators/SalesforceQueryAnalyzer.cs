using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Sussman.EntityFrameworkCore.Salesforce.Generators;

/// <summary>
/// Flags LINQ that the Salesforce provider can't translate to SOQL, as it's written rather than when the query runs:
/// operators SOQL has no equivalent for (set operations, <c>Reverse</c>, <c>SkipWhile</c>, ...), <c>Last</c> and
/// <c>ElementAt</c> without an order, groups returned as such, and filters SOQL can't express (two fields compared,
/// computed or transformed fields).
/// </summary>
/// <remarks>
/// Only queries over a context's <c>DbSet</c> (or <c>Set&lt;T&gt;()</c>) are checked: written on it, or through locals assigned
/// from it (<c>var q = context.Accounts.Where(...); q.Last()</c>) when every assignment to them is known.
/// Child relationships in their lambdas (<c>a.Contacts.Last()</c>, <c>Enumerable</c>'s operators) are checked as the
/// provider translates them. Queries passed through helper methods aren't followed. They're checked only for contexts
/// over Salesforce: every context, in a project that references no other EF Core database provider; otherwise those
/// configured with <c>UseSalesforce</c> in the project, in their <c>OnConfiguring</c> (reported as code is edited) or
/// where they're registered (<c>AddDbContext&lt;T&gt;(o =&gt; o.UseSalesforce())</c> and the like, reported on builds).
/// Everything else is left to the provider's own errors when the query runs.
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

    internal static readonly DiagnosticDescriptor NeedsOrder = new(
        "SFEF103", "Last and ElementAt need an order",
        "{0} needs an order: {1}",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true);

    // The same, reported at the end of a build: for contexts registered (not configured in OnConfiguring) in a project with
    // other providers, which only the whole compilation shows to be over Salesforce.
#pragma warning disable RS1019 // Same IDs: the same rules, reported later.
    private static readonly DiagnosticDescriptor UnsupportedOperatorOnBuild = OnBuild(UnsupportedOperator);
    private static readonly DiagnosticDescriptor UntranslatableFilterOnBuild = OnBuild(UntranslatableFilter);
    private static readonly DiagnosticDescriptor NeedsOrderOnBuild = OnBuild(NeedsOrder);
#pragma warning restore RS1019

    private static DiagnosticDescriptor OnBuild(DiagnosticDescriptor live)
        => new(live.Id, live.Title, live.MessageFormat, live.Category, live.DefaultSeverity, live.IsEnabledByDefault,
            customTags: WellKnownDiagnosticTags.CompilationEnd);

    // Operators whose message suggests evaluating them on the client.
    private static readonly HashSet<string> ClientOperators = ["Union", "UnionBy", "Concat", "SkipWhile", "TakeWhile", "Append", "Prepend", "Zip", "Aggregate"];

    private static readonly ImmutableDictionary<string, string?> ClientEvaluation =
        ImmutableDictionary<string, string?>.Empty.Add(SalesforceDiagnosticProperties.ClientEvaluation, "true");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(
        UnsupportedOperator, UntranslatableFilter, NeedsOrder, UnsupportedOperatorOnBuild, UntranslatableFilterOnBuild, NeedsOrderOnBuild);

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
        ["Aggregate"] = "SOQL has no custom aggregates. Use Sum, Count, Min, Max or Average, or aggregate on the client",
        ["Contains"] = "SOQL can't test a query's results for an entity or a computed value. Filter by its fields with Any(x => x.Id == value.Id), test a list of values with Contains on the list, "
                       + "or, in a filter, test an Id or lookup field against a query of another object's Id or lookup field (context.Contacts.Select(c => c.AccountId).Contains(a.Id))",
        ["ContainsAsync"] = "SOQL can't test a query's results for an entity or a computed value. Filter by its fields with AnyAsync(x => x.Id == value.Id)",
        ["Cast"] = "SOQL has no casts of rows. Select the fields instead, or use OfType for a record type",
        ["RightJoin"] = "SOQL joins follow relationships from child to parent. Query the child object and reach the parent through its navigation"
    };

    // Those the provider refuses on a child relationship too (a.Contacts.OrderBy(...).Reverse()), with what to do there.
    private const string CombineChildren = "Select the children of each (...ToList()) and combine them after the query";
    private static readonly Dictionary<string, string> ChildOperators = new()
    {
        ["Union"] = "SOQL has no UNION. Filter the children once (with ||), or " + CombineChildren.ToLowerInvariant(),
        ["UnionBy"] = "SOQL has no UNION. " + CombineChildren,
        ["Concat"] = "SOQL has no UNION ALL. " + CombineChildren,
        ["Intersect"] = "SOQL has no INTERSECT. Filter the children once (with &&)",
        ["IntersectBy"] = "SOQL has no INTERSECT. Filter the children once (with &&)",
        ["Except"] = "SOQL has no EXCEPT. Filter the children once (with && and !)",
        ["ExceptBy"] = "SOQL has no EXCEPT. Filter the children once (with && and !)",
        ["Reverse"] = "SOQL has no order of the children to reverse. Order them by the opposite direction (OrderByDescending)",
        ["SkipWhile"] = "SOQL can't skip children by a condition. Filter them with Where, or select them (...ToList()) and skip after the query",
        ["TakeWhile"] = "SOQL can't stop at a condition. Filter the children with Where, or select them (...ToList()) and take after the query",
        ["TakeLast"] = "SOQL has no last children. Order them the other way and use Take",
        ["SkipLast"] = "SOQL can't skip the last children. Order them the other way and use Skip"
    };

    // Methods taking a predicate, whose lambda becomes the query's WHERE.
    private static readonly HashSet<string> PredicateMethods =
    [
        "Where", "Any", "All", "AllAsync", "Count", "LongCount", "First", "FirstOrDefault", "Single", "SingleOrDefault", "Last", "LastOrDefault",
        "AnyAsync", "CountAsync", "LongCountAsync", "FirstAsync", "FirstOrDefaultAsync", "SingleAsync", "SingleOrDefaultAsync",
        "LastAsync", "LastOrDefaultAsync"
    ];

    // Operators that are a COUNT() (All as !Any(x => !condition)).
    private static readonly HashSet<string> Counts = ["Count", "LongCount", "Any", "All", "CountAsync", "LongCountAsync", "AnyAsync", "AllAsync"];

    // Methods needing an order (none before, or only one before a Skip or Take, for Last).
    private static readonly HashSet<string> LastMethods = ["Last", "LastOrDefault", "LastAsync", "LastOrDefaultAsync"];
    private static readonly HashSet<string> ElementAtMethods = ["ElementAt", "ElementAtOrDefault", "ElementAtAsync", "ElementAtOrDefaultAsync"];
    private static readonly HashSet<string> Orderings = ["OrderBy", "OrderByDescending", "ThenBy", "ThenByDescending", "Order", "OrderDescending"];

    // String methods on a field the provider translates (prefixes, parts, comparisons).
    private static readonly HashSet<string> StringMethods = ["StartsWith", "EndsWith", "Contains", "Equals", "CompareTo", "ToString", "GetHashCode"];

    // Case conversions: translated compared with a value (SOQL's = and LIKE ignore case), refused of Ids and in ranges.
    private static readonly HashSet<string> CaseConversions = ["ToUpper", "ToLower", "ToUpperInvariant", "ToLowerInvariant"];

    // Materializing groups (GroupBy without a Select of the key and aggregates).
    private static readonly HashSet<string> Materializing =
    [
        "ToList", "ToArray", "ToListAsync", "ToArrayAsync", "AsEnumerable", "AsAsyncEnumerable", "First", "FirstOrDefault", "Single", "SingleOrDefault",
        "FirstAsync", "FirstOrDefaultAsync", "SingleAsync", "SingleOrDefaultAsync", "ToDictionary", "ToDictionaryAsync", "ToLookup", "ToHashSet", "ToHashSetAsync",
        "Last", "LastOrDefault", "LastAsync", "LastOrDefaultAsync", "ElementAt", "ElementAtOrDefault", "ElementAtAsync", "ElementAtOrDefaultAsync"
    ];

    // Operators groups pass through (still groups after them).
    private static readonly HashSet<string> GroupPassThrough =
        ["Where", "OrderBy", "OrderByDescending", "ThenBy", "ThenByDescending", "Skip", "Take", "AsNoTracking", "AsTracking", "TagWith", "Distinct"];

    // Assemblies whose Use* extensions of DbContextOptionsBuilder are known not to be providers: EF Core's own (proxies, ...).
    private static readonly HashSet<string> NotProviders = new(System.StringComparer.Ordinal)
    {
        "Microsoft.EntityFrameworkCore", "Microsoft.EntityFrameworkCore.Abstractions", "Microsoft.EntityFrameworkCore.Relational",
        "Microsoft.EntityFrameworkCore.Proxies", "Microsoft.EntityFrameworkCore.Design", "Microsoft.EntityFrameworkCore.Analyzers"
    };

    // Whether a referenced assembly is another EF Core provider: kept per assembly symbol (metadata symbols are shared
    // across compilations; the keys are weak, so nothing is kept alive).
#pragma warning disable RS1008
    private static readonly ConditionalWeakTable<IAssemblySymbol, StrongBox<bool>> ProviderAssemblies = new();
#pragma warning restore RS1008

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var compilation = start.Compilation;
            if (compilation.GetTypeByMetadataName("Microsoft.EntityFrameworkCore.DbContext") is not { } dbContext
                || compilation.GetTypeByMetadataName("Microsoft.EntityFrameworkCore.DbSet`1") is not { } dbSet
                || compilation.GetTypeByMetadataName("Microsoft.EntityFrameworkCore.DbContextOptionsBuilder") is not { } optionsBuilder
                || compilation.GetTypeByMetadataName("System.Linq.Queryable") is not { } queryable)
            {
                return;
            }

            // Only where the Salesforce provider is referenced.
            if (!compilation.SourceModule.ReferencedAssemblySymbols.Any(a => a.Name == "Sussman.EntityFrameworkCore.Salesforce"))
            {
                return;
            }

            var mixed = compilation.SourceModule.ReferencedAssemblySymbols.Any(a => IsOtherProvider(a, optionsBuilder));
            var analysis = new QueryAnalysis(dbContext, dbSet, queryable, mixed);
            start.RegisterOperationAction(analysis.Analyze, OperationKind.Invocation);
            if (mixed)
            {
                // Contexts registered for Salesforce in the project, and the diagnostics waiting for them.
                start.RegisterOperationAction(analysis.CollectRegistration, OperationKind.Invocation);
                start.RegisterCompilationEndAction(analysis.ReportRegistered);
            }
        });
    }

    /// <summary>
    /// Whether an assembly is an EF Core database provider other than Salesforce's: it extends DbContextOptionsBuilder with a
    /// <c>Use*</c> method (<c>UseSqlServer</c>, <c>UseNpgsql</c>, ...). Others with such methods only make the analyzer
    /// check fewer contexts.
    /// </summary>
    private static bool IsOtherProvider(IAssemblySymbol assembly, INamedTypeSymbol optionsBuilder)
    {
        if (assembly.Name.StartsWith("Sussman.", System.StringComparison.Ordinal) || NotProviders.Contains(assembly.Name)
            || assembly.Name.StartsWith("System.", System.StringComparison.Ordinal) || !assembly.MightContainExtensionMethods)
        {
            return false;
        }

        return ProviderAssemblies.GetValue(assembly, a => new StrongBox<bool>(
            a.Modules.Any(m => m.ReferencedAssemblies.Any(r => r.Name == "Microsoft.EntityFrameworkCore"))
            && Types(a.GlobalNamespace).Any(t => t.IsStatic && t.MightContainExtensionMethods && t.DeclaredAccessibility == Accessibility.Public
                                                 && t.GetMembers().OfType<IMethodSymbol>().Any(m => m.IsExtensionMethod && m.Name.StartsWith("Use", System.StringComparison.Ordinal)
                                                     && m.Parameters.Length > 0 && Derives(m.Parameters[0].Type, optionsBuilder, inclusive: true))))).Value;

        static IEnumerable<INamedTypeSymbol> Types(INamespaceSymbol ns)
        {
            foreach (var type in ns.GetTypeMembers())
            {
                yield return type;
            }

            foreach (var child in ns.GetNamespaceMembers())
            {
                foreach (var type in Types(child))
                {
                    yield return type;
                }
            }
        }
    }

    private static bool Derives(ITypeSymbol type, INamedTypeSymbol baseType, bool inclusive = false)
    {
        for (var current = inclusive ? type : type.BaseType; current != null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, baseType))
            {
                return true;
            }
        }

        return false;
    }

    private sealed class QueryAnalysis(INamedTypeSymbol dbContext, INamedTypeSymbol dbSet, INamedTypeSymbol queryable, bool mixed)
    {
        private readonly ConcurrentDictionary<INamedTypeSymbol, bool> _configured = new(SymbolEqualityComparer.Default);
        private readonly ConcurrentDictionary<INamedTypeSymbol, byte> _registered = new(SymbolEqualityComparer.Default);
        private readonly ConcurrentQueue<(INamedTypeSymbol Context, Diagnostic Diagnostic)> _pending = new();

        public void Analyze(OperationAnalysisContext context)
        {
            var invocation = (IInvocationOperation)context.Operation;
            INamedTypeSymbol? root;
            IEnumerable<(DiagnosticDescriptor Descriptor, Location Location, object[] Args, bool Client)> problems;
            if (IsQueryOperator(invocation.TargetMethod))
            {
                root = Root(invocation);
                problems = Problems(invocation);
            }
            else if (ChildRelationshipRoot(invocation) is { } childRoot)
            {
                // a.Contacts.Where(...).Last() in a query's lambda: Enumerable's operators, which EF Core makes a child subquery's.
                root = childRoot;
                problems = ChildProblems(invocation);
            }
            else
            {
                return;
            }

            if (root == null)
            {
                return;
            }

            // Over Salesforce now (a project without other providers, or configured in OnConfiguring), or maybe (registered: the end of the build tells).
            var live = !mixed || IsConfigured(root);
            foreach (var (descriptor, location, args, client) in problems)
            {
                // The operator's name (SFEF102 is reported on the filter's part), and whether the message suggests the client.
                var name = OperatorLocation(invocation);
                var properties = client ? ClientEvaluation : null;
                if (live)
                {
                    context.ReportDiagnostic(Diagnostic.Create(descriptor, location, [name], properties, args));
                }
                else
                {
                    _pending.Enqueue((root, Diagnostic.Create(
                        descriptor == UnsupportedOperator ? UnsupportedOperatorOnBuild : descriptor == UntranslatableFilter ? UntranslatableFilterOnBuild : NeedsOrderOnBuild,
                        location, [name], properties, args)));
                }
            }
        }

        /// <summary>A context registered for Salesforce: <c>AddDbContext&lt;T&gt;(o =&gt; o.UseSalesforce())</c>, <c>AddSalesforceDbContext&lt;T&gt;</c>, ...</summary>
        public void CollectRegistration(OperationAnalysisContext context)
        {
            var invocation = (IInvocationOperation)context.Operation;
            var method = invocation.TargetMethod;
            if (method.Name is "AddSalesforceDbContext" or "AddKeyedSalesforceDbContext" or "EnrichSalesforceDbContext")
            {
                Register(method);
                return;
            }

            if (method.Name is not ("UseSalesforce" or "UseSalesforceInMemory"))
            {
                return;
            }

            // On a DbContextOptionsBuilder<T>, or in a lambda passed to a registration generic in the context (AddDbContext<T>, ...).
            if (invocation.Type is INamedTypeSymbol { TypeArguments.Length: 1 } builder && builder.TypeArguments[0] is INamedTypeSymbol builderOf && Derives(builderOf, dbContext))
            {
                _registered.TryAdd(builderOf, 0);
            }

            for (var parent = invocation.Parent; parent != null; parent = parent.Parent)
            {
                if (parent is IInvocationOperation { TargetMethod: { TypeArguments.Length: > 0 } registration })
                {
                    Register(registration);
                    break;
                }
            }
        }

        // The implementation's type: the last type argument that's a context (AddDbContext<TService, TImplementation>).
        private void Register(IMethodSymbol registration)
        {
            if (registration.TypeArguments.OfType<INamedTypeSymbol>().LastOrDefault(t => Derives(t, dbContext)) is { } registered)
            {
                _registered.TryAdd(registered, 0);
            }
        }

        public void ReportRegistered(CompilationAnalysisContext context)
        {
            foreach (var (root, diagnostic) in _pending)
            {
                if (_registered.ContainsKey(root))
                {
                    context.ReportDiagnostic(diagnostic);
                }
            }
        }

        /// <summary>Whether the context's OnConfiguring (its own, or the nearest base's) calls UseSalesforce.</summary>
        private bool IsConfigured(INamedTypeSymbol contextType)
            => _configured.GetOrAdd(contextType, type =>
            {
                for (var current = type; current != null && !SymbolEqualityComparer.Default.Equals(current, dbContext); current = current.BaseType)
                {
                    if (current.GetMembers("OnConfiguring").OfType<IMethodSymbol>().FirstOrDefault(m => m.IsOverride) is { } onConfiguring)
                    {
                        return onConfiguring.DeclaringSyntaxReferences.Any(r => r.GetSyntax().DescendantNodes().OfType<InvocationExpressionSyntax>()
                            .Any(i => i.Expression is MemberAccessExpressionSyntax { Name.Identifier.Text: "UseSalesforce" or "UseSalesforceInMemory" }));
                    }
                }

                return false;
            });

        /// <summary>
        /// <c>query.Select(a =&gt; a.Name).Contains(name)</c>, as the provider translates it (a count): a top-level query
        /// (not inside another query's lambda) of a field's values, filtered and ordered but not paged, tested for a value.
        /// An entity, a computed value, or <c>Take</c>/<c>Skip</c> before it aren't translated.
        /// </summary>
        private static bool IsValueContains(IInvocationOperation invocation)
        {
            if (invocation.TargetMethod is not { Name: "Contains" or "ContainsAsync", IsGenericMethod: true } contains
                || invocation.Arguments.Length < 2
                || !IsScalar(contains.TypeArguments[0])
                || InQueryLambda(invocation))
            {
                return false;
            }

            // Back to the set: one Select of a field (or a parent's), and only filters and orderings around it.
            var selected = false;
            var walk = new HelperWalk();
            for (var current = walk.Through(Unwrap(invocation.Arguments[0].Value));
                 current is IInvocationOperation { Arguments.Length: > 0 } call;
                 current = walk.Through(Unwrap(call.Arguments[0].Value)))
            {
                switch (call.TargetMethod.Name)
                {
                    case "Select" when !selected && call.Arguments.Length == 2 && SelectsField(call.Arguments[1].Value):
                        selected = true;
                        break;
                    // A page: its rows' Ids, then a count of those with the value.
                    case "Where" or "AsNoTracking" or "AsTracking" or "TagWith" or "IgnoreQueryFilters" or "Skip" or "Take":
                    case var name when Orderings.Contains(name):
                        break;
                    default:
                        return false;
                }
            }

            // A page's values are tested over its Ids (which a page of distinct values doesn't have).
            return selected && (!Paged(invocation) || PageTranslates(invocation, condition: true));
        }

        /// <summary>
        /// <c>context.Contacts.Select(c =&gt; c.AccountId).Contains(a.Id)</c> in another query's lambda, as the provider translates
        /// it (a semi-join): in the filter of a query (not of a subquery, as SOQL doesn't nest semi-joins), a query of a field of
        /// another object's own, filtered and ordered but not paged (written on a context's set or held in locals), tested for a
        /// field of the enclosing query's row. Whether the fields are Ids or lookups is left to the provider.
        /// </summary>
        private bool IsSemiJoinContains(IInvocationOperation invocation)
        {
            if (invocation.TargetMethod is not { Name: "Contains", IsGenericMethod: true } contains
                || invocation.Arguments.Length != 2
                || !IsScalar(contains.TypeArguments[0])
                || !InTopLevelFilter(invocation)
                || !IsRowField(invocation.Arguments[1].Value))
            {
                return false;
            }

            var selected = false;
            var walk = new HelperWalk();
            IOperation? current = Unwrap(invocation.Arguments[0].Value);
            while (true)
            {
                if (walk.TryFollow(ref current))
                {
                    continue;
                }

                if (current is IInvocationOperation { Arguments.Length: > 0 } call && call.TargetMethod.Name != "Set")
                {
                    switch (call.TargetMethod.Name)
                    {
                        case "Select" when !selected && call.Arguments.Length == 2 && SelectsField(call.Arguments[1].Value, ownOnly: true):
                            selected = true;
                            break;
                        case "Where" or "Distinct" or "AsNoTracking" or "AsTracking" or "TagWith" or "IgnoreQueryFilters":
                        case var name when Orderings.Contains(name):
                            break;
                        default:
                            return false;
                    }

                    current = Unwrap(call.Arguments[0].Value);
                }
                else if (current is ILocalReferenceOperation reference && walk.Followed++ < MaxLocals
                         && TryFollow(reference, out var definition, out var updates) && updates.Count == 0)
                {
                    // var contacts = context.Contacts.Where(...); ... contacts.Select(c => c.AccountId).Contains(a.Id)
                    current = Unwrap(definition);
                }
                else
                {
                    break;
                }
            }

            // Over a query root (context.Contacts, context.Set<Contact>()), not a navigation's collection.
            return selected && current is IPropertyReferenceOperation or IInvocationOperation { TargetMethod.Name: "Set" };

            // a.Id, a.AccountId!: a property of a lambda's parameter (the enclosing query's row).
            static bool IsRowField(IOperation item)
            {
                var value = Unwrap(item);
                return value is IPropertyReferenceOperation { Instance: { } instance } && Unwrap(instance) is IParameterReferenceOperation;
            }
        }

        /// <summary>
        /// Whether the operation is in a filter's lambda (the predicate of Where, Any, Count, ...) of a query that isn't itself
        /// inside another query's lambda.
        /// </summary>
        private static bool InTopLevelFilter(IOperation operation)
        {
            var lambda = operation.Parent;
            while (lambda != null && lambda is not IAnonymousFunctionOperation)
            {
                lambda = lambda.Parent;
            }

            var argument = lambda?.Parent;
            while (argument is IConversionOperation or IDelegateCreationOperation)
            {
                argument = argument.Parent;
            }

            return argument is IArgumentOperation { Parent: IInvocationOperation owner } predicate
                   && PredicateMethods.Contains(owner.TargetMethod.Name) && IsQueryOperator(owner.TargetMethod)
                   && owner.Arguments.Length > 1 && owner.Arguments[1] == predicate
                   && !InQueryLambda(owner);
        }

        /// <summary>
        /// Whether the provider counts (or tests) a top-level query's page on the client: the page's operators are its
        /// source's, then Skip and Take (one each, Skip first), then only projections, tags and tracking options, Distinct of
        /// the queried entities, and orderings right before the count (dropped). A condition (Count(predicate), All, Contains)
        /// is counted over the page's Ids, which a page of distinct values or groups doesn't have; a FromSoql page is the
        /// text's own.
        /// </summary>
        private static bool PageTranslates(IInvocationOperation count, bool condition)
        {
            var calls = new List<IInvocationOperation>();
            var walk = new HelperWalk();
            IOperation? current = count.Arguments.Length > 0 ? walk.Through(Unwrap(count.Arguments[0].Value)) : null;
            for (; current is IInvocationOperation { Arguments.Length: > 0 } call; current = walk.Through(Unwrap(call.Arguments[0].Value)))
            {
                calls.Add(call);
            }

            calls.Reverse();
            var chain = calls.Select(c => c.TargetMethod.Name).ToList();
            if (chain.Count > 0 && chain[0] is "FromSoql" or "FromSoqlRaw")
            {
                return false;
            }

            var start = chain.FindIndex(n => n is "Skip" or "Take");
            if (start < 0)
            {
                return true;
            }

            var before = chain.Take(start).ToList();

            // A page of groups (GroupBy without a result selector, nor a Select after it): taken from the groups made on the
            // client, and the condition evaluated there, unless it reads what the rows don't have.
            var groupBy = before.LastIndexOf("GroupBy");
            if (groupBy > before.LastIndexOf("Select") && !HasResultSelector(calls[groupBy]))
            {
                return !condition || GroupsConditionEvaluable(count);
            }

            var projected = before.Contains("Select");
            var values = before.Contains("GroupBy") || before.Select((n, i) => n == "Distinct" && before.Take(i).Contains("Select")).Any(d => d);
            var index = start + 1;
            if (chain[start] == "Skip" && index < chain.Count && chain[index] == "Take")
            {
                index++;
            }

            var end = chain.Count;
            while (end > index && Orderings.Contains(chain[end - 1]))
            {
                end--;
            }

            for (; index < end; index++)
            {
                switch (chain[index])
                {
                    case "Select":
                        projected = true;
                        break;
                    case "AsNoTracking" or "AsTracking" or "TagWith" or "IgnoreQueryFilters":
                    case "Distinct" when !projected:
                        break;
                    default:
                        return false;
                }
            }

            // A page of distinct values or groups has no Ids: its condition is evaluated on the client, for whole numbers,
            // dates, date/times, checkboxes and null checks.
            return !(condition && values) || ClientEvaluable(count);
        }

        /// <summary>GroupBy(key, (key, rows) => ...): it returns the result selector's values, not groups.</summary>
        private static bool HasResultSelector(IInvocationOperation groupBy)
            => groupBy.Arguments.Skip(1).Any(a => a.Value.DescendantsAndSelf().OfType<IAnonymousFunctionOperation>().FirstOrDefault() is { Symbol.Parameters.Length: 2 });

        /// <summary>
        /// Whether a condition over groups can be evaluated over the rows read, as the provider does on the client: it doesn't
        /// read another query, a function only translated to SOQL (EF.Functions, the provider's), or a navigation of the
        /// elements (an entity or collection reached from one, not loaded with the rows).
        /// </summary>
        private static bool GroupsConditionEvaluable(IInvocationOperation count)
        {
            if (count.Arguments.Length < 2
                || count.Arguments[1].Value.DescendantsAndSelf().OfType<IAnonymousFunctionOperation>().FirstOrDefault() is not { } condition)
            {
                return true;
            }

            return !condition.Body.DescendantsAndSelf().Any(o => o switch
            {
                IInvocationOperation invocation => IsQueryOperator(invocation.TargetMethod)
                                                   || invocation.TargetMethod.ContainingNamespace?.ToDisplayString() is { } ns
                                                   && (ns.StartsWith("Microsoft.EntityFrameworkCore", System.StringComparison.Ordinal)
                                                       || ns.StartsWith("Sussman.", System.StringComparison.Ordinal)),
                IPropertyReferenceOperation property => property.Instance?.Type is not INamedTypeSymbol { Name: "IGrouping" }
                                                        && property.Instance is not null
                                                        && !IsScalar(property.Type)
                                                        && property.Type.TypeKind == TypeKind.Class
                                                        && property.Instance.Type?.IsAnonymousType != true,
                _ => false
            });
        }

        /// <summary>
        /// Whether a condition over a page of distinct values or groups is one the provider evaluates on the client: only
        /// comparisons (==, !=, &lt;, &lt;=, &gt;, &gt;=) of whole numbers, dates, date/times and checkboxes with values of their
        /// type, and null checks, combined with &amp;&amp;, || and !, as SoqlClientFilter evaluates them, of the page's fields:
        /// the selected values or the groups' keys, not aggregates (<c>Select(g =&gt; new { g.Key, Count = g.Count() })</c>)
        /// or computed values. Not text, picklists (enums), fractional numbers, ?:, ?? or arithmetic.
        /// </summary>
        private static bool ClientEvaluable(IInvocationOperation count)
        {
            if (count.TargetMethod.Name is "Contains" or "ContainsAsync")
            {
                return count.TargetMethod is { IsGenericMethod: true } contains && IsClientComparable(contains.TypeArguments[0]);
            }

            if (count.Arguments.Length < 2
                || count.Arguments[1].Value.DescendantsAndSelf().OfType<IAnonymousFunctionOperation>().FirstOrDefault() is not { Symbol.Parameters.Length: 1 } condition
                || condition.Body.Operations.OfType<IReturnOperation>().FirstOrDefault()?.ReturnedValue is not { } body)
            {
                return false;
            }

            var parameter = condition.Symbol.Parameters[0];
            var fields = PageFields(count);
            return Condition(body);

            bool Condition(IOperation operation)
                => Unwrap(operation) switch
                {
                    IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr or BinaryOperatorKind.And or BinaryOperatorKind.Or } logical
                        => logical.Type?.SpecialType == SpecialType.System_Boolean && Condition(logical.LeftOperand) && Condition(logical.RightOperand),
                    IUnaryOperation { OperatorKind: UnaryOperatorKind.Not } not => Condition(not.Operand),
                    IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals or BinaryOperatorKind.LessThan
                        or BinaryOperatorKind.LessThanOrEqual or BinaryOperatorKind.GreaterThan or BinaryOperatorKind.GreaterThanOrEqual } comparison
                        => (IsField(comparison.LeftOperand) && (IsNull(comparison.RightOperand) || IsValue(comparison.RightOperand))
                               || IsField(comparison.RightOperand) && (IsNull(comparison.LeftOperand) || IsValue(comparison.LeftOperand)))
                           && (IsNull(comparison.LeftOperand) || IsNull(comparison.RightOperand)
                               || IsClientComparable(Unwrap(comparison.LeftOperand).Type) && IsClientComparable(Unwrap(comparison.RightOperand).Type)),
                    ILiteralOperation { Type.SpecialType: SpecialType.System_Boolean } => true,
                    // A checkbox tested as it is (w => w).
                    var other => other.Type?.SpecialType == SpecialType.System_Boolean && IsField(other)
                };

            // The page's own value, or a member of it that's a field (not an aggregate or computed in the Select).
            bool IsField(IOperation operation)
            {
                var path = new List<string>();
                var current = Unwrap(operation);
                while (current is IPropertyReferenceOperation { Instance: { } instance } property)
                {
                    path.Insert(0, property.Property.Name);
                    current = Unwrap(instance);
                }

                return current is IParameterReferenceOperation reference
                       && SymbolEqualityComparer.Default.Equals(reference.Parameter, parameter)
                       && (fields == null || (path.Count > 0 && fields.Contains(path[0])));
            }

            // A value of the query, not of the row: a literal, a variable, a member of one.
            bool IsValue(IOperation operation)
                => !operation.DescendantsAndSelf().Any(o => o is IParameterReferenceOperation or IInvocationOperation or IConditionalOperation or ICoalesceOperation
                       or IBinaryOperation or IAnonymousFunctionOperation);

            static bool IsNull(IOperation operand) => Unwrap(operand) is ILiteralOperation { ConstantValue: { HasValue: true, Value: null } };
        }

        /// <summary>
        /// The members of the page's rows that are fields, when its last Select makes an object
        /// (<c>new { g.Key, Count = g.Count() }</c>: <c>Key</c>); empty when it selects a computed value; null when it selects
        /// a field (or the key) itself, or there's no Select (the row and its members are fields).
        /// </summary>
        private static HashSet<string>? PageFields(IInvocationOperation count)
        {
            var walk = new HelperWalk();
            for (var current = count.Arguments.Length > 0 ? walk.Through(Unwrap(count.Arguments[0].Value)) : null;
                 current is IInvocationOperation { Arguments.Length: > 0 } call;
                 current = walk.Through(Unwrap(call.Arguments[0].Value)))
            {
                if (call.TargetMethod.Name != "Select" || call.Arguments.Length < 2
                    || call.Arguments[1].Value.DescendantsAndSelf().OfType<IAnonymousFunctionOperation>().FirstOrDefault() is not { } selector
                    || selector.Body.Operations.OfType<IReturnOperation>().FirstOrDefault()?.ReturnedValue is not { } selected)
                {
                    continue;
                }

                if (Unwrap(selected) is IAnonymousObjectCreationOperation created)
                {
                    return new HashSet<string>(created.Initializers.OfType<ISimpleAssignmentOperation>()
                        .Where(a => a.Target is IPropertyReferenceOperation && IsPath(a.Value))
                        .Select(a => ((IPropertyReferenceOperation)a.Target).Property.Name));
                }

                return IsPath(selected) ? null : [];
            }

            return null;

            // A field (or the key) read as it is: members of the row, not a call (g.Count()) or a computation.
            static bool IsPath(IOperation value)
            {
                var current = Unwrap(value);
                while (current is IPropertyReferenceOperation { Instance: { } instance })
                {
                    current = Unwrap(instance);
                }

                return current is IParameterReferenceOperation;
            }
        }

        private static bool IsClientComparable(ITypeSymbol? type)
        {
            if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
            {
                type = nullable.TypeArguments[0];
            }

            return type?.SpecialType is SpecialType.System_Boolean or SpecialType.System_Int32 or SpecialType.System_Int64 or SpecialType.System_Int16
                       or SpecialType.System_Byte or SpecialType.System_SByte or SpecialType.System_UInt16 or SpecialType.System_UInt32
                       or SpecialType.System_DateTime
                   || type?.ToDisplayString() is "System.DateOnly" or "System.DateTimeOffset";
        }

        /// <summary>Whether a count takes a condition (<c>Count(a =&gt; ...)</c>, <c>All</c>), not only a cancellation token.</summary>
        private static bool HasCondition(IInvocationOperation count)
            => count.TargetMethod.Parameters.Skip(1).Any(p => p.Type is INamedTypeSymbol { Name: "Expression" or "Func" });

        /// <summary>Whether Skip or Take comes before <paramref name="invocation"/> in its chain of operators.</summary>
        private static bool Paged(IInvocationOperation invocation)
        {
            var walk = new HelperWalk();
            for (var current = invocation.Arguments.Length > 0 ? walk.Through(Unwrap(invocation.Arguments[0].Value)) : null;
                 current is IInvocationOperation { Arguments.Length: > 0 } call;
                 current = walk.Through(Unwrap(call.Arguments[0].Value)))
            {
                if (call.TargetMethod.Name is "Skip" or "Take")
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Whether the operation is inside a lambda that becomes an expression tree of another query's operator (not, say,
        /// <c>EF.CompileQuery</c>'s).
        /// </summary>
        private static bool InQueryLambda(IOperation operation)
        {
            for (var parent = operation.Parent; parent != null; parent = parent.Parent)
            {
                if (parent is IAnonymousFunctionOperation lambda && QueryOwner(lambda) != null)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary><c>a =&gt; a.Name</c> or <c>a =&gt; a.Account.Name</c>: members of the row, nothing computed.</summary>
        private static bool SelectsField(IOperation selector, bool ownOnly = false)
        {
            var lambda = Unwrap(selector) as IAnonymousFunctionOperation
                         ?? selector.DescendantsAndSelf().OfType<IAnonymousFunctionOperation>().FirstOrDefault();
            if (lambda is not { Body.Operations.Length: 1 } || lambda.Body.Operations[0] is not IReturnOperation { ReturnedValue: { } body })
            {
                return false;
            }

            var value = body;
            while (value is IConversionOperation conversion)
            {
                value = conversion.Operand;
            }

            while (value is IPropertyReferenceOperation { Instance: { } instance })
            {
                value = instance;
                if (ownOnly && Unwrap(value) is not IParameterReferenceOperation)
                {
                    return false;
                }
            }

            return value is IParameterReferenceOperation parameter && SymbolEqualityComparer.Default.Equals(parameter.Parameter, lambda.Symbol.Parameters[0])
                   && body is not IParameterReferenceOperation;
        }

        private static bool IsScalar(ITypeSymbol type)
        {
            if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
            {
                type = nullable.TypeArguments[0];
            }

            return type.SpecialType != SpecialType.None || type.TypeKind == TypeKind.Enum
                   || type.Name is "DateTimeOffset" or "DateOnly" or "TimeOnly" or "TimeSpan" or "Guid";
        }

        /// <summary>The query's problems at <paramref name="invocation"/>, and whether each one's message suggests evaluating it on the client.</summary>
        private IEnumerable<(DiagnosticDescriptor Descriptor, Location Location, object[] Args, bool Client)> Problems(IInvocationOperation invocation)
        {
            var method = invocation.TargetMethod;
            var location = OperatorLocation(invocation);

            // Count and Any are a COUNT() (All is !Any(x => !condition)), which SOQL can't page. A query's own is counted from
            // the page's rows on the client; one in another query's lambda can't be, unless it's a query of a child object
            // matched to the row in a top-level query's projection (context.Contacts.Where(c => c.AccountId == a.Id).Skip(1).Count()),
            // the child relationship's subquery, counted on the client.
            if (Counts.Contains(method.Name) && Paged(invocation)
                && (InQueryLambda(invocation) ? !IsCorrelatedChildCount(invocation) : !PageTranslates(invocation, HasCondition(invocation))))
            {
                yield return (UnsupportedOperator, location, [method.Name,
                    $"SOQL's COUNT() counts every matching row whatever the Skip and Take, so {method.Name} can't follow them. Filter instead of paging, or count the page on the client"], false);
            }

            if (Operators.TryGetValue(method.Name, out var reason)
                && (SymbolEqualityComparer.Default.Equals(method.ContainingType, queryable) || method.Name.EndsWith("Async", System.StringComparison.Ordinal))
                && !IsValueContains(invocation) && !IsSemiJoinContains(invocation))
            {
                yield return (UnsupportedOperator, location, [method.Name, reason], ClientOperators.Contains(method.Name));
                yield break;
            }

            // Of a top-level query's groups, a page is taken on the client, and its last group there (not in a subquery).
            if (LastMethods.Contains(method.Name) && OrderBeforeLimit(invocation) is { } order
                && (!order.Ordered || (order.Limited && !(OfGroups(invocation) && !InQueryLambda(invocation)))))
            {
                yield return (NeedsOrder, location, [method.Name, order.Ordered
                    ? "after Skip or Take, SOQL has no last row of the page. Use First with the order reversed, before Skip or Take"
                    : "SOQL has no last row otherwise. Add OrderBy(...) before it, or use First with the order reversed"], false);
            }

            if (ElementAtMethods.Contains(method.Name) && OrderBeforeLimit(invocation) is { Ordered: false })
            {
                yield return (NeedsOrder, location, [method.Name, "SOQL has no row positions otherwise. Add OrderBy(...) before it"], false);
            }

            if (method.Name == "GroupBy" && method.ReturnType is INamedTypeSymbol { TypeArguments.Length: 1 } groups
                && groups.TypeArguments[0] is INamedTypeSymbol { Name: "IGrouping" }
                && (InQueryLambda(invocation) || !FinalGroupByTranslates(invocation))
                && GroupsReturned(invocation))
            {
                yield return (UnsupportedOperator, location, ["GroupBy",
                    "SOQL can't return groups of records. Follow GroupBy with a Select of the key and aggregates, e.g. .Select(g => new { g.Key, Count = g.Count() })"], false);
            }

            if (PredicateMethods.Contains(method.Name) && invocation.Arguments.Length > 1
                && invocation.Arguments[1].Value.DescendantsAndSelf().OfType<IAnonymousFunctionOperation>().FirstOrDefault() is { Symbol.Parameters.Length: 1 } predicate)
            {
                foreach (var (problemLocation, problem) in Filters(predicate, predicate.Symbol.Parameters[0]).Take(1))
                {
                    // Only reasons that suggest filtering on the client (not a rewrite: without ToLower(), with && and ||, ...).
                    yield return (UntranslatableFilter, problemLocation, [problem], problem.Contains(OnTheClient));
                }
            }
        }

        /// <summary>
        /// The problems of an operator of <c>Enumerable</c> on a child relationship in a query's lambda
        /// (<c>a.Contacts.Where(...).Last()</c>), which EF Core makes the child subquery's: those the provider refuses there
        /// as it does in a query (operators SOQL has nothing for, filters it can't express), and <c>Last</c> and
        /// <c>ElementAt</c> without an order in a projection (where one child is translated).
        /// </summary>
        private IEnumerable<(DiagnosticDescriptor Descriptor, Location Location, object[] Args, bool Client)> ChildProblems(IInvocationOperation invocation)
        {
            var method = invocation.TargetMethod;
            var location = OperatorLocation(invocation);

            // Not the client evaluation fix: the children are read by the query, AsEnumerable() or not.
            if (ChildOperators.TryGetValue(method.Name, out var reason))
            {
                yield return (UnsupportedOperator, location, [method.Name, reason], false);
                yield break;
            }

            // In a projection of the query's rows (also of their children's, a.Contacts.Select(c => c.Cases.Last())): elsewhere
            // (a filter, an ordering) one child isn't translated, ordered or not.
            if ((LastMethods.Contains(method.Name) || ElementAtMethods.Contains(method.Name)) && TopLevelProjection(invocation) != null)
            {
                if (LastMethods.Contains(method.Name) && OrderBeforeLimit(invocation) is { } order && (!order.Ordered || order.Limited))
                {
                    yield return (NeedsOrder, location, [method.Name, order.Ordered
                        ? "after Skip or Take, SOQL has no last child of the page. Select the page (...Take(n).ToList()) and take its last child after the query"
                        : "SOQL has no last child otherwise. Add OrderBy(...) before it, or use First with the order reversed"], false);
                }

                // ElementAt(Index) isn't translated (EF Core doesn't bring it to the provider), ordered or not.
                if (ElementAtMethods.Contains(method.Name) && invocation.Arguments.Length == 2 && invocation.Arguments[1].Value.Type?.SpecialType == SpecialType.System_Int32
                    && OrderBeforeLimit(invocation) is { Ordered: false })
                {
                    yield return (NeedsOrder, location, [method.Name, "SOQL returns children in no particular order otherwise. Add OrderBy(...) before it"], false);
                }
            }

            // The children's filter: Where, or the predicate of Count, Any, First, ...
            if (PredicateMethods.Contains(method.Name) && invocation.Arguments.Length > 1
                && invocation.Arguments[1].Value.DescendantsAndSelf().OfType<IAnonymousFunctionOperation>().FirstOrDefault() is { Symbol.Parameters.Length: 1 } predicate)
            {
                foreach (var (problemLocation, problem) in Filters(predicate, predicate.Symbol.Parameters[0]).Take(1))
                {
                    yield return (UntranslatableFilter, problemLocation, [problem], false);
                }
            }

            foreach (var problem in EnclosingRowReads(invocation).Take(1))
            {
                yield return problem;
            }
        }

        private const string EnclosingRowInstead =
            "add a formula field on the child object that compares them (a checkbox) and filter by it, compare with a variable instead, "
            + "or filter the children after the query";

        /// <summary>
        /// The children filtered or ordered by the enclosing row's fields (<c>a.Contacts.Count(c =&gt; c.LastName == a.Name)</c>),
        /// which SOQL can't do in a child subquery (it compares a field only with a value). In a projection, the provider
        /// compares the children with their parent row's fields on the client, for what it compares there as Salesforce
        /// does: Ids (here, properties named <c>Id</c> or ending in <c>Id</c>; the provider takes the model's keys and
        /// foreign keys), checkboxes, whole numbers, dates and date/times. The rest is refused, and so are such filters of
        /// the query's rows (<c>Where(a =&gt; a.Contacts.Any(c =&gt; c.OwnerId == a.OwnerId))</c>, a semi-join), comparisons
        /// with a grandparent's fields, and orderings by the enclosing row's fields.
        /// </summary>
        private IEnumerable<(DiagnosticDescriptor Descriptor, Location Location, object[] Args, bool Client)> EnclosingRowReads(IInvocationOperation invocation)
        {
            var method = invocation.TargetMethod.Name;
            var isOrdering = method is "OrderBy" or "OrderByDescending" or "ThenBy" or "ThenByDescending";
            if ((!isOrdering && !PredicateMethods.Contains(method)) || invocation.Arguments.Length < 2
                || invocation.Arguments[1].Value.DescendantsAndSelf().OfType<IAnonymousFunctionOperation>().FirstOrDefault() is not { Symbol.Parameters.Length: 1 } lambda)
            {
                yield break;
            }

            // The rows of the enclosing lambdas (a in a.Contacts.Count(c => ...), and its parents' in a grandchild's).
            var enclosing = new List<IParameterSymbol>();
            // Only the query's lambdas: a query operator's, or one over a child relationship (not a handler's around the query).
            for (var parent = invocation.Parent; parent != null; parent = parent.Parent)
            {
                if (parent is IAnonymousFunctionOperation outer)
                {
                    if (QueryOwner(outer) == null && !(Call(outer) is { } call && IsEnumerable(call.TargetMethod)))
                    {
                        break;
                    }

                    enclosing.AddRange(outer.Symbol.Parameters);
                }
            }

            if (enclosing.Count == 0)
            {
                yield break;
            }

            if (isOrdering)
            {
                if (enclosing.Any(p => Reads(lambda.Body, p)))
                {
                    yield return (UnsupportedOperator, OperatorLocation(invocation), [method,
                        "SOQL can't order the children by a value of the enclosing row (a child subquery reads only the children's fields and their parents'). "
                        + "Order them by their own fields, or after the query"], false);
                }

                yield break;
            }

            var parentRow = NavigationParameter(invocation);
            var inProjection = TopLevelProjection(invocation) != null;
            foreach (var operation in Own(lambda.Body))
            {
                (IOperation Left, IOperation Right, bool Equality)? compared = operation switch
                {
                    // string.Compare(c.LastName, a.Name) < 0, c.LastName.CompareTo(a.Name) >= 0: a range of the text compared.
                    IBinaryOperation { OperatorKind: BinaryOperatorKind.LessThan or BinaryOperatorKind.LessThanOrEqual or BinaryOperatorKind.GreaterThan or BinaryOperatorKind.GreaterThanOrEqual } comparison
                        when TextCompared(comparison) is (var first, var second)
                        => (first, second, false),
                    IBinaryOperation { OperatorKind: var kind } comparison when IsComparison(kind)
                        => (comparison.LeftOperand, comparison.RightOperand, kind is BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals),
                    IInvocationOperation { TargetMethod.Name: "Equals", Instance: { } instance, Arguments.Length: 1 } call => (instance, call.Arguments[0].Value, true),
                    IInvocationOperation { TargetMethod.Name: "Equals", Instance: null, Arguments.Length: 2 } call => (call.Arguments[0].Value, call.Arguments[1].Value, true),
                    _ => null
                };

                if (compared is not var (left, right, equality)
                    || enclosing.FirstOrDefault(p => Reads(left, p) || Reads(right, p)) is not { } row)
                {
                    continue;
                }

                // a.Id == c.AccountId: the relationship's own correlation (its lookup, by the conventions: AccountId, or a
                // navigation to the row's type and its Id), not another lookup's (c.ReportsToId == a.Id).
                var (rowSide, childSide) = Reads(left, row) ? (left, right) : (right, left);
                if (Unwrap(rowSide) is IPropertyReferenceOperation { Property.Name: "Id" }
                    && Unwrap(childSide) is IPropertyReferenceOperation { Property: { Name: var lookup, ContainingType: var childType } }
                    && (lookup == row.Type.Name + "Id"
                        || childType.GetMembers().OfType<IPropertySymbol>().Any(p => p.Name + "Id" == lookup && SymbolEqualityComparer.Default.Equals(p.Type.OriginalDefinition, row.Type.OriginalDefinition))))
                {
                    continue;
                }

                string? reason;
                if (!inProjection || !SymbolEqualityComparer.Default.Equals(row, parentRow))
                {
                    reason = "SOQL can't compare a child subquery's records with the enclosing row's fields (it compares a field only with a value), "
                             + (inProjection ? "nor are a grandparent's fields compared on the client: " : "and outside a Select (in a filter or an ordering of the query's rows) the children aren't read to compare them on the client: ")
                             + EnclosingRowInstead;
                }
                else if (ComparedOnTheClient(left, right, equality, lambda.Symbol.Parameters[0], row) is { } inexact)
                {
                    reason = "SOQL can't compare a child subquery's records with the enclosing row's fields (it compares a field only with a value), "
                             + "so the provider compares them on the client, only for Ids, checkboxes, whole numbers, dates and date/times: "
                             + inexact + ". Instead, " + EnclosingRowInstead;
                }
                else
                {
                    continue;
                }

                yield return (UntranslatableFilter, operation.Syntax.GetLocation(), [reason], false);
                yield break;
            }
        }

        /// <summary>The text compared by <c>string.Compare(x, y) op 0</c> or <c>x.CompareTo(y) op 0</c> (either way round), or null.</summary>
        private static (IOperation First, IOperation Second)? TextCompared(IBinaryOperation comparison)
        {
            static bool IsZero(IOperation operand) => Unwrap(operand) is ILiteralOperation { ConstantValue: { HasValue: true, Value: 0 } };
            static (IOperation, IOperation)? Operands(IOperation operand)
                => Unwrap(operand) switch
                {
                    IInvocationOperation { TargetMethod: { Name: "Compare", IsStatic: true, ContainingType.SpecialType: SpecialType.System_String }, Arguments.Length: 2 } call
                        when call.Arguments.All(a => a.Value.Type?.SpecialType == SpecialType.System_String)
                        => (call.Arguments[0].Value, call.Arguments[1].Value),
                    IInvocationOperation { TargetMethod: { Name: "CompareTo", ContainingType.SpecialType: SpecialType.System_String }, Instance: { } instance, Arguments.Length: 1 } call
                        when call.Arguments[0].Value.Type?.SpecialType == SpecialType.System_String
                        => (instance, call.Arguments[0].Value),
                    _ => null
                };

            return IsZero(comparison.RightOperand) ? Operands(comparison.LeftOperand)
                : IsZero(comparison.LeftOperand) ? Operands(comparison.RightOperand)
                : null;
        }

        /// <summary>Why the provider doesn't compare the operands on the client (as Salesforce would), or null when it does.</summary>
        private static string? ComparedOnTheClient(IOperation left, IOperation right, bool equality, IParameterSymbol child, IParameterSymbol row)
        {
            var (originalLeft, originalRight) = (left, right);
            (left, right) = (Unwrap(left), Unwrap(right));
            if (left is ILiteralOperation { ConstantValue: { HasValue: true, Value: null } } || right is ILiteralOperation { ConstantValue: { HasValue: true, Value: null } })
            {
                return null;
            }

            // A computed value (a.CreatedDate.AddDays(30), c.Age + 1): only fields are compared.
            foreach (var operand in new[] { left, right })
            {
                if ((Reads(operand, child) || Reads(operand, row)) && operand is not IPropertyReferenceOperation)
                {
                    return $"'{operand.Syntax}' is a computed value";
                }
            }

            // Each operand's type and the comparison's ((decimal?)c.Age > a.Revenue compares decimals).
            return new[] { originalLeft.Type, originalRight.Type, left.Type, right.Type }
                .Where(t => t != null)
                .Select(t => t is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable ? nullable.TypeArguments[0] : t!)
                .Select(t => Why(t, equality, left, right))
                .FirstOrDefault(w => w != null);
        }

        private static string? Why(ITypeSymbol type, bool equality, IOperation left, IOperation right)
            => type switch
            {
                { SpecialType: SpecialType.System_Boolean } => equality ? null : "checkboxes are compared with == and != only",
                { SpecialType: SpecialType.System_Int32 or SpecialType.System_Int64 or SpecialType.System_Int16 or SpecialType.System_Byte or SpecialType.System_SByte
                    or SpecialType.System_UInt16 or SpecialType.System_UInt32 or SpecialType.System_DateTime } => null,
                { Name: "DateTimeOffset" or "DateOnly", ContainingNamespace.Name: "System" } => null,
                { SpecialType: SpecialType.System_String } => equality && IsIdProperty(left) && IsIdProperty(right)
                    ? null
                    : !equality && (IsIdProperty(left) || IsIdProperty(right))
                        ? "a range of Ids isn't compared on the client (how Salesforce orders 15- and 18-character Ids wasn't checked): compare the Ids with == or !="
                    : "Salesforce compares text case-insensitively and by the org's collation, which the client doesn't unless the context turns on CompareTextOnClient() (then ==, !=, StartsWith, EndsWith, Contains and text ranges are evaluated there as an en_US org evaluates them; other locales may differ)",
                { SpecialType: SpecialType.System_Decimal or SpecialType.System_Double or SpecialType.System_Single }
                    => "a fractional number may be a currency field, which Salesforce compares converted to the org's currency",
                { TypeKind: TypeKind.Enum } => "a picklist isn't compared on the client as Salesforce compares it",
                { SpecialType: SpecialType.System_Object } => null,
                _ => $"values of type {type.Name} aren't compared on the client as Salesforce compares them"
            };

        private static bool IsIdProperty(IOperation operand)
            => operand is IPropertyReferenceOperation { Property.Name: var name } && name.EndsWith("Id", System.StringComparison.Ordinal);

        /// <summary>The row whose child relationship an operator of <c>Enumerable</c> is on (<c>a</c> in <c>a.Contacts.Count(...)</c>).</summary>
        private static IParameterSymbol? NavigationParameter(IInvocationOperation invocation)
        {
            var current = Unwrap(invocation.Arguments[0].Value);
            while (current is IInvocationOperation { Arguments.Length: > 0 } call && IsEnumerable(call.TargetMethod))
            {
                current = Unwrap(call.Arguments[0].Value);
            }

            return current is IPropertyReferenceOperation { Instance: { } instance } && Unwrap(instance) is IParameterReferenceOperation { Parameter: var parameter }
                ? parameter
                : null;
        }

        /// <summary>
        /// The context of the outermost query an operator of <c>Enumerable</c> on a child relationship is in, or null for
        /// other operators of <c>Enumerable</c> (on a list of values, a multi-select picklist's values, a captured list of
        /// entities, ...).
        /// </summary>
        private INamedTypeSymbol? ChildRelationshipRoot(IInvocationOperation invocation)
        {
            if (!IsEnumerable(invocation.TargetMethod) || invocation.Arguments.Length == 0)
            {
                return null;
            }

            IInvocationOperation? outermost = null;
            for (var parent = invocation.Parent; parent != null; parent = parent.Parent)
            {
                if (parent is IAnonymousFunctionOperation lambda && QueryOwner(lambda) is { } query)
                {
                    outermost = query;
                }
            }

            return outermost != null && Root(outermost) is { } root && ChildNavigation(invocation, root) ? root : null;
        }

        /// <summary>
        /// Whether an operator of <c>Enumerable</c> is on a child relationship of a query's row: <c>a.Contacts....</c>, the
        /// navigation read on the parameter of a query operator's lambda, or of a lambda over another child relationship
        /// (<c>a.Contacts.Select(c =&gt; c.Cases....)</c>), and to entities of the context's model.
        /// </summary>
        private bool ChildNavigation(IInvocationOperation invocation, INamedTypeSymbol context)
        {
            // Back through the children's operators to the navigation.
            var current = Unwrap(invocation.Arguments[0].Value);
            while (current is IInvocationOperation { Arguments.Length: > 0 } call && IsEnumerable(call.TargetMethod))
            {
                current = Unwrap(call.Arguments[0].Value);
            }

            if (current is not IPropertyReferenceOperation { Instance: { } instance, Property: var property } navigation
                || Unwrap(instance) is not IParameterReferenceOperation { Parameter: var parameter }
                || property.GetAttributes().Any(a => a.AttributeClass?.Name == "NotMappedAttribute")
                || Element(property.Type) is not { } element
                || !Entities(context).Contains(element))
            {
                return false;
            }

            // The parameter of the lambda the navigation is in (not an enclosing lambda's: a.Contacts.Select(c => a.Contacts.Last())).
            IOperation? parent = navigation.Parent;
            while (parent != null && parent is not IAnonymousFunctionOperation)
            {
                parent = parent.Parent;
            }

            if (parent is not IAnonymousFunctionOperation lambda || !lambda.Symbol.Parameters.Contains(parameter, SymbolEqualityComparer.Default))
            {
                return false;
            }

            // A row of a query over a context's set, or a child of one.
            return QueryOwner(lambda) is { } query
                ? Root(query) != null
                : Call(lambda) is { Arguments.Length: > 1 } over && IsEnumerable(over.TargetMethod) && ChildNavigation(over, context);
        }

        private static bool IsEnumerable(IMethodSymbol method)
            => method is { IsExtensionMethod: true, ContainingType: { Name: "Enumerable", ContainingNamespace: { Name: "Linq", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } } };

        // The element type of List<Contact>, ICollection<Contact>, Contact[] (null for other types).
        private static ITypeSymbol? Element(ITypeSymbol type)
        {
            if (type is IArrayTypeSymbol array)
            {
                return array.ElementType;
            }

            return type is INamedTypeSymbol named
                && ((named.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T ? named : null)
                    ?? named.AllInterfaces.FirstOrDefault(i => i.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T)) is { } enumerable
                ? enumerable.TypeArguments[0]
                : null;
        }

        /// <summary>
        /// The entity types of a context's model, as far as its types tell: those of its sets, and the classes their
        /// navigations reach (as EF Core discovers them), but not [NotMapped] properties' nor [Owned] or [ComplexType] types.
        /// </summary>
        private HashSet<ITypeSymbol> Entities(INamedTypeSymbol context)
            => _entities.GetOrAdd(context, type =>
            {
                var entities = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
                var pending = new Stack<ITypeSymbol>();
                for (var current = type; current != null && !SymbolEqualityComparer.Default.Equals(current, dbContext); current = current.BaseType)
                {
                    foreach (var set in current.GetMembers().OfType<IPropertySymbol>())
                    {
                        if (set.Type is INamedTypeSymbol { TypeArguments.Length: 1 } setType && SymbolEqualityComparer.Default.Equals(setType.OriginalDefinition, dbSet))
                        {
                            pending.Push(setType.TypeArguments[0]);
                        }
                    }
                }

                while (pending.Count > 0)
                {
                    var entity = pending.Pop();
                    if (!IsModelClass(entity) || !entities.Add(entity))
                    {
                        continue;
                    }

                    for (var current = entity; current != null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
                    {
                        foreach (var property in current.GetMembers().OfType<IPropertySymbol>())
                        {
                            if (!property.IsStatic && !property.GetAttributes().Any(a => a.AttributeClass?.Name == "NotMappedAttribute"))
                            {
                                pending.Push(Element(property.Type) is { } element && property.Type.SpecialType != SpecialType.System_String ? element : property.Type);
                            }
                        }
                    }
                }

                return entities;

                static bool IsModelClass(ITypeSymbol candidate)
                {
                    var ns = candidate.ContainingNamespace?.ToDisplayString() ?? "";
                    return candidate is { TypeKind: TypeKind.Class, SpecialType: SpecialType.None }
                           && ns != "System" && !ns.StartsWith("System.", System.StringComparison.Ordinal) && !ns.StartsWith("Microsoft.", System.StringComparison.Ordinal)
                           && !candidate.GetAttributes().Any(a => a.AttributeClass?.Name is "OwnedAttribute" or "ComplexTypeAttribute");
                }
            });

        private readonly ConcurrentDictionary<INamedTypeSymbol, HashSet<ITypeSymbol>> _entities = new(SymbolEqualityComparer.Default);

        /// <summary>
        /// The query a projection is of, when it's a top-level query (not in another query's lambda): the operation is in a
        /// <c>Select</c>'s selector (in lambdas of <c>Select</c>s only, <c>a =&gt; a.Contacts.Select(c =&gt; ...)</c>, up to the
        /// query's), or null.
        /// </summary>
        private static IInvocationOperation? TopLevelProjection(IOperation operation)
        {
            for (var parent = operation.Parent; parent != null; parent = parent.Parent)
            {
                if (parent is not IAnonymousFunctionOperation lambda)
                {
                    continue;
                }

                if (Call(lambda) is not { TargetMethod.Name: "Select", Arguments.Length: 2 } owner || !owner.Arguments[1].Value.DescendantsAndSelf().Contains(lambda)
                    || lambda.Symbol.Parameters.Length != 1)
                {
                    return null;
                }

                if (QueryOwner(lambda) != null)
                {
                    return InQueryLambda(owner) ? null : owner;
                }
            }

            return null;
        }

        /// <summary>
        /// Whether a paged count in a top-level query's projection (<c>context.Contacts.Where(c =&gt; c.AccountId ==
        /// a.Id).Skip(1).Count()</c>) is a query matched to the row, which the provider reads as the child relationship's
        /// subquery and counts as its rows are read: a filter of it compares a field with one of the projection's row.
        /// </summary>
        private static bool IsCorrelatedChildCount(IInvocationOperation count)
        {
            if (TopLevelProjection(count) == null)
            {
                return false;
            }

            IOperation? parent = count.Parent;
            while (parent is not null and not IAnonymousFunctionOperation)
            {
                parent = parent.Parent;
            }

            if (parent is not IAnonymousFunctionOperation { Symbol.Parameters.Length: 1 } projection)
            {
                return false;
            }

            var row = projection.Symbol.Parameters[0];

            var walk = new HelperWalk();
            for (var current = walk.Through(Unwrap(count.Arguments[0].Value)); current is IInvocationOperation { Arguments.Length: > 0 } call; current = walk.Through(Unwrap(call.Arguments[0].Value)))
            {
                if (call is { TargetMethod.Name: "Where", Arguments.Length: 2 }
                    && call.Arguments[1].Value.DescendantsAndSelf().OfType<IAnonymousFunctionOperation>().FirstOrDefault() is { Symbol.Parameters.Length: 1 } filter
                    && filter.Symbol.Parameters[0] is var child
                    && Own(filter.Body).OfType<IBinaryOperation>().Any(b => b.OperatorKind == BinaryOperatorKind.Equals
                        && (IsFieldOf(b.LeftOperand, child) && IsFieldOf(b.RightOperand, row) || IsFieldOf(b.LeftOperand, row) && IsFieldOf(b.RightOperand, child))))
                {
                    return true;
                }
            }

            return false;

            static bool IsFieldOf(IOperation operand, IParameterSymbol parameter)
                => Unwrap(operand) is IPropertyReferenceOperation { Instance: { } instance }
                   && Unwrap(instance) is IParameterReferenceOperation reference && SymbolEqualityComparer.Default.Equals(reference.Parameter, parameter);
        }

        /// <summary>The call a lambda is an argument of (<c>Select(a =&gt; ...)</c>), or null.</summary>
        private static IInvocationOperation? Call(IAnonymousFunctionOperation lambda)
        {
            var argument = lambda.Parent;
            while (argument is IConversionOperation or IDelegateCreationOperation)
            {
                argument = argument.Parent;
            }

            return argument is IArgumentOperation { Parent: IInvocationOperation owner } ? owner : null;
        }

        /// <summary>The query operator a lambda is an expression tree of (<c>Where(a =&gt; ...)</c>, <c>GroupBy(a =&gt; ..., a =&gt; ...)</c>), or null.</summary>
        private static IInvocationOperation? QueryOwner(IAnonymousFunctionOperation lambda)
            => IsExpressionTree(lambda) && Call(lambda) is { } owner && IsQueryOperator(owner.TargetMethod) ? owner : null;

        private static bool IsExpressionTree(IAnonymousFunctionOperation lambda)
            => lambda.Parent is { Type: { Name: "Expression", ContainingNamespace: var ns } } && ns.ToDisplayString() == "System.Linq.Expressions";

        // Extension methods of IQueryable<T> (Queryable's, EF Core's, the provider's): the query's operators.
        private static bool IsQueryOperator(IMethodSymbol method)
            => method.IsExtensionMethod && method.Parameters.Length > 0
               && method.Parameters[0].Type is INamedTypeSymbol { Name: "IQueryable" or "IOrderedQueryable" or "DbSet" or "IIncludableQueryable" };

        /// <summary>The context type a query starts from (its DbSet property, or Set&lt;T&gt;()), or null.</summary>
        private INamedTypeSymbol? Root(IInvocationOperation invocation)
        {
            IOperation? current = invocation;
            var walk = new HelperWalk();
            while (true)
            {
                // A helper (an extension of IQueryable too) is followed into, before its call is taken for a query's operator.
                if (walk.TryFollow(ref current))
                {
                    continue;
                }

                if (current is IInvocationOperation { TargetMethod: var method } call && IsQueryOperator(method) && call.Arguments.Length > 0)
                {
                    current = Unwrap(call.Arguments[0].Value);
                }
                else if (current is ILocalReferenceOperation reference && walk.Followed++ < MaxLocals && TryFollow(reference, out var definition, out _))
                {
                    current = Unwrap(definition);
                }
                else if (current is IInvocationOperation { TargetMethod.Name: "AsQueryable", Arguments.Length: 0, Instance: { Type: INamedTypeSymbol owner } instance }
                         && SymbolEqualityComparer.Default.Equals(owner.OriginalDefinition, dbSet))
                {
                    // IQueryable<Account> q = context.Accounts.AsQueryable() (DbSet's own, not an operator).
                    current = Unwrap(instance);
                }
                else
                {
                    break;
                }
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

        /// <summary>
        /// Whether the query before <paramref name="invocation"/> is ordered, and limited (Skip, Take) after its ordering; null
        /// when that depends on which of a local's assignments ran (<c>if (...) q = q.OrderBy(...)</c>).
        /// </summary>
        private (bool Ordered, bool Limited)? OrderBeforeLimit(IInvocationOperation invocation)
        {
            var limited = false;
            var maybeLimited = false;
            var walk = new HelperWalk();
            IOperation? current = invocation.Arguments.Length > 0 ? Unwrap(invocation.Arguments[0].Value) : null;
            while (true)
            {
                // A helper (an extension of IQueryable too) is followed into: its orderings and pages are the query's.
                if (walk.TryFollow(ref current))
                {
                    continue;
                }

                if (current is IInvocationOperation call && call.Arguments.Length > 0)
                {
                    if (Orderings.Contains(call.TargetMethod.Name))
                    {
                        // OrderBy(a => 3) doesn't order (the provider drops it); a ThenBy of a constant leaves the order before it.
                        if (OrdersByConstant(call))
                        {
                            if (call.TargetMethod.Name.StartsWith("ThenBy", System.StringComparison.Ordinal))
                            {
                                current = Unwrap(call.Arguments[0].Value);
                                continue;
                            }

                            return maybeLimited ? null : (false, limited);
                        }

                        return maybeLimited ? null : (true, limited);
                    }

                    limited |= call.TargetMethod.Name is "Skip" or "Take";
                    current = Unwrap(call.Arguments[0].Value);
                }
                else if (current is ILocalReferenceOperation reference && walk.Followed++ < MaxLocals && TryFollow(reference, out var definition, out var updates))
                {
                    // Operators added by updates (q = q.Where(...), q = q.Ordered()) may or may not have run.
                    foreach (var update in updates)
                    {
                        var updateWalk = new HelperWalk();
                        for (var step = updateWalk.Through(Unwrap(update)); step is IInvocationOperation added && added.Arguments.Length > 0; step = updateWalk.Through(Unwrap(added.Arguments[0].Value)))
                        {
                            if (Orderings.Contains(added.TargetMethod.Name))
                            {
                                return null;
                            }

                            maybeLimited |= added.TargetMethod.Name is "Skip" or "Take";
                        }
                    }

                    current = Unwrap(definition);
                }
                else
                {
                    return (false, limited);
                }
            }
        }

        /// <summary>An ordering by a key that doesn't read the row (<c>OrderBy(a =&gt; 3)</c>, <c>ThenBy(a =&gt; variable)</c>).</summary>
        private static bool OrdersByConstant(IInvocationOperation ordering)
            => ordering.Arguments.Length == 2
               && ordering.Arguments[1].Value.DescendantsAndSelf().OfType<IAnonymousFunctionOperation>().FirstOrDefault() is { Symbol.Parameters.Length: 1 } key
               && !Reads(key.Body, key.Symbol.Parameters[0]);

        /// <summary>
        /// A walk back along a query's chain of operators through helper methods that return a query
        /// (<c>Active(context.Accounts)</c>, with <c>static IQueryable&lt;Account&gt; Active(IQueryable&lt;Account&gt; q) =&gt;
        /// q.Where(...)</c>): from a helper's call into the query it returns, and from its parameter back out to the call's
        /// argument. Every walk of a chain goes through it, so a helper's operators are the query's wherever it's checked.
        /// </summary>
        private sealed class HelperWalk
        {
            // The calls followed into (innermost on top).
            private Stack<IInvocationOperation>? _calls;

            /// <summary>Helpers (and, in walks that follow them, locals) followed: at most <see cref="MaxLocals"/>, which ends recursive helpers.</summary>
            public int Followed;

            /// <summary>The operation the chain continues with at <paramref name="current"/>: the helpers it is followed.</summary>
            public IOperation? Through(IOperation? current)
            {
                while (TryFollow(ref current))
                {
                }

                return current;
            }

            /// <summary>One step into a helper or out of one; false when <paramref name="current"/> is neither, or can't be followed.</summary>
            public bool TryFollow(ref IOperation? current)
            {
                if (current is IParameterReferenceOperation { Parameter: var parameter } && _calls is { Count: > 0 }
                    && SymbolEqualityComparer.Default.Equals(parameter.ContainingSymbol, _calls.Peek().TargetMethod.OriginalDefinition))
                {
                    // Out of the helper: the argument the call passed (written, not a default value or params array). Otherwise
                    // the walk stops at the parameter, with the call still on the stack.
                    if (_calls.Peek().Arguments.FirstOrDefault(a => a.Parameter?.Ordinal == parameter.Ordinal) is not { ArgumentKind: ArgumentKind.Explicit } argument)
                    {
                        return false;
                    }

                    _calls.Pop();
                    current = Unwrap(argument.Value);
                    return true;
                }

                if (current is IInvocationOperation helper && Followed < MaxLocals && Returned(helper) is { } returned)
                {
                    Followed++;
                    (_calls ??= new Stack<IInvocationOperation>()).Push(helper);
                    current = Unwrap(returned);
                    return true;
                }

                return false;
            }
        }

        /// <summary>
        /// The query a helper method returns, when it can be read soundly from its call: the method is declared in the call's
        /// own file (read in the call's semantic model: another file's would need <c>Compilation.GetSemanticModel</c>, which
        /// analyzers mustn't call, RS1030), its body is one <c>return</c> (or <c>=&gt;</c>) of it, it can't be overridden, and
        /// it doesn't write its parameters. Null otherwise.
        /// </summary>
        private static IOperation? Returned(IInvocationOperation call)
        {
            var method = call.TargetMethod.OriginalDefinition;
            if (method.IsVirtual || method.IsAbstract || method.IsOverride || method.IsExtern || method.IsPartialDefinition
                || method.MethodKind is not (MethodKind.Ordinary or MethodKind.LocalFunction)
                || method.Parameters.Any(p => p.RefKind != RefKind.None)
                || call.SemanticModel is not { } model
                || method.DeclaringSyntaxReferences.Length != 1 || method.DeclaringSyntaxReferences[0].SyntaxTree != model.SyntaxTree)
            {
                return null;
            }

            var body = model.GetOperation(method.DeclaringSyntaxReferences[0].GetSyntax()) switch
            {
                IMethodBodyOperation declared => declared.BlockBody ?? declared.ExpressionBody,
                ILocalFunctionOperation local => local.Body,
                _ => null
            };
            if (body is not { Operations.Length: 1 } || body.Operations[0] is not IReturnOperation { ReturnedValue: { } returned }
                || body.Descendants().OfType<IParameterReferenceOperation>()
                    .Any(p => SymbolEqualityComparer.Default.Equals(p.Parameter.ContainingSymbol, method) && !IsRead(p)))
            {
                return null;
            }

            return returned;
        }

        // Locals (and helper methods) followed back from a query, at most (a chain of them: var a = context.Accounts; var b = a.Where(...); ...).
        private const int MaxLocals = 8;

        /// <summary>
        /// What a local holding a query was assigned: its one definition (in its declaration, or one assignment), and its
        /// updates (assignments from queries over itself: <c>q = q.Where(...)</c>), all in the member's code. False, so the
        /// query isn't followed, when any other write is possible: a second definition, a use that isn't a known read
        /// (<c>ref</c>/<c>out</c> and dynamic arguments, ref locals and ref conditionals, compound assignments,
        /// deconstructions, ...), or a local declared other than by a declaration statement (<c>foreach</c>, <c>out var</c>, patterns).
        /// </summary>
        private bool TryFollow(ILocalReferenceOperation reference, out IOperation definition, out IReadOnlyList<IOperation> updates)
        {
            definition = null!;
            updates = [];
            var local = reference.Local;
            if (local.IsRef || local.Type.IsValueType || local.DeclaringSyntaxReferences.Length != 1
                || local.DeclaringSyntaxReferences[0].GetSyntax() is not VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Parent: LocalDeclarationStatementSyntax } } declaration)
            {
                return false;
            }

            // The member's code (lambdas and local functions included): where every write to the local is.
            IOperation member = reference;
            while (member.Parent != null)
            {
                member = member.Parent;
            }

            if (member.Syntax.SyntaxTree != declaration.SyntaxTree || !member.Syntax.Span.Contains(declaration.Span)
                || !_writes.GetValue(member, Writes).TryGetValue(local, out var writes) || !writes.Known || writes.Definition == null)
            {
                return false;
            }

            definition = writes.Definition;
            updates = writes.Updates;
            return true;
        }

        // Each member's locals' writes, collected once for all its queries (the operation tree is shared by an analysis's actions).
        private readonly ConditionalWeakTable<IOperation, Dictionary<ILocalSymbol, LocalWrites>> _writes = new();

        private sealed class LocalWrites
        {
            public IOperation? Definition;
            public readonly List<IOperation> Updates = [];
            public bool Known = true;

            public void Add(IOperation value, ILocalSymbol local)
            {
                if (IsUpdate(value, local))
                {
                    Updates.Add(value);
                }
                else if (Definition == null)
                {
                    Definition = value;
                }
                else
                {
                    Known = false;
                }
            }
        }

        private static Dictionary<ILocalSymbol, LocalWrites> Writes(IOperation member)
        {
            var locals = new Dictionary<ILocalSymbol, LocalWrites>(SymbolEqualityComparer.Default);
            foreach (var operation in member.DescendantsAndSelf())
            {
                switch (operation)
                {
                    case IVariableDeclaratorOperation declarator:
                        if (declarator.GetVariableInitializer() is { } initializer)
                        {
                            For(declarator.Symbol).Add(initializer.Value, declarator.Symbol);
                        }

                        break;
                    case ILocalReferenceOperation use:
                        if (use.Parent is ISimpleAssignmentOperation { IsRef: false } assignment && assignment.Target == use)
                        {
                            For(use.Local).Add(assignment.Value, use.Local);
                        }
                        else if (!IsRead(use))
                        {
                            For(use.Local).Known = false;
                        }

                        break;
                }
            }

            return locals;

            LocalWrites For(ILocalSymbol local)
            {
                if (!locals.TryGetValue(local, out var writes))
                {
                    locals[local] = writes = new LocalWrites();
                }

                return writes;
            }
        }

        /// <summary>
        /// Whether a use of a local only reads its value. Anything not known to (a ref or dynamic argument, a ref conditional,
        /// a tuple that may be a deconstruction's target, ...) counts as a possible write.
        /// </summary>
        private static bool IsRead(IOperation use) => use.Parent switch
        {
            IArgumentOperation { Parameter.RefKind: RefKind.None or RefKind.In } => true,
            IInvocationOperation call => call.Instance == use,   // q.Method(): a reference type's (checked), so q can't change
            IPropertyReferenceOperation or IFieldReferenceOperation or IMethodReferenceOperation or IEventReferenceOperation => true,
            IConversionOperation => true,
            IVariableInitializerOperation { Parent: IVariableDeclaratorOperation { Symbol.IsRef: false } } => true,
            ISimpleAssignmentOperation { IsRef: false } assignment => assignment.Value == use,
            IConditionalOperation { IsRef: false } conditional => conditional.Condition != use,
            IReturnOperation or IConditionalAccessOperation or ICoalesceOperation or IBinaryOperation or IIsPatternOperation or IIsTypeOperation
                or IForEachLoopOperation or IExpressionStatementOperation => true,
            _ => false
        };

        // Whether a value is the local itself with query operators applied (q = q.Where(...)).
        private static bool IsUpdate(IOperation value, ILocalSymbol local)
        {
            var current = Unwrap(value);
            while (current is IInvocationOperation { TargetMethod: var method } call && IsQueryOperator(method) && call.Arguments.Length > 0)
            {
                current = Unwrap(call.Arguments[0].Value);
            }

            return current is ILocalReferenceOperation reference && SymbolEqualityComparer.Default.Equals(reference.Local, local);
        }

        // Where an operator is reported: its name (Where in context.Accounts.Where(...)), or the whole call.
        private static Location OperatorLocation(IInvocationOperation invocation)
            => (invocation.Syntax as InvocationExpressionSyntax)?.Expression is MemberAccessExpressionSyntax member
                ? member.Name.GetLocation()
                : invocation.Syntax.GetLocation();

        /// <summary>
        /// Whether the provider can group a query's rows on the client: not after Skip, Take, a GroupBy or Distinct of values
        /// (SOQL can't group them), nor over FromSoql, nor by EF.Functions.Rollup or Cube (subtotals are SOQL's).
        /// </summary>
        private static bool FinalGroupByTranslates(IInvocationOperation groupBy)
        {
            if (groupBy.Arguments.Length > 1
                && groupBy.Arguments[1].Value.DescendantsAndSelf().OfType<IAnonymousFunctionOperation>().FirstOrDefault() is { } key
                && key.Body.DescendantsAndSelf().OfType<IInvocationOperation>().Any(i => i.TargetMethod.Name is "Rollup" or "Cube"))
            {
                return false;
            }

            var chain = new List<string>();
            var walk = new HelperWalk();
            for (var current = walk.Through(Unwrap(groupBy.Arguments[0].Value)); current is IInvocationOperation { Arguments.Length: > 0 } call; current = walk.Through(Unwrap(call.Arguments[0].Value)))
            {
                chain.Add(call.TargetMethod.Name);
            }

            chain.Reverse();
            return !(chain.Count > 0 && chain[0] is "FromSoql" or "FromSoqlRaw")
                   && !chain.Any(n => n is "Skip" or "Take" or "GroupBy")
                   && !chain.Select((n, i) => n == "Distinct" && chain.Take(i).Contains("Select")).Any(d => d);
        }

        /// <summary>
        /// Whether a GroupBy's groups reach the client as such: materialized or enumerated, through operators that keep them
        /// groups (a query's final GroupBy is grouped on the client, and Where, OrderBy, Skip, Take, Distinct, First, Single,
        /// Last and ElementAt applied there).
        /// </summary>
        private static bool GroupsReturned(IOperation groupBy)
        {
            var current = groupBy;
            while (true)
            {
                var parent = current.Parent;
                while (parent is IConversionOperation)
                {
                    parent = parent.Parent;
                }

                switch (parent)
                {
                    case IArgumentOperation { Parent: IInvocationOperation consumer } argument when argument == consumer.Arguments.FirstOrDefault():
                        if (Materializing.Contains(consumer.TargetMethod.Name))
                        {
                            return true;
                        }

                        if (!GroupPassThrough.Contains(consumer.TargetMethod.Name))
                        {
                            return false;
                        }

                        current = consumer;
                        continue;
                    case IForEachLoopOperation:
                        return true;
                    default:
                        return false;
                }
            }
        }

        /// <summary>Whether a query operator is applied to groups (its source's elements are IGrouping).</summary>
        private static bool OfGroups(IInvocationOperation invocation)
            => invocation.TargetMethod is { IsGenericMethod: true } method
               && method.TypeArguments.Length > 0
               && method.TypeArguments[0] is INamedTypeSymbol { Name: "IGrouping" };

        private static IOperation Unwrap(IOperation operation)
        {
            while (operation is IConversionOperation conversion)
            {
                operation = conversion.Operand;
            }

            return operation;
        }

        // How filters' messages suggest the client (the code fix is offered for those).
        private const string OnTheClient = "filter on the client";

        /// <summary>The parts of a predicate SOQL can't express (the first, which the provider would report).</summary>
        private static IEnumerable<(Location Location, string Reason)> Filters(IAnonymousFunctionOperation predicate, IParameterSymbol parameter)
        {
            const string Instead = "add a formula field that computes it and filter by that, or " + OnTheClient;
            const string TwoFields = "SOQL compares a field with a value, not with another field: add a formula field that compares them (a checkbox) and filter by it, or " + OnTheClient;
            foreach (var operation in Own(predicate.Body))
            {
                switch (operation)
                {
                    case IBinaryOperation { OperatorKind: var kind } comparison when IsComparison(kind):
                    {
                        var left = Reads(comparison.LeftOperand, parameter);
                        var right = Reads(comparison.RightOperand, parameter);
                        if (left && right && !ComparesConditionsOrItself(comparison, parameter))
                        {
                            yield return (comparison.Syntax.GetLocation(), TwoFields);
                            continue;
                        }

                        var side = left ? comparison.LeftOperand : right ? comparison.RightOperand : null;
                        var equality = kind is BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals;
                        if (side != null && Computed(Unwrap(side), parameter, Instead, equality) is { } reason)
                        {
                            yield return (side.Syntax.GetLocation(), reason);
                        }

                        break;
                    }

                    // a.Name.Length is > 3
                    case IIsPatternOperation pattern when Reads(pattern.Value, parameter) && Computed(Unwrap(pattern.Value), parameter, Instead, equality: false) is { } reason:
                        yield return (pattern.Value.Syntax.GetLocation(), reason);
                        break;

                    // EF.Functions.Like(a.Id, "001%"): Salesforce rejects LIKE of an Id.
                    case IInvocationOperation { TargetMethod: { Name: "Like", ContainingType.Name: "DbFunctionsExtensions" } } like
                        when like.Arguments.Length >= 2 && Reads(like.Arguments[1].Value, parameter) && IsIdProperty(Unwrap(like.Arguments[1].Value)):
                        yield return (like.Arguments[1].Value.Syntax.GetLocation(), IdLike("EF.Functions.Like"));
                        break;

                    // a.Name.Trim().Contains("x"), a.Name.Equals(a.Site), string.Equals(a.Name, a.Site)
                    case IInvocationOperation { TargetMethod: { ContainingType.SpecialType: SpecialType.System_String, Name: var name } } call when StringMethods.Contains(name):
                    {
                        var operands = (call.Instance != null ? new[] { call.Instance } : []).Concat(call.Arguments.Select(a => a.Value))
                            .Where(o => o.Type?.SpecialType == SpecialType.System_String).ToList();
                        if (name is "StartsWith" or "EndsWith" or "Contains" && call.Instance is { } searched && Reads(searched, parameter)
                            && IsIdProperty(Unwrap(searched)))
                        {
                            yield return (searched.Syntax.GetLocation(), IdLike($"{name}()"));
                        }
                        else if (operands.Count(o => Reads(o, parameter)) > 1)
                        {
                            yield return (call.Syntax.GetLocation(), TwoFields);
                        }
                        else if (operands.FirstOrDefault(o => Reads(o, parameter)) is { } field
                                 && Computed(Unwrap(field), parameter, Instead, equality: name != "CompareTo" || ComparedForEquality(call)) is { } reason)
                        {
                            yield return (field.Syntax.GetLocation(), reason);
                        }

                        break;
                    }
                }
            }
        }

        // LIKE of a property the analyzer takes for an Id by its name.
        private static string IdLike(string method)
            => $"Salesforce can't filter an Id or a lookup with LIKE (it rejects one as an INVALID_QUERY_FILTER_OPERATOR), so {method} of an Id "
               + "can't be translated: compare the Id with ==, test the object a polymorphic lookup points to with is, or " + OnTheClient
               + " (the analyzer can't see the model: it takes a property named ...Id for an Id or lookup, and misses a lookup named otherwise, "
               + "Partner__c; a text field named ...Id is marked with IsSalesforceReference(false))";

        /// <summary>
        /// Whether a comparison (<c>a.CompareTo(b)</c>) is compared for equality: <c>== 0</c> or <c>!= 0</c>, which the provider
        /// translates as <c>=</c> and <c>!=</c>, not as a range.
        /// </summary>
        private static bool ComparedForEquality(IOperation comparison)
        {
            var parent = comparison.Parent;
            while (parent is IConversionOperation or IParenthesizedOperation)
            {
                parent = parent.Parent;
            }

            return parent is IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals };
        }

        /// <summary>
        /// Why an operand that reads a field isn't a field SOQL can filter by, or null. <paramref name="equality"/>: it's
        /// compared for equality (==, !=, Equals, StartsWith, EndsWith, Contains), where a case conversion of a field
        /// (<c>a.Email.ToLower() == email.ToLower()</c>) translates.
        /// </summary>
        private static string? Computed(IOperation side, IParameterSymbol parameter, string instead, bool equality) => side switch
        {
            IBinaryOperation { OperatorKind: BinaryOperatorKind.Add, Type.SpecialType: SpecialType.System_String }
                => $"SOQL filters can't join fields' text (concatenation): {instead}",
            IBinaryOperation { OperatorKind: BinaryOperatorKind.Add or BinaryOperatorKind.Subtract or BinaryOperatorKind.Multiply or BinaryOperatorKind.Divide or BinaryOperatorKind.Remainder }
                => $"SOQL filters can't compute with fields (arithmetic): {instead}",
            IPropertyReferenceOperation { Property.Name: "Length", Instance.Type.SpecialType: SpecialType.System_String }
                => $"SOQL has no string length (LEN only exists in formulas): {instead}",
            IInvocationOperation { TargetMethod: { ContainingType.SpecialType: SpecialType.System_String, IsStatic: false, Name: var conversion }, Instance: { } converted }
                when CaseConversions.Contains(conversion)
                => IsIdProperty(Unwrap(converted))
                    ? $"Salesforce matches Ids with their case, so {conversion}() of an Id can't be translated: compare the Id itself "
                      + "(the analyzer takes a property named ...Id for an Id or lookup, as the provider does unless the model marks it as text "
                      + "with IsSalesforceReference(false), which the analyzer can't see)"
                    : !equality
                        ? $"SOQL compares text ranges in the order Salesforce sorts text, which ignores the case of ASCII letters already, so {conversion}() "
                          + "of a field can't be translated in a range: compare the field itself"
                        : Computed(Unwrap(converted), parameter, instead, equality),
            // string.Compare(a.Name.ToLower(), "m") < 0: a range.
            IInvocationOperation { TargetMethod: { ContainingType.SpecialType: SpecialType.System_String, IsStatic: true, Name: "Compare" } } compare
                => compare.Arguments.Select(a => Unwrap(a.Value)).Where(a => a.Type?.SpecialType == SpecialType.System_String && Reads(a, parameter))
                    .Select(a => a is IInvocationOperation { TargetMethod.Name: var name } && CaseConversions.Contains(name) ? Computed(a, parameter, instead, equality) : null)
                    .FirstOrDefault(r => r != null),
            IInvocationOperation { TargetMethod: { ContainingType.SpecialType: SpecialType.System_String, IsStatic: false, Name: var name } }
                when !StringMethods.Contains(name)
                => $"SOQL can't apply string.{name}() to a field in a filter: {instead} (or, for prefixes and parts, use StartsWith, EndsWith or Contains)",
            IInvocationOperation { TargetMethod.ContainingType: { Name: "Math", ContainingNamespace.Name: "System" } }
                => $"SOQL has no math functions in filters: {instead}",
            // A conditional translates as its branches under its condition (whose own comparisons are checked themselves).
            IConditionalOperation conditional
                => Computed(Unwrap(conditional.WhenTrue), parameter, instead, equality)
                   ?? (conditional.WhenFalse is { } whenFalse ? Computed(Unwrap(whenFalse), parameter, instead, equality) : null),
            ICoalesceOperation coalesce when Reads(coalesce.WhenNull, parameter)
                => "SOQL can't filter by ?? between fields: write it with || and == null",
            _ => null
        };

        /// <summary>
        /// Comparisons of two operands reading the record that translate all the same: two conditions (<c>a.IsActive ==
        /// (a.Count &gt; 5)</c>: both true or both false), unless one reads a parent's checkbox (null without the parent),
        /// and a field of the record with itself (<c>a.Name == a.Name</c>: always true).
        /// </summary>
        private static bool ComparesConditionsOrItself(IBinaryOperation comparison, IParameterSymbol parameter)
        {
            if (comparison.OperatorKind is not (BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals))
            {
                return false;
            }

            var (left, right) = (Unwrap(comparison.LeftOperand), Unwrap(comparison.RightOperand));
            if (left.Type?.SpecialType == SpecialType.System_Boolean && right.Type?.SpecialType == SpecialType.System_Boolean)
            {
                return !Own(left).Concat(Own(right)).OfType<IPropertyReferenceOperation>()
                    .Any(p => p.Type?.SpecialType == SpecialType.System_Boolean && !IsOwnProperty(p, parameter));
            }

            return left is IPropertyReferenceOperation leftProperty && right is IPropertyReferenceOperation rightProperty
                   && IsOwnProperty(leftProperty, parameter) && IsOwnProperty(rightProperty, parameter)
                   && SymbolEqualityComparer.Default.Equals(leftProperty.Property, rightProperty.Property);
        }

        /// <summary>A property of the record itself (<c>a.Name</c>), not of a parent or of another property.</summary>
        private static bool IsOwnProperty(IPropertyReferenceOperation property, IParameterSymbol parameter)
            => property.Instance is { } instance && Unwrap(instance) is IParameterReferenceOperation reference
               && SymbolEqualityComparer.Default.Equals(reference.Parameter, parameter);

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
