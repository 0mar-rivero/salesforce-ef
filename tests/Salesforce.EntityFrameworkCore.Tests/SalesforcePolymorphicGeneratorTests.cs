using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Salesforce.EntityFrameworkCore.Generators;
using Salesforce.Rest;

namespace Salesforce.EntityFrameworkCore.Tests;

/// <summary>The source generator for [SalesforcePolymorphic] partial structs.</summary>
public partial class SalesforcePolymorphicGeneratorTests
{
    private static (string? Source, ImmutableArray<Diagnostic> Diagnostics, ImmutableArray<Diagnostic> CompileErrors) Run(string code)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Append(typeof(SalesforcePolymorphicAttribute).Assembly.Location)
            .Distinct()
            .Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create("Generated",
            [CSharpSyntaxTree.ParseText(code, new CSharpParseOptions(LanguageVersion.Preview))],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        var driver = CSharpGeneratorDriver.Create(new PolymorphicGenerator())
            .WithUpdatedParseOptions(new CSharpParseOptions(LanguageVersion.Preview))
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        var result = driver.GetRunResult().Results.Single();
        return (result.GeneratedSources.SingleOrDefault().SourceText?.ToString(), diagnostics,
            output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToImmutableArray());
    }

    private const string Entities = """
        public class Account { public string Id { get; set; } = null!; }
        public class Opportunity { public string Id { get; set; } = null!; }
        """;

    [Fact]
    public void A_partial_struct_gets_its_members()
    {
        var (source, diagnostics, errors) = Run("""
            using Salesforce.EntityFrameworkCore;
            namespace Crm;
            [SalesforcePolymorphic(typeof(Account), typeof(Opportunity))]
            public readonly partial struct TaskWhat;
            """ + Entities + """
            public static class Use
            {
                public static object? Assign(Account a, Opportunity o) { TaskWhat w = a; w = o; return w.Value; }
            }
            """);

        Assert.Empty(diagnostics);
        Assert.Empty(errors);
        Assert.Contains("namespace Crm;", source);
        Assert.Contains("readonly partial struct TaskWhat", source);
        Assert.Contains("public object? Value { get; }", source);
        Assert.Contains("public TaskWhat(global::Crm.Account value) => Value = value;", source);
        Assert.Contains("public static implicit operator TaskWhat(global::Crm.Opportunity value) => new(value);", source);
#if NET11_0_OR_GREATER
        Assert.Contains("[global::System.Runtime.CompilerServices.Union]", source);
#else
        Assert.DoesNotContain("Union", source);
#endif
    }

    [Fact]
    public void Members_the_struct_declares_are_kept_and_nested_structs_work()
    {
        var (source, diagnostics, errors) = Run("""
            using Salesforce.EntityFrameworkCore;
            public static partial class Models
            {
                [SalesforcePolymorphic(typeof(Account), typeof(Opportunity))]
                public partial struct TaskWhat
                {
                    public TaskWhat(Account value) { Value = value; }
                    public object? Value { get; }
                }
            }
            """ + Entities);

        Assert.Empty(diagnostics);
        Assert.Empty(errors);
        Assert.Contains("partial class Models", source);
        Assert.DoesNotContain("public TaskWhat(global::Account value)", source);
        Assert.DoesNotContain("object? Value", source);
        Assert.Contains("public TaskWhat(global::Opportunity value) => Value = value;", source);
        Assert.Contains("public static implicit operator TaskWhat(global::Account value) => new(value);", source);
    }

    [Fact]
    public void Complete_hand_written_structs_need_not_be_partial()
    {
        var (source, diagnostics, errors) = Run("""
            using Salesforce.EntityFrameworkCore;
            [SalesforcePolymorphic(typeof(Account))]
            public readonly struct What
            {
                public object? Value { get; }
                public What(Account value) => Value = value;
            }
            """ + Entities);

        Assert.Null(source);
        Assert.Empty(diagnostics);
        Assert.Empty(errors);
    }

    [Theory]
    [InlineData("[SalesforcePolymorphic(typeof(Account))] public struct What;", "SFEF001", "a constructor taking Account")]
    [InlineData("public class Outer { [SalesforcePolymorphic(typeof(Account))] public partial struct What; }", "SFEF001", "Value")]
    [InlineData("[SalesforcePolymorphic(typeof(int))] public partial struct What;", "SFEF002", "'int'")]
    [InlineData("[SalesforcePolymorphic(typeof(Account), typeof(Account))] public partial struct What;", "SFEF002", "'Account'")]
    [InlineData("[SalesforcePolymorphic(typeof(Account))] public partial struct What<T>;", "SFEF003", "'What'")]
    public void Mistakes_are_reported(string declaration, string id, string message)
    {
        var (source, diagnostics, _) = Run("using Salesforce.EntityFrameworkCore;\n" + declaration + "\n" + Entities);

        Assert.Null(source);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(id, diagnostic.Id);
        Assert.Contains(message, diagnostic.GetMessage());
    }

    [Fact]
    public async Task Generated_structs_drive_polymorphic_queries()
    {
        var client = Substitute.For<ISalesforceClient>();
        var soql = new List<string>();
        client.ExecuteSoqlAsync(Arg.Do<string>(soql.Add), Arg.Any<CancellationToken>()).Returns(JsonSerializer.Deserialize<SalesforceQueryResult>("""
            {"totalSize":1,"done":true,"records":[{"Id":"00T1","WhatId":"006A","What":{"attributes":{"type":"Opportunity"},"Id":"006A","Name":"Big"}}]}
            """)!);
        await using var context = new GeneratedContext(new DbContextOptionsBuilder<GeneratedContext>().UseSalesforce(client).Options);

        var task = (await context.Tasks.Include(t => t.What).ToListAsync()).Single();

        Assert.Contains("TYPEOF What WHEN Account THEN Id, Name WHEN Opportunity THEN Id, Name END", soql.Single());
        Assert.Equal("Big", Assert.IsType<Deal>(task.What.Value).Name);

        // The generated conversions: only the allowed types are assignable.
        task.What = new Customer { Id = "001A" };
        Assert.IsType<Customer>(task.What.Value);
    }

    [SalesforcePolymorphic(typeof(Customer), typeof(Deal))]
    public readonly partial struct GeneratedWhat;

    public class Customer { public string Id { get; set; } = null!; public string? Name { get; set; } }

    public class Deal { public string Id { get; set; } = null!; public string? Name { get; set; } }

    public class GeneratedTask
    {
        public string Id { get; set; } = null!;
        public string? WhatId { get; set; }
        public GeneratedWhat What { get; set; }
    }

    private class GeneratedContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<GeneratedTask> Tasks => Set<GeneratedTask>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<GeneratedTask>().ToSalesforceObject("Task");
            modelBuilder.Entity<Customer>().ToSalesforceObject("Account");
            modelBuilder.Entity<Deal>().ToSalesforceObject("Opportunity");
        }
    }
}
