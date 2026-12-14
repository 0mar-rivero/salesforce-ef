using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.EntityFrameworkCore.Salesforce.Generators;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>The source generator for [SalesforcePolymorphic] partial structs.</summary>
public partial class SalesforcePolymorphicGeneratorTests
{
    private static (string? Source, ImmutableArray<Diagnostic> Diagnostics, ImmutableArray<Diagnostic> CompileErrors) Run(
        string code, LanguageVersion languageVersion = LanguageVersion.Preview)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Append(typeof(SalesforcePolymorphicAttribute).Assembly.Location)
            .Distinct()
            .Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create("Generated",
            [CSharpSyntaxTree.ParseText(code, new CSharpParseOptions(languageVersion))],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        var driver = CSharpGeneratorDriver.Create(new PolymorphicGenerator())
            .WithUpdatedParseOptions(new CSharpParseOptions(languageVersion))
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
            using Sussman.EntityFrameworkCore.Salesforce;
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
            using Sussman.EntityFrameworkCore.Salesforce;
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
            using Sussman.EntityFrameworkCore.Salesforce;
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

    [Fact]
    public void Record_structs_and_keyword_names_are_generated()
    {
        var (source, diagnostics, errors) = Run("""
            using Sussman.EntityFrameworkCore.Salesforce;
            public static partial class @class
            {
                [SalesforcePolymorphic(typeof(Account), typeof(Opportunity))]
                public readonly partial record struct @event;
            }
            """ + Entities);

        Assert.Empty(diagnostics);
        Assert.Empty(errors);
        Assert.Contains("partial class @class", source);
        Assert.Contains("readonly partial record struct @event", source);
        Assert.Contains("public @event(global::Account value) => Value = value;", source);
    }

    [Fact]
    public void A_user_declared_get_only_Value_is_assigned_by_the_generated_constructors()
    {
        var (source, diagnostics, errors) = Run("""
            using Sussman.EntityFrameworkCore.Salesforce;
            [SalesforcePolymorphic(typeof(Account))]
            public partial struct What { public object? Value { get; } }
            """ + Entities);

        Assert.Empty(diagnostics);
        Assert.Empty(errors);
        Assert.Contains("public What(global::Account value) => Value = value;", source);
    }

    [Theory]
    [InlineData(LanguageVersion.Preview, true)]
    [InlineData(LanguageVersion.CSharp14, false)]
    public void Union_is_added_only_where_the_language_has_unions(LanguageVersion version, bool union)
    {
        var (source, _, errors) = Run("""
            using Sussman.EntityFrameworkCore.Salesforce;
            [SalesforcePolymorphic(typeof(Account))]
            public partial struct What;
            """ + Entities, version);

        Assert.Empty(errors);
#if NET11_0_OR_GREATER
        Assert.Equal(union, source!.Contains("Union]"));
#else
        Assert.DoesNotContain("Union]", source);
        _ = union;
#endif
    }

    [Fact]
    public void Union_is_not_added_when_other_one_argument_constructors_would_become_cases()
    {
        var (source, _, errors) = Run("""
            using Sussman.EntityFrameworkCore.Salesforce;
            [SalesforcePolymorphic(typeof(Account))]
            public partial struct What { public What(string id) { Value = null; } }
            """ + Entities);

        Assert.Empty(errors);
        Assert.DoesNotContain("Union]", source);
    }

    [Theory]
    [InlineData("[SalesforcePolymorphic(typeof(Account))] public struct What;", "SFEF001", "a public constructor taking Account")]
    [InlineData("public class Outer { [SalesforcePolymorphic(typeof(Account))] public partial struct What; }", "SFEF001", "Value")]
    [InlineData("[SalesforcePolymorphic(typeof(Account))] public struct What { private readonly object? Value; private What(Account a) { Value = a; } }", "SFEF001", "a public Value property, a public constructor taking Account")]
    [InlineData("[SalesforcePolymorphic(typeof(int))] public partial struct What;", "SFEF002", "'int'")]
    [InlineData("[SalesforcePolymorphic(typeof(object))] public partial struct What;", "SFEF002", "'object'")]
    [InlineData("[SalesforcePolymorphic(typeof(Helpers))] public partial struct What;", "SFEF002", "'Helpers'")]
    [InlineData("[SalesforcePolymorphic(typeof(Base))] public partial struct What;", "SFEF002", "'Base'")]
    [InlineData("[SalesforcePolymorphic(typeof(Account), typeof(Account))] public partial struct What;", "SFEF002", "'Account'")]
    [InlineData("[SalesforcePolymorphic(typeof(Account))] public partial struct What<T>;", "SFEF003", "'What'")]
    [InlineData("public partial class Repo<T> { [SalesforcePolymorphic(typeof(Account))] public partial struct What; }", "SFEF003", "('Repo')")]
    [InlineData("[SalesforcePolymorphic] public partial struct What;", "SFEF004", "'What' lists no types")]
    [InlineData("[SalesforcePolymorphic(typeof(Account))] public partial struct What { private readonly object? _v; public object? Value => _v; }", "SFEF005", "'What'")]
    public void Mistakes_are_reported(string declaration, string id, string message)
    {
        var (source, diagnostics, _) = Run("using Sussman.EntityFrameworkCore.Salesforce;\n" + declaration + "\n" + Entities
            + "\npublic static class Helpers { }\npublic abstract class Base { }");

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
