using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Sussman.EntityFrameworkCore.Salesforce.Generators;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>The analyzer flagging LINQ SOQL can't express, on Salesforce contexts' queries only.</summary>
public class SalesforceQueryAnalyzerTests
{
    private const string Model = """
        using System;
        using System.Collections.Generic;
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
            public List<Contact> Contacts { get; set; } = new();
        }

        public class Contact
        {
            public string Id { get; set; } = null!;
            public string? LastName { get; set; }
            public string? AccountId { get; set; }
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

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string code, bool otherProvider = false)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(path => Path.GetFileName(path) is var name
                           && (name.StartsWith("System.", StringComparison.Ordinal) || name is "mscorlib.dll" or "netstandard.dll"
                               || name.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal)
                               && (otherProvider || !name.StartsWith("Microsoft.EntityFrameworkCore.InMemory", StringComparison.Ordinal))
                               || name.StartsWith("Sussman.", StringComparison.Ordinal)
                               || name.StartsWith("Microsoft.Extensions.", StringComparison.Ordinal)))
            .Select(path => MetadataReference.CreateFromFile(path))
            .Append(MetadataReference.CreateFromFile(typeof(DbContext).Assembly.Location))
            .Append(MetadataReference.CreateFromFile(typeof(SalesforceDbContextOptionsExtensions).Assembly.Location))
            .ToList();
        if (otherProvider)
        {
            references.Add(MetadataReference.CreateFromFile(typeof(InMemoryDbContextOptionsExtensions).Assembly.Location));
        }

        var compilation = CSharpCompilation.Create("App", [CSharpSyntaxTree.ParseText(Model), CSharpSyntaxTree.ParseText(code)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors));
        return await compilation.WithAnalyzers([new SalesforceQueryAnalyzer()]).GetAnalyzerDiagnosticsAsync();
    }

    private static string Query(string body) => $$"""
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
        }
        """;

    [Theory]
    [InlineData("context.Accounts.Union(context.Accounts).ToList();", "SFEF101", "Union can't be translated to SOQL")]
    [InlineData("context.Contacts.Concat(context.Contacts).ToList();", "SFEF101", "SOQL has no UNION ALL")]
    [InlineData("context.Accounts.Reverse().ToList();", "SFEF101", "Reverse")]
    [InlineData("context.Accounts.OrderBy(a => a.Name).SkipWhile(a => a.Name != \"x\").ToList();", "SFEF101", "SkipWhile")]
    [InlineData("context.Accounts.GroupBy(a => a.Site).ToList();", "SFEF101", "can't return groups")]
    [InlineData("context.Accounts.Last();", "SFEF103", "Last needs an order")]
    [InlineData("await context.Accounts.Where(a => a.Site == \"x\").LastOrDefaultAsync();", "SFEF103", "LastOrDefaultAsync needs an order")]
    [InlineData("context.Accounts.Where(a => a.Name == a.Site).ToList();", "SFEF102", "not with another field")]
    [InlineData("context.Accounts.Where(a => a.NumberOfEmployees * 2 > 10).ToList();", "SFEF102", "arithmetic")]
    [InlineData("context.Accounts.Count(a => a.Name!.Length > 3);", "SFEF102", "string length")]
    [InlineData("context.Accounts.Where(a => a.Name!.Trim() == \"x\").ToList();", "SFEF102", "string.Trim()")]
    [InlineData("context.Accounts.Where(a => a.Name!.ToLower() == \"acme\").ToList();", "SFEF102", "case-insensitively already")]
    [InlineData("context.Accounts.Where(a => Math.Abs(a.NumberOfEmployees) > 3).ToList();", "SFEF102", "math functions")]
    [InlineData("await context.Accounts.AnyAsync(a => (a.Site == null ? a.Name : a.Site) == \"x\");", "SFEF102", "conditional")]
    [InlineData("context.Set<Account>().Where(a => a.Name == a.Site).ToList();", "SFEF102", "another field")]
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
    [InlineData("context.Accounts.GroupBy(a => a.Site).Select(g => new { g.Key, Count = g.Count() }).ToList();")]
    [InlineData("context.Accounts.Where(a => a.Contacts.Any(c => c.LastName == \"Doe\")).ToList();")]
    [InlineData("context.Accounts.Where(a => (a.Name ?? \"none\") == \"x\").ToList();")]
    [InlineData("context.Accounts.Where(a => a.AnnualRevenue > 1000 * 2).ToList();")]
    [InlineData("context.Accounts.AsEnumerable().Reverse().ToList();")]
    [InlineData("context.Accounts.ToList().Where(a => a.Name == a.Site).ToList();")]
    public async Task Translatable_and_client_LINQ_is_left_alone(string query)
        => Assert.Empty(await AnalyzeAsync(Query(query)));

    [Fact]
    public async Task With_another_provider_only_contexts_configured_for_Salesforce_are_checked()
    {
        // OtherContext isn't configured here: with an in-memory (or SQL Server, ...) provider referenced, it could be theirs.
        var diagnostics = await AnalyzeAsync(Query("""
            context.Accounts.Reverse().ToList();
            other.Accounts.Reverse().ToList();
            """), otherProvider: true);

        Assert.Equal(["SFEF101"], diagnostics.Select(d => d.Id));

        // Registered for Salesforce in the project (AddDbContext<T>(o => o.UseSalesforce())): checked too.
        var registered = await AnalyzeAsync(Query("""
            other.Accounts.Reverse().ToList();
            new ServiceCollection().AddDbContext<OtherContext>(o => o.UseSalesforce());
            """), otherProvider: true);
        Assert.Equal(["SFEF101"], registered.Select(d => d.Id));
        Assert.Contains("context.Accounts.Reverse()", diagnostics[0].Location.SourceTree!.ToString().Substring(diagnostics[0].Location.SourceSpan.Start - 17, 30));
    }
}
