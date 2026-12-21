using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Sussman.EntityFrameworkCore.Salesforce.CodeFixes;
using Sussman.EntityFrameworkCore.Salesforce.Generators;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>The analyzer flagging LINQ SOQL can't express, on Salesforce contexts' queries only.</summary>
public class SalesforceQueryAnalyzerTests
{
    private const string Model = """
        using System;
        using System.Collections.Generic;
        using System.ComponentModel.DataAnnotations.Schema;
        using System.Linq;
        using System.Threading.Tasks;
        using Microsoft.EntityFrameworkCore;

        public class Account
        {
            public string Id { get; set; } = null!;
            public string? Name { get; set; }
            public string? Site { get; set; }
            public int NumberOfEmployees { get; set; }
            public decimal? AnnualRevenue { get; set; }
            public bool IsPartner { get; set; }
            public string? OwnerId { get; set; }
            public DateTime CreatedDate { get; set; }
            public List<Contact> Contacts { get; set; } = new();
            [NotMapped] public List<Contact> Recent { get; set; } = new();
            public List<Phone> Phones { get; set; } = new();
        }

        [ComplexType]
        public class Phone
        {
            public string? Number { get; set; }
        }

        public class Contact
        {
            public string Id { get; set; } = null!;
            public string? LastName { get; set; }
            public string? AccountId { get; set; }
            public string? OwnerId { get; set; }
            public string? ReportsToId { get; set; }
            public DateTime CreatedDate { get; set; }
            public int Age { get; set; }
            public decimal? Amount { get; set; }
            public Account? Account { get; set; }
            public List<Case> Cases { get; set; } = new();
        }

        public class Case
        {
            public string Id { get; set; } = null!;
            public string? Subject { get; set; }
            public string? ContactId { get; set; }
        }

        public class CrmContext : DbContext
        {
            public DbSet<Account> Accounts => Set<Account>();
            public DbSet<Contact> Contacts => Set<Contact>();
            protected override void OnConfiguring(DbContextOptionsBuilder options) => options.UseSalesforce();
        }

        public class OtherContext : DbContext
        {
            public DbSet<Account> Accounts => Set<Account>();
        }
        """;

    private static List<MetadataReference> References(bool otherProvider = false, MetadataReference? extra = null)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(path => Path.GetFileName(path) is var name
                           && (name.StartsWith("System.", StringComparison.Ordinal) || name is "mscorlib.dll" or "netstandard.dll"
                               || name.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal)
                               && (otherProvider || !name.StartsWith("Microsoft.EntityFrameworkCore.InMemory", StringComparison.Ordinal))
                               || name.StartsWith("Sussman.", StringComparison.Ordinal) || name == "Microsoft.CSharp.dll"
                               || name.StartsWith("Microsoft.Extensions.", StringComparison.Ordinal)))
            .Select(path => MetadataReference.CreateFromFile(path))
            .Append(MetadataReference.CreateFromFile(typeof(DbContext).Assembly.Location))
            .Append(MetadataReference.CreateFromFile(typeof(SalesforceDbContextOptionsExtensions).Assembly.Location))
            .ToList<MetadataReference>();
        if (otherProvider)
        {
            references.Add(MetadataReference.CreateFromFile(typeof(InMemoryDbContextOptionsExtensions).Assembly.Location));
        }

        if (extra != null)
        {
            references.Add(extra);
        }

        return references;
    }

    private static readonly CSharpCompilationOptions Options = new(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable);

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string code, bool otherProvider = false, MetadataReference? extra = null, string? otherFile = null)
    {
        var compilation = CSharpCompilation.Create("App",
            [CSharpSyntaxTree.ParseText(Model), CSharpSyntaxTree.ParseText(code), .. otherFile == null ? [] : new[] { CSharpSyntaxTree.ParseText(otherFile) }],
            References(otherProvider, extra), Options);
        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors));
        return await compilation.WithAnalyzers([new SalesforceQueryAnalyzer()]).GetAnalyzerDiagnosticsAsync();
    }

    private static string Query(string body, string members = "") => $$"""
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Threading.Tasks;
        using Microsoft.EntityFrameworkCore;
        using Microsoft.Extensions.DependencyInjection;

        public static class Queries
        {
            public static async Task Run(CrmContext context, OtherContext other, List<string> ids)
            {
                {{body}}
            }
            {{members}}
        }
        """;

    private const string Active = "static IQueryable<Account> Active(IQueryable<Account> q) => q.Where(a => a.Site != null);";

    [Theory]
    [InlineData("Active(context.Accounts).Last();", Active, "SFEF103", "Last needs an order")]
    [InlineData("Active(context.Accounts).Reverse().ToList();", Active, "SFEF101", "Reverse can't be translated")]
    [InlineData("Active(context.Accounts).Where(a => a.Name == a.Site).ToList();", Active, "SFEF102", "not with another field")]
    [InlineData("await Active(context.Accounts).LastOrDefaultAsync();", Active, "SFEF103", "LastOrDefaultAsync needs an order")]
    [InlineData("Active(context.Accounts).Last();", "static IQueryable<Account> Active(IQueryable<Account> q) { return q.Where(a => a.Site != null); }", "SFEF103", "Last needs an order")]
    // Generic, nested, over the context, an extension of IQueryable, a local function.
    [InlineData("Page(context.Accounts.OrderBy(a => a.Name)).Last();", "static IQueryable<T> Page<T>(IQueryable<T> q) => q.Skip(10);", "SFEF103", "after Skip or Take")]
    [InlineData("Active(Recent(context.Accounts)).Last();", Active + " static IQueryable<Account> Recent(IQueryable<Account> q) => q.Where(a => a.CreatedDate > DateTime.Today);", "SFEF103", "Last needs an order")]
    [InlineData("Accounts(context).Last();", "static IQueryable<Account> Accounts(CrmContext db) => db.Accounts;", "SFEF103", "Last needs an order")]
    [InlineData("context.Accounts.OrderBy(a => a.Name).Paged().Last();", "static IQueryable<Account> Paged(this IQueryable<Account> q) => q.Take(5);", "SFEF103", "after Skip or Take")]
    // The helper's operators in every check of the chain: a page before a filter and a count, before GroupBy.
    [InlineData("Page(context.Accounts).Where(a => a.Site != null).Count();", "static IQueryable<Account> Page(IQueryable<Account> q) => q.Skip(10);", "SFEF101", "Count can't follow them")]
    [InlineData("Page(context.Accounts).GroupBy(a => a.Site).ToList();", "static IQueryable<Account> Page(IQueryable<Account> q) => q.Skip(10);", "SFEF101", "SOQL can't return groups")]
    [InlineData("IQueryable<Account> Mine(IQueryable<Account> q) => q.Where(a => a.OwnerId == \"x\"); Mine(context.Accounts).Last();", "", "SFEF103", "Last needs an order")]
    public async Task Queries_are_followed_through_helper_methods_in_the_same_file(string query, string members, string id, string message)
    {
        var diagnostic = Assert.Single(await AnalyzeAsync(Query(query, members)));

        Assert.Equal(id, diagnostic.Id);
        Assert.Contains(message, diagnostic.GetMessage());
    }

    [Theory]
    // The helper's orderings are the query's.
    [InlineData("Ordered(context.Accounts).Last();", "static IQueryable<Account> Ordered(IQueryable<Account> q) => q.OrderBy(a => a.Name);")]
    [InlineData("context.Accounts.Ordered().Last();", "static IQueryable<Account> Ordered(this IQueryable<Account> q) => q.OrderBy(a => a.Name);")]
    [InlineData("Active(context.Accounts.OrderBy(a => a.Name)).Last();", Active)]
    [InlineData("var q = context.Accounts.Where(a => a.Site != null); if (ids.Count > 0) q = q.Ordered(); q.Last();", "static IQueryable<Account> Ordered(this IQueryable<Account> q) => q.OrderBy(a => a.Name);")]
    // What translates through a helper as written inline: a value's Contains, a semi-join, a count of a page.
    [InlineData("Active(context.Accounts).Select(a => a.Name).Contains(\"x\");", Active)]
    [InlineData("context.Accounts.Where(a => Named(context.Contacts).Select(c => c.AccountId).Contains(a.Id)).ToList();", "static IQueryable<Contact> Named(IQueryable<Contact> q) => q.Where(c => c.LastName != null);")]
    [InlineData("NoTrack(context.Accounts.Take(5)).Count();", "static IQueryable<Account> NoTrack(IQueryable<Account> q) => q.AsNoTracking();")]
    // A parameter without an argument written (a default value): the walk stops there.
    [InlineData("Either(context.Accounts).Last();", "static IQueryable<Account> Either(IQueryable<Account> q, IQueryable<Account>? fallback = null) => fallback!;")]
    // Not followed: more than a return, overridable.
    [InlineData("Active(context.Accounts).Last();", "static IQueryable<Account> Active(IQueryable<Account> q) { var r = q.Where(a => a.Site != null); return r; }")]
    [InlineData("new Helpers().Active(context.Accounts).Last();", "} public class Helpers { public virtual IQueryable<Account> Active(IQueryable<Account> q) => q.Where(a => a.Site != null);")]
    // Recursive: followed a few calls deep, then left.
    [InlineData("Loop(context.Accounts).Last();", "static IQueryable<Account> Loop(IQueryable<Account> q) => Loop(q);")]
    // A helper's parameter isn't the query it's called with when the helper's own operators are analyzed.
    [InlineData("Active(context.Accounts).ToList();", "static IQueryable<Account> Active(IQueryable<Account> q) => q.Reverse();")]
    public async Task Helper_methods_are_followed_only_where_sound(string query, string members)
        => Assert.Empty(await AnalyzeAsync(Query(query, members)));

    [Fact]
    public async Task Helper_methods_over_contexts_not_over_Salesforce_are_not_checked()
        => Assert.Empty(await AnalyzeAsync(Query("Active(other.Accounts).Last();", Active), otherProvider: true));

    [Fact]
    public async Task Helper_methods_in_other_files_are_not_followed()
    {
        // Reading them would need the other file's semantic model (Compilation.GetSemanticModel, RS1030).
        const string helpers = """
            using System.Linq;
            public static class Helpers
            {
                public static IQueryable<Account> Active(IQueryable<Account> q) => q.Where(a => a.Site != null);
            }
            """;

        Assert.Empty(await AnalyzeAsync(Query("Helpers.Active(context.Accounts).Last();"), otherFile: helpers));
    }

    [Theory]
    [InlineData("context.Accounts.Union(context.Accounts).ToList();", "SFEF101", "Union can't be translated to SOQL")]
    [InlineData("context.Contacts.Concat(context.Contacts).ToList();", "SFEF101", "SOQL has no UNION ALL")]
    [InlineData("context.Accounts.Reverse().ToList();", "SFEF101", "Reverse")]
    [InlineData("context.Accounts.OrderBy(a => a.Name).SkipWhile(a => a.Name != \"x\").ToList();", "SFEF101", "SkipWhile")]
    [InlineData("context.Accounts.Last();", "SFEF103", "Last needs an order")]
    [InlineData("await context.Accounts.Where(a => a.Site == \"x\").LastOrDefaultAsync();", "SFEF103", "LastOrDefaultAsync needs an order")]
    [InlineData("context.Accounts.Where(a => a.Name == a.Site).ToList();", "SFEF102", "not with another field")]
    [InlineData("context.Accounts.Where(a => a.NumberOfEmployees * 2 > 10).ToList();", "SFEF102", "arithmetic")]
    [InlineData("context.Accounts.Count(a => a.Name!.Length > 3);", "SFEF102", "string length")]
    [InlineData("context.Accounts.Where(a => a.Name!.Trim() == \"x\").ToList();", "SFEF102", "string.Trim()")]
    [InlineData("context.Accounts.Where(a => a.Id.ToLower() == \"acme\").ToList();", "SFEF102", "Salesforce matches Ids with their case")]
    [InlineData("context.Accounts.Where(a => a.OwnerId!.ToLower() == \"x\").ToList();", "SFEF102", "a property named ...Id for an Id or lookup, as the provider does unless the model marks it as text with IsSalesforceReference(false)")]
    [InlineData("context.Accounts.Where(a => a.OwnerId!.ToUpperInvariant().StartsWith(\"005\")).ToList();", "SFEF102", "ToUpperInvariant() of an Id")]
    [InlineData("context.Accounts.Where(a => a.OwnerId!.StartsWith(\"005\")).ToList();", "SFEF102", "Salesforce can't filter an Id or a lookup with LIKE")]
    [InlineData("context.Accounts.Where(a => a.Id.Contains(\"x\", StringComparison.OrdinalIgnoreCase)).ToList();", "SFEF102", "Contains() of an Id can't be translated")]
    [InlineData("context.Accounts.Where(a => EF.Functions.Like(a.OwnerId, \"005%\")).ToList();", "SFEF102", "EF.Functions.Like of an Id can't be translated")]
    [InlineData("context.Accounts.Where(a => Math.Abs(a.NumberOfEmployees) > 3).ToList();", "SFEF102", "math functions")]
    [InlineData("await context.Accounts.AnyAsync(a => (a.Site == null ? a.Name!.Trim() : a.Site) == \"x\");", "SFEF102", "string.Trim()")]
    [InlineData("context.Set<Account>().Where(a => a.Name == a.Site).ToList();", "SFEF102", "another field")]
    [InlineData("context.Accounts.Where(a => a.Name + \" \" + a.Site == \"x\").ToList();", "SFEF102", "concatenation")]
    [InlineData("context.Accounts.Where(a => a.Name!.ToLower().CompareTo(\"m\") > 0).ToList();", "SFEF102", "can't be translated in a range")]
    [InlineData("context.Accounts.Where(a => string.Compare(a.Name!.ToUpper(), \"M\") < 0).ToList();", "SFEF102", "ToUpper() of a field can't be translated in a range")]
    [InlineData("context.Accounts.Where(a => a.Name!.Trim().ToLower() == \"x\").ToList();", "SFEF102", "string.Trim()")]
    [InlineData("context.Accounts.Where(a => a.Name!.ToLower() == a.Site!.ToLower()).ToList();", "SFEF102", "not with another field")]
    [InlineData("context.Accounts.Where(a => a.Name!.Equals(a.Site)).ToList();", "SFEF102", "another field")]
    [InlineData("context.Accounts.Where(a => (a.Name ?? a.Site) == \"x\").ToList();", "SFEF102", "?? between fields")]
    [InlineData("context.Contacts.Where(c => c.Account!.IsPartner == (c.LastName == \"x\")).ToList();", "SFEF102", "another field")]
    [InlineData("context.Accounts.Where(a => a.Name!.Length == a.Name.Length).ToList();", "SFEF102", "another field")]
    [InlineData("context.Accounts.All(a => a.Name == a.Site);", "SFEF102", "not with another field")]
    [InlineData("context.Accounts.Contains(new Account());", "SFEF101", "Contains can't be translated")]
    [InlineData("context.Accounts.Where(a => context.Contacts.Select(c => c.LastName).Contains(\"Doe\")).ToList();", "SFEF101", "Contains can't be translated")]
    [InlineData("context.Accounts.Select(a => a.Name + \"x\").Contains(\"x\");", "SFEF101", "Contains can't be translated")]
    [InlineData("context.Accounts.Where(a => context.Contacts.Select(c => c.AccountId).Take(5).Contains(a.Id)).ToList();", "SFEF101", "Contains can't be translated")]
    [InlineData("context.Accounts.Where(a => context.Contacts.Select(c => c.Account!.Id).Contains(a.Id)).ToList();", "SFEF101", "Contains can't be translated")]
    // A semi-join only in a filter, and not in a subquery's (SOQL doesn't nest them).
    [InlineData("context.Accounts.Select(a => context.Contacts.Select(c => c.AccountId).Contains(a.Id)).ToList();", "SFEF101", "Contains can't be translated")]
    [InlineData("context.Accounts.OrderBy(a => context.Contacts.Select(c => c.AccountId).Contains(a.Id)).ToList();", "SFEF101", "Contains can't be translated")]
    [InlineData("context.Accounts.Where(a => context.Contacts.Any(c => context.Accounts.Select(x => x.Id).Contains(c.AccountId!))).ToList();", "SFEF101", "Contains can't be translated")]
    [InlineData("var contacts = context.Contacts.Take(5); context.Accounts.Where(a => contacts.Select(c => c.AccountId).Contains(a.Id)).ToList();", "SFEF101", "Contains can't be translated")]
    [InlineData("context.Accounts.OrderBy(a => 3).Last();", "SFEF103", "Last needs an order")]
    [InlineData("context.Accounts.OrderBy(a => a.Name).OrderBy(a => true).ElementAt(1);", "SFEF103", "ElementAt needs an order")]
    [InlineData("context.Accounts.OrderBy(a => a.Name).Take(10).Last();", "SFEF103", "after Skip or Take")]
    [InlineData("context.Accounts.ElementAt(5);", "SFEF103", "ElementAt needs an order")]
    [InlineData("context.Accounts.GroupBy(a => a.Site).Take(2).Last();", "SFEF103", "Last needs an order")]
    [InlineData("context.Accounts.GroupBy(a => a.Site).ElementAt(1);", "SFEF103", "ElementAt needs an order")]
    [InlineData("context.Accounts.Take(5).GroupBy(a => a.Site).OrderBy(g => g.Key).Last();", "SFEF101", "can't return groups")]
    // Pages the provider still can't count or group: a filter after the page, Skip after Take, a condition over distinct
    // values; groups of a page, of distinct values, of subtotals.
    [InlineData("await context.Accounts.Skip(5).Where(a => a.Site != null).LongCountAsync();", "SFEF101", "LongCountAsync can't follow them")]
    [InlineData("context.Accounts.Take(5).Skip(1).Count();", "SFEF101", "Count can't follow them")]
    [InlineData("context.Accounts.Take(5).Select(a => new { a.Name }).Distinct().Count();", "SFEF101", "Count can't follow them")]
    [InlineData("context.Accounts.Select(a => a.Site).Distinct().Take(5).Any(s => s == \"x\");", "SFEF101", "Any can't follow them")]
    // An aggregate of the groups, ?:, a navigation of the elements, a GroupBy with a result selector (values).
    [InlineData("context.Accounts.GroupBy(a => a.NumberOfEmployees).Select(g => new { g.Key, Count = g.Count() }).Take(3).Any(g => g.Count > 1);", "SFEF101", "Any can't follow them")]
    [InlineData("context.Accounts.Select(a => a.NumberOfEmployees).Distinct().Take(5).Any(n => (n > 3 ? 1 : 2) == 1);", "SFEF101", "Any can't follow them")]
    [InlineData("context.Contacts.GroupBy(c => c.AccountId).Take(2).Any(g => g.Any(c => c.Account!.Name == \"x\"));", "SFEF101", "Any can't follow them")]
    [InlineData("context.Accounts.GroupBy(a => a.Site, (k, rows) => k).Take(2).Any(k => k == \"x\");", "SFEF101", "Any can't follow them")]
    [InlineData("context.Accounts.Take(5).Where(a => a.Site != null).Select(a => a.Name).Contains(\"x\");", "SFEF101", "Contains can't be translated")]
    [InlineData("context.Accounts.Take(5).GroupBy(a => a.Site).ToList();", "SFEF101", "can't return groups")]
    [InlineData("context.Accounts.Select(a => a.Site).Distinct().GroupBy(s => s).ToList();", "SFEF101", "can't return groups")]
    [InlineData("context.Accounts.GroupBy(a => EF.Functions.Rollup(new { a.Site })).ToList();", "SFEF101", "can't return groups")]
    [InlineData("context.Accounts.Select(a => context.Contacts.GroupBy(c => c.LastName).ToList()).ToList();", "SFEF101", "can't return groups")]
    public async Task Untranslatable_LINQ_is_flagged(string query, string id, string message)
    {
        var diagnostic = Assert.Single(await AnalyzeAsync(Query(query)));

        Assert.Equal(id, diagnostic.Id);
        Assert.Contains(message, diagnostic.GetMessage());
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
    }

    [Theory]
    [InlineData("context.Accounts.Where(a => a.Name == \"x\" && a.NumberOfEmployees > 10 || a.Site != null).ToList();")]
    [InlineData("context.Accounts.Where(a => a.Name!.StartsWith(\"A\") && a.Site!.Contains(\"x\") && ids.Contains(a.Id)).ToList();")]
    [InlineData("context.Accounts.OrderBy(a => a.Name).Last();")]
    [InlineData("context.Accounts.OrderBy(a => 3).ThenBy(a => a.Name).Last();")]
    [InlineData("context.Accounts.OrderBy(a => a.Name).ThenBy(a => ids.Count).Last();")]
    [InlineData("context.Accounts.All(a => a.Name != null);")]
    [InlineData("await context.Accounts.Where(a => a.Site != null).AllAsync(a => a.Name!.StartsWith(\"A\"));")]
    [InlineData("context.Accounts.Where(a => context.Contacts.Select(c => c.AccountId).Contains(a.Id)).ToList();")]
    [InlineData("context.Accounts.Where(a => !context.Contacts.Where(c => c.LastName == \"Doe\").OrderBy(c => c.LastName).Select(c => c.AccountId).Distinct().Contains(a.Id)).ToList();")]
    [InlineData("context.Contacts.Where(c => context.Set<Account>().Select(a => a.Id).Contains(c.AccountId!)).ToList();")]
    [InlineData("var contacts = context.Contacts; context.Accounts.Where(a => contacts.Select(c => c.AccountId).Contains(a.Id)).ToList();")]
    [InlineData("var vips = context.Contacts.Where(c => c.LastName != null); await context.Accounts.CountAsync(a => vips.Select(c => c.AccountId).Contains(a.Id));")]
    [InlineData("context.Accounts.Count(a => a.Site != null);")]
    // A case conversion of a field compared with a value: SOQL's = and LIKE, which ignore case.
    [InlineData("context.Accounts.Where(a => a.Name!.ToLower() == \"acme\").ToList();")]
    // Compared with 0 for equality: = and !=, not a range.
    [InlineData("context.Accounts.Where(a => a.Name!.ToLower().CompareTo(\"acme\") == 0).ToList();")]
    [InlineData("context.Accounts.Where(a => string.Compare(a.Name!.ToUpper(), \"ACME\") != 0).ToList();")]
    [InlineData("context.Accounts.Where(a => 0 == (a.Name!.ToLower().CompareTo(\"acme\"))).ToList();")]
    [InlineData("context.Accounts.Where(a => a.Name!.ToLower().Contains(ids[0].ToLower()) || \"X\" == a.Site!.ToUpperInvariant()).ToList();")]
    [InlineData("context.Accounts.Where(a => a.Name!.ToUpper().StartsWith(\"A\") && string.Equals(a.Site!.ToLower(), \"x\", StringComparison.OrdinalIgnoreCase)).ToList();")]
    [InlineData("context.Accounts.Take(5).ToList().Count();")]
    // A page's rows, counted (or tested) on the client.
    [InlineData("context.Accounts.Take(5).Count();")]
    [InlineData("context.Accounts.OrderBy(a => a.Name).Take(5).Any(a => a.Site != null);")]
    [InlineData("await context.Accounts.Take(5).AnyAsync();")]
    [InlineData("context.Accounts.Take(5).All(a => a.Name != null);")]
    [InlineData("await context.Accounts.OrderBy(a => a.Name).Skip(5).AllAsync(a => a.Name != null);")]
    [InlineData("context.Accounts.Select(a => a.Name).Take(5).Contains(\"x\");")]
    [InlineData("context.Accounts.OrderBy(a => a.Name).Skip(1).Take(5).Distinct().Select(a => new { a.Name }).Count();")]
    [InlineData("context.Accounts.Take(5).OrderBy(a => a.Name).Count(a => a.Site != null);")]
    [InlineData("context.Accounts.Select(a => a.Site).Distinct().Take(5).Count();")]
    // A condition over a page of distinct values or groups that the client evaluates as Salesforce does, and a page of groups.
    [InlineData("context.Accounts.Select(a => a.NumberOfEmployees).Distinct().Take(5).Any(n => n > 10 || n < 2);")]
    [InlineData("context.Accounts.Select(a => a.IsPartner).Distinct().Take(5).Count(p => p);")]
    [InlineData("context.Accounts.GroupBy(a => a.Site).Take(2).Count(g => g.Count() > 1);")]
    [InlineData("context.Accounts.GroupBy(a => a.NumberOfEmployees).Select(g => new { g.Key, Count = g.Count() }).Take(3).Any(g => g.Key > 1);")]
    [InlineData("context.Accounts.GroupBy(a => new { a.IsPartner, a.NumberOfEmployees }).Select(g => g.Key).Take(3).Any(k => k.IsPartner && k.NumberOfEmployees == 3);")]
    [InlineData("context.Accounts.GroupBy(a => a.Site).Where(g => g.Count() > 1).AsNoTracking().ToList();")]
    // A final GroupBy: the rows, grouped on the client.
    [InlineData("context.Accounts.GroupBy(a => a.Site).ToList();")]
    [InlineData("context.Accounts.GroupBy(a => a.Site, a => a.Name).AsNoTracking().ToList();")]
    [InlineData("foreach (var g in context.Accounts.GroupBy(a => a.Site)) { }")]
    // Filtered, ordered and paged on the client.
    [InlineData("context.Accounts.GroupBy(a => a.Site).Where(g => g.Count() > 1).ToList();")]
    [InlineData("context.Accounts.GroupBy(a => a.Site).OrderBy(g => g.Key).Take(2).ToList();")]
    [InlineData("context.Accounts.GroupBy(a => a.Site).First();")]
    [InlineData("context.Accounts.GroupBy(a => a.Site).Distinct().ToList();")]
    [InlineData("var q = context.Accounts; foreach (var g in q.GroupBy(a => a.Site).Distinct()) { }")]
    [InlineData("context.Accounts.GroupBy(a => a.Site).OrderBy(g => g.Key).Take(2).Last();")]
    [InlineData("await context.Accounts.GroupBy(a => a.Site).OrderBy(g => g.Key).ElementAtOrDefaultAsync(1);")]
    [InlineData("context.Accounts.OrderBy(a => a.Name).GroupBy(a => a.Site).LastOrDefault(g => g.Count() > 1);")]
    [InlineData("context.Accounts.GroupBy(a => a.Site).Take(5).Max(g => g.Count());")]
    [InlineData("context.Accounts.GroupBy(a => a.Site).Select(g => g.Count()).Max();")]
    // Aggregates of a page (on the client), and after DefaultIfEmpty.
    [InlineData("context.Accounts.OrderBy(a => a.Name).Take(5).Sum(a => a.NumberOfEmployees);")]
    [InlineData("context.Accounts.Where(a => a.Site == \"x\").DefaultIfEmpty().Select(a => a!.Name).ToList();")]
    [InlineData("context.Accounts.Select(a => a.NumberOfEmployees).DefaultIfEmpty().Max();")]
    [InlineData("context.Accounts.Where(a => a.Contacts.All(c => c.LastName != null)).ToList();")]
    [InlineData("context.Accounts.Select(a => a.Id).Contains(\"001\");")]
    [InlineData("EF.CompileQuery((CrmContext ctx) => ctx.Accounts.Select(a => a.Id).Contains(\"001\"));")]
    [InlineData("context.Accounts.Select(a => a.NumberOfEmployees).Contains(ids.Count);")]
    [InlineData("context.Accounts.Select(a => a.Name).Contains(ids.First(n => n.Length > 3));")]
    [InlineData("context.Contacts.Where(c => c.LastName != null).OrderBy(c => c.LastName).Select(c => c.Account!.Name).Contains(\"x\");")]
    [InlineData("context.Accounts.GroupBy(a => a.Site).Select(g => new { g.Key, Count = g.Count() }).ToList();")]
    [InlineData("context.Accounts.Where(a => a.Contacts.Any(c => c.LastName == \"Doe\")).ToList();")]
    [InlineData("context.Accounts.Where(a => (a.Name ?? \"none\") == \"x\").ToList();")]
    [InlineData("context.Accounts.Where(a => a.AnnualRevenue > 1000 * 2).ToList();")]
    [InlineData("context.Accounts.AsEnumerable().Reverse().ToList();")]
    [InlineData("context.Accounts.ToList().Where(a => a.Name == a.Site).ToList();")]
    [InlineData("context.Accounts.OrderBy(a => a.Name).ElementAt(2);")]
    [InlineData("context.Accounts.Where(a => ids.Contains(a.Id) && a.Name!.Contains(\"x\")).ToList();")]
    [InlineData("context.Accounts.GroupBy(a => a.Site).Where(g => g.Count() > 1).Select(g => g.Key).ToList();")]
    [InlineData("context.Accounts.Where(a => (a.Site == null ? a.Name : a.Site) == \"x\").ToList();")]
    [InlineData("context.Accounts.Where(a => (a.Site != null ? a.Site : a.Name)!.StartsWith(\"x\")).ToList();")]
    [InlineData("context.Accounts.Where(a => (a.NumberOfEmployees > 5) == (a.Name == \"x\")).ToList();")]
    [InlineData("context.Accounts.Where(a => !(a.NumberOfEmployees > 5) != (a.AnnualRevenue > 10)).ToList();")]
    [InlineData("context.Accounts.Where(a => a.Site == a.Site).ToList();")]
    [InlineData("context.Accounts.Where(a => a.IsPartner == (a.NumberOfEmployees > 5)).ToList();")]
    [InlineData("context.Accounts.Where(a => string.IsNullOrEmpty(a.Site == null ? a.Name : a.Site)).ToList();")]
    [InlineData("context.Accounts.Where(a => (a.NumberOfEmployees > 3 ? a.AnnualRevenue : 0) > 10).ToList();")]
    // Members of a nullable value: the nullable field itself.
    [InlineData("context.Accounts.Where(a => a.AnnualRevenue!.Value > 10).OrderBy(a => a.AnnualRevenue!.Value).ToList();")]
    [InlineData("context.Contacts.Where(c => new[] { 1m, 2m }.Contains(c.Amount!.Value)).ToList();")]
    [InlineData("context.Contacts.Where(c => c.Amount.HasValue && !c.Account!.AnnualRevenue.HasValue).ToList();")]
    [InlineData("context.Accounts.Where(a => a.AnnualRevenue.GetValueOrDefault() < 50 || a.AnnualRevenue.GetValueOrDefault(5) == 5).ToList();")]
    [InlineData("context.Accounts.Where(a => a.Contacts.Any(c => c.Account!.AnnualRevenue!.Value > 1)).Sum(a => a.AnnualRevenue!.Value);")]
    public async Task Translatable_and_client_LINQ_is_left_alone(string query)
        => Assert.Empty(await AnalyzeAsync(Query(query)));

    [Fact]
    public async Task Last_of_a_page_of_groups_in_a_subquery_needs_its_order_before_the_page()
    {
        // Only a top-level query's groups are paged on the client: a child relationship's aren't.
        var diagnostics = await AnalyzeAsync(Query("context.Accounts.Select(a => a.Contacts.GroupBy(c => c.LastName).OrderBy(g => g.Key).Take(3).Last()).ToList();"));

        Assert.Contains(diagnostics, d => d.Id == "SFEF103" && d.GetMessage().Contains("after Skip or Take"));
    }

    [Fact]
    public async Task With_another_provider_only_contexts_configured_for_Salesforce_are_checked()
    {
        // OtherContext isn't configured here: with an in-memory (or SQL Server, ...) provider referenced, it could be theirs.
        var diagnostics = await AnalyzeAsync(Query("""
            context.Accounts.Reverse().ToList();
            other.Accounts.Reverse().ToList();
            """), otherProvider: true);

        Assert.Equal(["SFEF101"], diagnostics.Select(d => d.Id));
        Assert.Contains("context.Accounts.Reverse()", diagnostics[0].Location.SourceTree!.ToString().Substring(diagnostics[0].Location.SourceSpan.Start - 17, 30));

        // Registered for Salesforce in the project (AddDbContext<T>(o => o.UseSalesforce())): checked too (at the end of the build).
        var registered = await AnalyzeAsync(Query("""
            other.Accounts.Reverse().ToList();
            new ServiceCollection().AddDbContext<OtherContext>(o => o.UseSalesforce());
            """), otherProvider: true);
        Assert.Equal(["SFEF101"], registered.Select(d => d.Id));

        // AddDbContext<TService, TImplementation>: the implementation's type, not the service's.
        var implementation = await AnalyzeAsync(Query("""
            other.Accounts.Reverse().ToList();
            context.Accounts.Reverse().ToList();
            new ServiceCollection().AddDbContext<DbContext, OtherContext>(o => o.UseSalesforce());
            """), otherProvider: true);
        Assert.Equal(2, implementation.Length);   // OtherContext (registered) and CrmContext (its OnConfiguring)
    }

    [Fact]
    public async Task Any_other_provider_is_recognized_by_its_Use_method()
    {
        // A provider the analyzer doesn't know by name: an assembly with a Use* extension of DbContextOptionsBuilder.
        var provider = CSharpCompilation.Create("Acme.EntityFrameworkCore.Spanner",
            [CSharpSyntaxTree.ParseText("""
                namespace Microsoft.EntityFrameworkCore;
                public static class AcmeSpannerExtensions
                {
                    public static DbContextOptionsBuilder UseAcmeSpanner(this DbContextOptionsBuilder builder) => builder;
                }
                """)],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location), MetadataReference.CreateFromFile(typeof(DbContext).Assembly.Location),
             ..((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Where(p => Path.GetFileName(p) is "System.Runtime.dll" or "netstandard.dll").Select(p => MetadataReference.CreateFromFile(p))],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var image = new MemoryStream();
        var emitted = provider.Emit(image);
        Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));

        var diagnostics = await AnalyzeAsync(Query("other.Accounts.Reverse().ToList();"), extra: MetadataReference.CreateFromImage(image.ToArray()));

        // OtherContext could be that provider's: not checked.
        Assert.Empty(diagnostics);
    }

    [Theory]
    [InlineData("var q = context.Accounts.Where(a => a.Site == \"x\"); q.Last();", "SFEF103", "Last needs an order")]
    [InlineData("IQueryable<Account> q = context.Accounts; q.Reverse().ToList();", "SFEF101", "Reverse")]
    [InlineData("IQueryable<Account> q = context.Accounts.AsQueryable(); q.Reverse().ToList();", "SFEF101", "Reverse")]
    [InlineData("IQueryable<Account> q; q = context.Set<Account>(); q.Reverse().ToList();", "SFEF101", "Reverse")]
    [InlineData("var all = context.Accounts; var sited = all.Where(a => a.Site != null); sited.Where(a => a.Name == a.Site).ToList();", "SFEF102", "another field")]
    [InlineData("var q = context.Accounts.Where(a => a.Site != null); Func<Account> last = () => q.Last();", "SFEF103", "Last needs an order")]
    [InlineData("IQueryable<Account> q = context.Accounts; if (ids.Count > 0) q = q.Where(a => ids.Contains(a.Id)); q.Last();", "SFEF103", "Last needs an order")]
    [InlineData("IQueryable<Account> q = context.Accounts; q = q.Where(a => a.Site != null).Take(5); q.ElementAt(2);", "SFEF103", "ElementAt needs an order")]
    [InlineData("var q = context.Accounts.OrderBy(a => a.Name).Take(10); q.Last();", "SFEF103", "after Skip or Take")]
    public async Task Queries_held_in_locals_are_followed(string query, string id, string message)
    {
        var diagnostic = Assert.Single(await AnalyzeAsync(Query(query)));

        Assert.Equal(id, diagnostic.Id);
        Assert.Contains(message, diagnostic.GetMessage());
    }

    [Theory]
    // Ordered where it's held, or maybe ordered (or limited after its order) by an update.
    [InlineData("var q = context.Accounts.OrderBy(a => a.Name); q.Last();")]
    [InlineData("IQueryable<Account> q = context.Accounts; if (ids.Count > 0) q = q.OrderBy(a => a.Name); q.Last();")]
    [InlineData("IQueryable<Account> q = context.Accounts.OrderBy(a => a.Name); if (ids.Count > 0) q = q.Take(5); q.Last();")]
    [InlineData("var q = context.Accounts.OrderBy(a => a.Name); var page = q.Where(a => a.Site != null); page.ElementAt(3);")]
    // Assigned from something else too, or written to in ways that aren't followed.
    [InlineData("IQueryable<Account> q = context.Accounts; if (ids.Count > 0) q = ids.Select(i => new Account { Id = i }).AsQueryable(); q.Reverse().ToList();")]
    [InlineData("IQueryable<Account> q = context.Accounts; Action reset = () => q = ids.Select(i => new Account { Id = i }).AsQueryable(); q.Reverse().ToList();")]
    [InlineData("IQueryable<Account> q = context.Accounts; Replace(ref q); q.Reverse().ToList(); static void Replace(ref IQueryable<Account> query) { }")]
    [InlineData("IQueryable<Account> q = context.Accounts; ref var alias = ref q; alias = ids.Select(i => new Account { Id = i }).AsQueryable(); q.Reverse().ToList();")]
    [InlineData("IQueryable<Account>? q = null; q ??= context.Accounts; q.Reverse().ToList();")]
    [InlineData("IQueryable<Account> q = context.Accounts; IQueryable<Account> o = context.Accounts; ref var alias = ref (ids.Count > 0 ? ref q : ref o); alias = ids.Select(i => new Account { Id = i }).AsQueryable(); q.Reverse().ToList();")]
    [InlineData("IQueryable<Account> q = context.Accounts; dynamic replacer = new object(); replacer.Replace(ref q); q.Reverse().ToList();")]
    [InlineData("IQueryable<Account> q = context.Accounts, other2 = context.Accounts; (q, other2) = (other2, q); q.Reverse().ToList();")]
    [InlineData("IQueryable<Account> q = ids.Select(i => new Account { Id = i }).AsQueryable(); q.Reverse().ToList();")]
    [InlineData("foreach (var q in new[] { context.Accounts }) { q.Reverse().ToList(); }")]
    [InlineData("if (context.Accounts is IQueryable<Account> q) { q.Reverse().ToList(); }")]
    // Over the client's objects (Enumerable's operators).
    [InlineData("IEnumerable<Account> q = context.Accounts; q.Reverse().ToList();")]
    public async Task Locals_that_may_hold_something_else_are_not_followed(string query)
        => Assert.Empty(await AnalyzeAsync(Query(query)));

    [Fact]
    public async Task Locals_of_contexts_not_over_Salesforce_are_not_checked()
    {
        var diagnostics = await AnalyzeAsync(Query("var q = other.Accounts.Where(a => a.Site != null); q.Reverse().ToList();"), otherProvider: true);

        Assert.Empty(diagnostics);
    }

    [Theory]
    [InlineData("context.Accounts.Select(a => a.Contacts.Last()).ToList();", "SFEF103", "Last needs an order: SOQL has no last child")]
    [InlineData("context.Accounts.Select(a => new { a.Name, Last = a.Contacts.Where(c => c.LastName != null).LastOrDefault() }).ToList();", "SFEF103", "LastOrDefault needs an order")]
    [InlineData("context.Accounts.Select(a => a.Contacts.LastOrDefault(c => c.LastName == \"x\")).ToList();", "SFEF103", "LastOrDefault needs an order")]
    [InlineData("context.Accounts.Select(a => a.Contacts.Select(c => c.LastName).LastOrDefault()).ToList();", "SFEF103", "LastOrDefault needs an order")]
    [InlineData("context.Accounts.Select(a => a.Contacts.OrderBy(c => 3).LastOrDefault()).ToList();", "SFEF103", "LastOrDefault needs an order")]
    [InlineData("context.Accounts.Select(a => a.Contacts.OrderBy(c => c.LastName).OrderBy(c => ids.Count).LastOrDefault()).ToList();", "SFEF103", "LastOrDefault needs an order")]
    [InlineData("context.Accounts.Select(a => a.Contacts.OrderBy(c => c.LastName).Take(2).LastOrDefault()).ToList();", "SFEF103", "after Skip or Take")]
    [InlineData("context.Accounts.Select(a => a.Contacts.OrderBy(c => c.LastName).Skip(1).Last()).ToList();", "SFEF103", "after Skip or Take")]
    [InlineData("context.Accounts.Select(a => a.Contacts.ElementAt(1)).ToList();", "SFEF103", "ElementAt needs an order")]
    [InlineData("context.Accounts.Select(a => a.Contacts.Skip(1).ElementAtOrDefault(ids.Count)).ToList();", "SFEF103", "ElementAtOrDefault needs an order")]
    [InlineData("context.Accounts.Where(a => a.Site != null).OrderBy(a => a.Name).Select(a => new { a.Id, Contact = a.Contacts.ElementAtOrDefault(2) }).ToList();", "SFEF103", "ElementAtOrDefault needs an order")]
    // Grandchildren, a projection held in a local, a set of the context's.
    [InlineData("context.Accounts.Select(a => a.Contacts.OrderBy(c => c.LastName).Select(c => c.Cases.LastOrDefault()).ToList()).ToList();", "SFEF103", "LastOrDefault needs an order")]
    [InlineData("var q = context.Accounts.Where(a => a.Site != null); q.Select(a => a.Contacts.LastOrDefault()).ToList();", "SFEF103", "LastOrDefault needs an order")]
    [InlineData("await context.Set<Account>().Select(a => a.Contacts.Last()).ToListAsync();", "SFEF103", "Last needs an order")]
    // What the provider refuses on the children as on the query.
    [InlineData("context.Accounts.Select(a => a.Contacts.OrderBy(c => c.LastName).Reverse().ToList()).ToList();", "SFEF101", "Reverse can't be translated")]
    [InlineData("context.Accounts.Select(a => a.Contacts.Concat(a.Contacts).ToList()).ToList();", "SFEF101", "SOQL has no UNION ALL. Select the children of each (...ToList()) and combine them after the query")]
    [InlineData("context.Accounts.Select(a => a.Contacts.OrderBy(c => c.LastName).TakeLast(1).ToList()).ToList();", "SFEF101", "TakeLast can't be translated")]
    [InlineData("context.Accounts.Select(a => a.Contacts.OrderBy(c => c.LastName).SkipWhile(c => c.LastName != \"x\").ToList()).ToList();", "SFEF101", "SkipWhile can't be translated")]
    [InlineData("context.Accounts.Select(a => a.Contacts.Where(c => c.LastName == c.Id).ToList()).ToList();", "SFEF102", "not with another field")]
    [InlineData("context.Accounts.Select(a => a.Contacts.Count(c => c.LastName!.Length > 2)).ToList();", "SFEF102", "string length")]
    [InlineData("context.Accounts.Select(a => a.Contacts.FirstOrDefault(c => c.AccountId!.ToLower() == \"x\")).ToList();", "SFEF102", "Salesforce matches Ids with their case")]
    [InlineData("context.Accounts.Where(a => a.Contacts.Any(c => c.LastName == c.Id)).ToList();", "SFEF102", "not with another field")]
    // In any lambda of the query's operators, and in a compiled query.
    [InlineData("context.Accounts.SelectMany(a => a.Contacts, (a, c) => a.Contacts.Count(x => x.LastName == x.Id)).ToList();", "SFEF102", "not with another field")]
    [InlineData("context.Accounts.GroupBy(a => a.Site, a => a.Contacts.Count(c => c.LastName == c.Id)).Select(g => new { g.Key, Total = g.Sum() }).ToList();", "SFEF102", "not with another field")]
    [InlineData("EF.CompileQuery((CrmContext ctx) => ctx.Accounts.Select(a => a.Contacts.Last()));", "SFEF103", "Last needs an order")]
    // The children compared with the enclosing row's fields where the provider doesn't compare them on the client.
    [InlineData("context.Accounts.Select(a => a.Contacts.Count(c => c.LastName == a.Name)).ToList();", "SFEF102", "Salesforce compares text case-insensitively")]
    // A text range (string.Compare, CompareTo) is a comparison of the text, not a computed value.
    [InlineData("context.Accounts.Select(a => a.Contacts.Count(c => string.Compare(c.LastName, a.Name) < 0)).ToList();", "SFEF102", "text ranges are evaluated there as an en_US org evaluates them")]
    [InlineData("context.Accounts.Select(a => a.Contacts.Count(c => 0 >= c.LastName!.CompareTo(a.Name))).ToList();", "SFEF102", "Salesforce compares text case-insensitively")]
    // string.Compare(...) == 0 isn't a range (the provider refuses it as a computed value), and an Id range isn't helped by the option.
    [InlineData("context.Accounts.Select(a => a.Contacts.Count(c => string.Compare(c.LastName, a.Name) == 0)).ToList();", "SFEF102", "is a computed value")]
    [InlineData("context.Accounts.Select(a => a.Contacts.Count(c => c.OwnerId!.CompareTo(a.OwnerId) > 0)).ToList();", "SFEF102", "a range of Ids isn't compared on the client")]
    [InlineData("context.Accounts.Select(a => a.Contacts.Where(c => c.Amount > a.AnnualRevenue).ToList()).ToList();", "SFEF102", "a fractional number may be a currency field")]
    [InlineData("context.Accounts.Select(a => a.Contacts.Count(c => c.CreatedDate > a.CreatedDate.AddDays(30))).ToList();", "SFEF102", "is a computed value")]
    [InlineData("context.Accounts.Where(a => a.Contacts.Any(c => c.OwnerId == a.OwnerId)).ToList();", "SFEF102", "outside a Select (in a filter or an ordering of the query's rows)")]
    [InlineData("context.Accounts.Where(a => a.Contacts.All(c => c.CreatedDate > a.CreatedDate)).ToList();", "SFEF102", "can't compare a child subquery's records with the enclosing row's fields")]
    [InlineData("context.Accounts.Select(a => a.Contacts.Select(c => c.Cases.Count(x => x.ContactId == a.OwnerId)).ToList()).ToList();", "SFEF102", "nor are a grandparent's fields compared on the client")]
    [InlineData("context.Accounts.Select(a => a.Contacts.OrderBy(c => c.Age == a.NumberOfEmployees).ToList()).ToList();", "SFEF101", "SOQL can't order the children by a value of the enclosing row")]
    [InlineData("context.Accounts.Select(a => a.Contacts.Count(c => (decimal?)c.Age > a.AnnualRevenue)).ToList();", "SFEF102", "a fractional number may be a currency field")]
    [InlineData("context.Accounts.Where(a => a.Contacts.Any(c => c.ReportsToId == a.Id && c.AccountId == a.Id)).ToList();", "SFEF102", "outside a Select")]
    // A paged count in a projection that isn't a query of the child object matched to the row, or not in a top-level query's.
    [InlineData("context.Accounts.Select(a => context.Contacts.Skip(1).Count()).ToList();", "SFEF101", "Count can't follow them")]
    [InlineData("context.Accounts.Where(a => context.Contacts.Select(c => context.Accounts.Where(x => x.Id == c.AccountId).Skip(1).Count()).Any()).ToList();", "SFEF101", "Count can't follow them")]
    public async Task Untranslatable_LINQ_on_a_child_relationship_is_flagged(string query, string id, string message)
    {
        var diagnostic = Assert.Single(await AnalyzeAsync(Query(query)));

        Assert.Equal(id, diagnostic.Id);
        Assert.Contains(message, diagnostic.GetMessage());
        Assert.False(diagnostic.Properties.ContainsKey("ClientEvaluation"));
    }

    [Theory]
    [InlineData("context.Accounts.Select(a => a.Contacts.OrderBy(c => c.LastName).Last()).ToList();")]
    [InlineData("context.Accounts.Select(a => a.Contacts.OrderByDescending(c => c.LastName).LastOrDefault(c => c.LastName != null)).ToList();")]
    [InlineData("context.Accounts.Select(a => a.Contacts.OrderBy(c => 3).ThenBy(c => c.LastName).LastOrDefault()).ToList();")]
    [InlineData("context.Accounts.Select(a => a.Contacts.OrderBy(c => c.LastName).ThenBy(c => 1).LastOrDefault()).ToList();")]
    [InlineData("context.Accounts.Select(a => a.Contacts.Select(c => c.LastName).OrderDescending().LastOrDefault()).ToList();")]
    [InlineData("context.Accounts.Select(a => a.Contacts.OrderBy(c => c.LastName).Skip(1).Take(5).ElementAtOrDefault(1)).ToList();")]
    [InlineData("context.Accounts.Select(a => new { First = a.Contacts.FirstOrDefault(), One = a.Contacts.SingleOrDefault(c => c.LastName == \"x\") }).ToList();")]
    [InlineData("context.Accounts.Select(a => a.Contacts.OrderBy(c => c.LastName).Select(c => c.Cases.OrderBy(x => x.Subject).LastOrDefault()).ToList()).ToList();")]
    [InlineData("context.Accounts.Select(a => a.Contacts.Where(c => (c.LastName == \"a\") == (c.Id == \"b\")).ToList()).ToList();")]
    [InlineData("context.Accounts.Select(a => a.Contacts.Skip(1).Count()).ToList();")]
    // A query of the child object matched to the row is the child relationship's subquery, counted on the client.
    [InlineData("context.Accounts.Select(a => context.Contacts.Where(c => c.AccountId == a.Id).Skip(1).Count()).ToList();")]
    [InlineData("context.Accounts.Select(a => new { a.Name, Any = context.Contacts.Where(c => c.AccountId == a.Id).Take(1).Any() }).ToList();")]
    // The children compared with the parent row's Ids, checkboxes, whole numbers, dates and date/times in a projection (on
    // the client), with a variable, or with their own parent's field; the parent's fields projected with the children.
    [InlineData("context.Accounts.Select(a => a.Contacts.Count(c => c.CreatedDate > a.CreatedDate)).ToList();")]
    [InlineData("context.Accounts.Select(a => new { Mine = a.Contacts.Any(c => c.OwnerId == a.OwnerId), All = a.Contacts.All(c => c.Age >= a.NumberOfEmployees && c.LastName != null) }).ToList();")]
    [InlineData("var name = \"x\"; context.Accounts.Select(a => a.Contacts.Count(c => c.LastName == name)).ToList();")]
    [InlineData("context.Accounts.Select(a => a.Contacts.Count(c => c.Account!.Name == \"x\")).ToList();")]
    [InlineData("context.Accounts.Where(a => a.Contacts.Any(c => c.Account!.Name == \"x\" && c.AccountId == a.Id)).ToList();")]
    [InlineData("context.Accounts.Select(a => a.Contacts.Select(c => new { c.LastName, a.Name }).ToList()).ToList();")]
    // A lambda around the query (a handler's parameters) isn't the query's row.
    [InlineData("Func<DateTime, CrmContext, object> handler = (since, db) => db.Accounts.Select(a => a.Contacts.Count(c => c.CreatedDate > since)).ToList();")]
    // On the client, or not a child relationship (values, a string's characters, a parent's children, an enclosing row's).
    [InlineData("context.Accounts.ToList().Select(a => a.Contacts.Last()).ToList();")]
    [InlineData("context.Accounts.AsEnumerable().Select(a => a.Contacts.Reverse<Contact>().ToList()).ToList();")]
    [InlineData("context.Accounts.Select(a => ids.Last()).ToList();")]
    [InlineData("context.Accounts.Select(a => a.Name!.Last()).ToList();")]
    [InlineData("context.Contacts.Select(c => c.Account!.Contacts.Last()).ToList();")]
    [InlineData("context.Accounts.Select(a => a.Contacts.Select(c => a.Contacts.Last()).ToList()).ToList();")]
    [InlineData("var cached = new List<Account>(); context.Accounts.Select(a => cached.Select(x => x.Contacts.Last()).ToList()).ToList();")]
    // Not entities: a [NotMapped] property, complex types.
    [InlineData("context.Accounts.Select(a => a.Recent.Last()).ToList();")]
    [InlineData("context.Accounts.Select(a => a.Phones.Last()).ToList();")]
    // Not one child in a projection (refused otherwise, ordered or not), nor ElementAt(Index) (not translated at all).
    [InlineData("context.Accounts.Where(a => a.Contacts.Last().LastName == \"x\").ToList();")]
    [InlineData("context.Accounts.Select(a => a.Contacts.ElementAtOrDefault(new Index(1, true))).ToList();")]
    public async Task Translatable_and_client_LINQ_on_a_child_relationship_is_left_alone(string query)
        => Assert.Empty(await AnalyzeAsync(Query(query)));

    [Fact]
    public async Task Child_relationships_of_contexts_not_over_Salesforce_are_not_checked()
    {
        Assert.Empty(await AnalyzeAsync(Query("other.Accounts.Select(a => a.Contacts.Last()).ToList();"), otherProvider: true));

        // The outermost query's context decides, as for the query's own operators.
        var outer = await AnalyzeAsync(Query("context.Accounts.Select(a => other.Accounts.Select(x => x.Contacts.Count(c => c.LastName == c.Id)).Sum()).ToList();"), otherProvider: true);
        Assert.Equal(["SFEF102"], outer.Select(d => d.Id));
        Assert.Empty(await AnalyzeAsync(Query("other.Accounts.Select(a => context.Accounts.Select(x => x.Contacts.Count(c => c.LastName == c.Id)).Sum()).ToList();"), otherProvider: true));
    }

    /// <summary>The code with the client evaluation fix applied to its one diagnostic, or null when it isn't offered.</summary>
    private static Task<string?> FixAsync(string code)
        => FixAsync(code, new SalesforceClientEvaluationCodeFix(), "Evaluate on the client (AsEnumerable())");

    /// <summary>The code with a fix applied to its one diagnostic, or null when it isn't offered.</summary>
    private static async Task<string?> FixAsync(string code, CodeFixProvider fix, string title)
    {
        using var workspace = new AdhocWorkspace();
        var project = workspace.AddProject("App", LanguageNames.CSharp).WithMetadataReferences(References()).WithCompilationOptions(Options);
        project = project.AddDocument("Model.cs", Model).Project;
        var document = project.AddDocument("Queries.cs", code);
        var compilation = (await document.Project.GetCompilationAsync())!;
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        var diagnostic = Assert.Single(await compilation.WithAnalyzers([new SalesforceQueryAnalyzer()]).GetAnalyzerDiagnosticsAsync());

        var actions = new List<CodeAction>();
        await fix.RegisterCodeFixesAsync(new CodeFixContext(document, diagnostic, (action, _) => actions.Add(action), CancellationToken.None));
        // Only one fix is offered (the synchronous or the async one); the other one's title counts as not offered.
        Assert.True(actions.Count <= 1);
        if (actions.Count == 0 || actions[0].Title != title)
        {
            return null;
        }

        var action = actions[0];
        var changed = Assert.Single((await action.GetOperationsAsync(CancellationToken.None)).OfType<ApplyChangesOperation>()).ChangedSolution;
        var fixedDocument = changed.GetDocument(document.Id)!;
        var fixedCompilation = (await fixedDocument.Project.GetCompilationAsync())!;
        Assert.Empty(fixedCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.Empty(await fixedCompilation.WithAnalyzers([new SalesforceQueryAnalyzer()]).GetAnalyzerDiagnosticsAsync());
        return (await fixedDocument.GetTextAsync()).ToString();
    }

    [Theory]
    [InlineData("context.Accounts.Union(context.Accounts).ToList();", "context.Accounts.AsEnumerable().Union(context.Accounts).ToList();")]
    [InlineData("context.Contacts.Concat(context.Contacts).ToList();", "context.Contacts.AsEnumerable().Concat(context.Contacts).ToList();")]
    [InlineData("context.Accounts.OrderBy(a => a.Name).SkipWhile(a => a.Name != \"x\").ToList();", "context.Accounts.OrderBy(a => a.Name).AsEnumerable().SkipWhile(a => a.Name != \"x\").ToList();")]
    [InlineData("context.Accounts.Where(a => a.AnnualRevenue > a.NumberOfEmployees).ToList();", "context.Accounts.AsEnumerable().Where(a => a.AnnualRevenue > a.NumberOfEmployees).ToList();")]
    [InlineData("context.Accounts.Where(a => a.Site != null).Count(a => a.Id.Length > 3);", "context.Accounts.Where(a => a.Site != null).AsEnumerable().Count(a => a.Id.Length > 3);")]
    [InlineData("context.Accounts.Where(a => Math.Abs(a.NumberOfEmployees) > 3).Select(a => a.Name).ToList();", "context.Accounts.AsEnumerable().Where(a => Math.Abs(a.NumberOfEmployees) > 3).Select(a => a.Name).ToList();")]
    [InlineData("var q = context.Accounts.Where(a => a.Site != null); q.Where(a => a.NumberOfEmployees * 2 > 10).Select(a => a.Name).ToList();", "var q = context.Accounts.Where(a => a.Site != null); q.AsEnumerable().Where(a => a.NumberOfEmployees * 2 > 10).Select(a => a.Name).ToList();")]
    [InlineData("foreach (var account in context.Accounts.Where(a => a.AnnualRevenue > a.NumberOfEmployees)) { }", "foreach (var account in context.Accounts.AsEnumerable().Where(a => a.AnnualRevenue > a.NumberOfEmployees)) { }")]
    public async Task Client_evaluation_is_offered_where_it_keeps_the_meaning(string query, string expected)
        => Assert.Equal(Query(expected), await FixAsync(Query(query)));

    [Fact]
    public async Task Client_evaluation_keeps_a_chain_s_lines()
    {
        var query = Query("""
            context.Accounts
                        .Where(a => a.NumberOfEmployees * 2 > 10)
                        .ToList();
            """);

        Assert.Equal(query.Replace("context.Accounts\n", "context.Accounts.AsEnumerable()\n").Replace("context.Accounts\r\n", "context.Accounts.AsEnumerable()\r\n"), await FixAsync(query));
    }

    [Theory]
    // The message suggests something else (an order, a rewrite), or nothing is mechanical.
    [InlineData("context.Accounts.Reverse().ToList();")]
    [InlineData("context.Accounts.Select(a => context.Contacts.Skip(1).Count()).ToList();")]
    [InlineData("context.Accounts.Last();")]
    // Awaited: the async fix's (AsAsyncEnumerable()), not this one.
    [InlineData("await context.Accounts.Where(a => a.NumberOfEmployees * 2 > 10).ToListAsync();")]
    [InlineData("await context.Accounts.AnyAsync(a => a.NumberOfEmployees * 2 > 10);")]
    // It would change the type a query is held as, or doesn't compile as IEnumerable.
    [InlineData("var q = context.Accounts.Where(a => a.NumberOfEmployees * 2 > 10); q.ToList();")]
    // A query again after it: AsQueryable() over the client's objects (EnumerableQuery, which ToListAsync, Include, ... refuse).
    [InlineData("context.Accounts.Where(a => a.NumberOfEmployees * 2 > 10).AsQueryable().ToList();")]
    [InlineData("context.Accounts.Union(context.Accounts).AsQueryable().Where(a => a.NumberOfEmployees > 1).ToList();")]
    // Messages that suggest a rewrite, not the client (comparing the Id itself, with || and == null).
    [InlineData("context.Accounts.Where(a => a.Id.ToLower() == \"acme\").ToList();")]
    [InlineData("context.Accounts.Where(a => (a.Name ?? a.Site) == \"x\").ToList();")]
    // Null fields: a.Site.Trim() throws on the client where SOQL reads null.
    [InlineData("context.Accounts.Where(a => a.Site!.Trim().Length > 2).ToList();")]
    [InlineData("context.Accounts.Where(a => a.NumberOfEmployees * 2 > 10).Select(a => a.Site!.Length).ToList();")]
    // Text compared or passed on: case-insensitive in SOQL, case-sensitive in .NET.
    [InlineData("context.Accounts.Where(a => a.Name == a.Site).ToList();")]
    [InlineData("context.Accounts.Where(a => a.NumberOfEmployees * 2 > 10 && a.Name == \"Acme\").ToList();")]
    [InlineData("context.Accounts.Where(a => a.NumberOfEmployees * 2 > 10 && ids.Contains(a.Id)).ToList();")]
    [InlineData("context.Accounts.Union(context.Accounts).Where(a => a.Name!.StartsWith(\"A\")).ToList();")]
    // An expression held elsewhere, whose reads can't be checked.
    [InlineData("System.Linq.Expressions.Expression<Func<Account, bool>> big = a => a.NumberOfEmployees > 10; context.Accounts.Union(context.Accounts).Where(big).ToList();")]
    [InlineData("IQueryable<Account> q = context.Accounts.Concat(context.Accounts);")]
    // Navigations (not loaded on the client), and queries inside another query's lambda.
    [InlineData("context.Accounts.Where(a => a.NumberOfEmployees * 2 > 10).Select(a => a.Contacts.Count).ToList();")]
    [InlineData("context.Accounts.Where(a => a.NumberOfEmployees * 2 > 10 && a.Contacts.Count > 0).ToList();")]
    [InlineData("context.Accounts.Union(context.Accounts).Select(a => new { a.Id, a.Contacts }).ToList();")]
    [InlineData("context.Contacts.Where(c => context.Accounts.Where(a => a.NumberOfEmployees * 2 > 10).Any()).ToList();")]
    public async Task Client_evaluation_is_not_offered_where_it_would_change_the_meaning(string query)
        => Assert.Null(await FixAsync(Query(query)));

    [Theory]
    [InlineData("context.Accounts.Where(a => a.NumberOfEmployees * 2 > 10).ToList();", true)]
    [InlineData("context.Accounts.Where(a => a.Name == a.Site).ToList();", true)]
    [InlineData("context.Accounts.Where(a => a.Name!.Trim() == \"x\").ToList();", true)]
    [InlineData("context.Accounts.Union(context.Accounts).ToList();", true)]
    [InlineData("context.Accounts.Where(a => a.Id.ToLower() == \"acme\").ToList();", false)]
    [InlineData("context.Accounts.Where(a => a.Id.EndsWith(\"AAA\")).ToList();", true)]
    [InlineData("context.Accounts.Where(a => (a.Name ?? a.Site) == \"x\").ToList();", false)]
    [InlineData("await context.Accounts.AnyAsync(a => a.Name == a.Site);", true)]
    [InlineData("await context.Accounts.AnyAsync(a => a.Id.ToLower() == \"acme\");", false)]
    [InlineData("context.Accounts.Reverse().ToList();", false)]
    [InlineData("context.Accounts.Last();", false)]
    public async Task Only_messages_that_suggest_the_client_offer_client_evaluation(string query, bool offered)
    {
        var diagnostic = Assert.Single(await AnalyzeAsync(Query(query)));

        // The key the code fix reads (shared with it as SalesforceDiagnosticProperties.ClientEvaluation).
        Assert.Equal(offered, diagnostic.Properties.ContainsKey("ClientEvaluation"));
    }

    /// <summary>The code with the async client evaluation fix applied to its one diagnostic, or null when it isn't offered.</summary>
    private static Task<string?> FixAsyncAsync(string code)
        => FixAsync(code, new SalesforceClientEvaluationCodeFix(), "Evaluate on the client (AsAsyncEnumerable())");

    private const string Token = "System.Threading.CancellationToken token = default;";

    [Theory]
    [InlineData("await context.Accounts.Where(a => a.NumberOfEmployees * 2 > 10).ToListAsync();",
        "await context.Accounts.AsAsyncEnumerable().Where(a => a.NumberOfEmployees * 2 > 10).ToListAsync();")]
    [InlineData(Token + " var list = await context.Accounts.Where(a => a.Site != null).Where(a => a.AnnualRevenue > a.NumberOfEmployees).Select(a => a.Id).ToListAsync(token);",
        Token + " var list = await context.Accounts.Where(a => a.Site != null).AsAsyncEnumerable().Where(a => a.AnnualRevenue > a.NumberOfEmployees).Select(a => a.Id).ToListAsync(token);")]
    [InlineData("await context.Accounts.AnyAsync(a => a.NumberOfEmployees * 2 > 10);", "await context.Accounts.AsAsyncEnumerable().AnyAsync(a => a.NumberOfEmployees * 2 > 10);")]
    [InlineData(Token + " await context.Accounts.CountAsync(a => Math.Abs(a.NumberOfEmployees) > 3, token);",
        Token + " await context.Accounts.AsAsyncEnumerable().CountAsync(a => Math.Abs(a.NumberOfEmployees) > 3, token);")]
    [InlineData("var first = await context.Accounts.OrderBy(a => a.Name).Where(a => a.NumberOfEmployees % 2 == 0).FirstOrDefaultAsync();",
        "var first = await context.Accounts.OrderBy(a => a.Name).AsAsyncEnumerable().Where(a => a.NumberOfEmployees % 2 == 0).FirstOrDefaultAsync();")]
    [InlineData("await context.Accounts.Where(a => a.NumberOfEmployees * 2 > 10).ToListAsync().ConfigureAwait(false);",
        "await context.Accounts.AsAsyncEnumerable().Where(a => a.NumberOfEmployees * 2 > 10).ToListAsync().ConfigureAwait(false);")]
    [InlineData("await foreach (var account in context.Accounts.Where(a => a.AnnualRevenue > a.NumberOfEmployees).AsAsyncEnumerable()) { }",
        "await foreach (var account in context.Accounts.AsAsyncEnumerable().Where(a => a.AnnualRevenue > a.NumberOfEmployees)) { }")]
    // Aggregates of a selector: a Select, then the aggregate (AsyncEnumerable has no selector overloads); tokens AsyncEnumerable takes after a comparer, named.
    [InlineData(Token + " await context.Accounts.Where(a => a.NumberOfEmployees * 2 > 10).SumAsync(a => a.NumberOfEmployees, token);",
        Token + " await context.Accounts.AsAsyncEnumerable().Where(a => a.NumberOfEmployees * 2 > 10).Select(a => a.NumberOfEmployees).SumAsync(token);")]
    [InlineData(Token + " await context.Accounts.Where(a => a.NumberOfEmployees * 2 > 10).MaxAsync(a => a.AnnualRevenue, token);",
        Token + " await context.Accounts.AsAsyncEnumerable().Where(a => a.NumberOfEmployees * 2 > 10).Select(a => a.AnnualRevenue).MaxAsync(cancellationToken: token);")]
    [InlineData(Token + " await context.Accounts.Where(a => a.NumberOfEmployees * 2 > 10).Select(a => a.NumberOfEmployees).ContainsAsync(3, token);",
        Token + " await context.Accounts.AsAsyncEnumerable().Where(a => a.NumberOfEmployees * 2 > 10).Select(a => a.NumberOfEmployees).ContainsAsync(3, cancellationToken: token);")]
    [InlineData(Token + " await context.Accounts.Where(a => a.NumberOfEmployees * 2 > 10).ToDictionaryAsync(a => a.Id, token);",
        Token + " await context.Accounts.AsAsyncEnumerable().Where(a => a.NumberOfEmployees * 2 > 10).ToDictionaryAsync(a => a.Id, cancellationToken: token);")]
    public async Task Async_client_evaluation_is_offered_where_it_keeps_the_meaning(string query, string expected)
        => Assert.Equal(Query(expected), await FixAsyncAsync(Query(query)));

    [Theory]
    // Not awaited: Task<T> would become ValueTask<T>.
    [InlineData("var pending = context.Accounts.Where(a => a.NumberOfEmployees * 2 > 10).ToListAsync(); await pending;")]
    // Blocked on, not awaited: GetResult() of a ValueTask that hasn't completed isn't allowed.
    [InlineData("context.Accounts.Where(a => a.NumberOfEmployees * 2 > 10).ToListAsync().GetAwaiter().GetResult();")]
    [InlineData("context.Accounts.Where(a => a.NumberOfEmployees * 2 > 10).ToListAsync().ConfigureAwait(false).GetAwaiter().GetResult();")]
    // Another query as an operand: an IQueryable, not an IAsyncEnumerable.
    [InlineData("await context.Accounts.Union(context.Accounts).ToArrayAsync();")]
    // Terminals AsyncEnumerable has no counterpart for, or that aren't run by the query.
    [InlineData("await context.Accounts.Where(a => a.NumberOfEmployees * 2 > 10).ForEachAsync(a => { });")]
    [InlineData("await context.Accounts.Where(a => a.NumberOfEmployees * 2 > 10).LoadAsync();")]
    [InlineData("await context.Accounts.Where(a => a.NumberOfEmployees * 2 > 10).ExecuteDeleteAsync();")]
    // What the sync fix refuses: text compared, null fields, navigations, another query's lambda.
    [InlineData("await context.Accounts.AnyAsync(a => a.Name == a.Site);")]
    [InlineData("await context.Accounts.Where(a => a.Site!.Trim().Length > 2).ToListAsync();")]
    [InlineData("await context.Accounts.Where(a => a.NumberOfEmployees * 2 > 10).Select(a => a.Contacts.Count).ToListAsync();")]
    [InlineData("await context.Contacts.Where(c => context.Accounts.Where(a => a.NumberOfEmployees * 2 > 10).Any()).ToListAsync();")]
    public async Task Async_client_evaluation_is_not_offered_where_it_would_change_the_meaning(string query)
        => Assert.Null(await FixAsyncAsync(Query(query)));

    private static Task<string?> ReorderAsync(string code)
        => FixAsync(code, new SalesforceReverseOrderingCodeFix(), "Order the other way instead of Reverse()");

    [Theory]
    [InlineData("context.Accounts.OrderBy(a => a.Name).Reverse().ToList();", "context.Accounts.OrderByDescending(a => a.Name).ToList();")]
    [InlineData("context.Accounts.Where(a => a.Site != null).OrderByDescending(a => a.Name).ThenBy(a => a.Site).ThenByDescending(a => a.Id).Reverse().ToList();",
        "context.Accounts.Where(a => a.Site != null).OrderBy(a => a.Name).ThenByDescending(a => a.Site).ThenBy(a => a.Id).ToList();")]
    [InlineData("context.Accounts.OrderBy(a => a.Name, StringComparer.Ordinal).Reverse().First();", "context.Accounts.OrderByDescending(a => a.Name, StringComparer.Ordinal).First();")]
    [InlineData("context.Accounts.Select(a => a.Name).Order().Reverse().ToList();", "context.Accounts.Select(a => a.Name).OrderDescending().ToList();")]
    [InlineData("IQueryable<Account> q = context.Accounts.OrderBy(a => a.Name).Reverse();", "IQueryable<Account> q = context.Accounts.OrderByDescending(a => a.Name);")]
    [InlineData("await context.Accounts.OrderBy(a => a.NumberOfEmployees).Reverse().Take(5).ToListAsync();", "await context.Accounts.OrderByDescending(a => a.NumberOfEmployees).Take(5).ToListAsync();")]
    [InlineData("foreach (var a in context.Accounts.OrderBy(a => a.Name).Reverse()) { }", "foreach (var a in context.Accounts.OrderByDescending(a => a.Name)) { }")]
    [InlineData("context.Contacts.Where(c => context.Accounts.OrderBy(a => a.Name).Reverse().Any(a => a.Site != null)).ToList();",
        "context.Contacts.Where(c => context.Accounts.OrderByDescending(a => a.Name).Any(a => a.Site != null)).ToList();")]
    [InlineData("context.Accounts.Select(a => a.Contacts.OrderBy(c => c.LastName).ThenBy(c => c.Id).Reverse().ToList()).ToList();",
        "context.Accounts.Select(a => a.Contacts.OrderByDescending(c => c.LastName).ThenByDescending(c => c.Id).ToList()).ToList();")]
    public async Task Reverse_after_an_ordering_orders_the_other_way(string query, string expected)
        => Assert.Equal(Query(expected), await ReorderAsync(Query(query)));

    [Fact]
    public async Task Reverse_keeps_a_chain_s_lines()
    {
        var query = Query("""
            context.Accounts
                        .OrderBy(a => a.Name)
                        .ThenBy(a => a.Site)
                        .Reverse()
                        .ToList();
            """);
        var expected = Query("""
            context.Accounts
                        .OrderByDescending(a => a.Name)
                        .ThenByDescending(a => a.Site)
                        .ToList();
            """);

        Assert.Equal(expected, await ReorderAsync(query));
    }

    [Theory]
    // Not right after the orderings: rows between them (a page, a filter) or none at all.
    [InlineData("context.Accounts.Reverse().ToList();")]
    [InlineData("context.Accounts.OrderBy(a => a.Name).Take(5).Reverse().ToList();")]
    [InlineData("context.Accounts.OrderBy(a => a.Name).Where(a => a.Site != null).Reverse().ToList();")]
    [InlineData("context.Accounts.OrderBy(a => a.Name).Select(a => a.Site).Reverse().ToList();")]
    // The type the query is held as would change.
    [InlineData("var q = context.Accounts.OrderBy(a => a.Name).Reverse(); q = q.Where(a => a.Site != null);")]
    public async Task Reverse_is_not_reordered_where_it_would_change_the_meaning_or_the_type(string query)
        => Assert.Null(await ReorderAsync(Query(query)));
}
