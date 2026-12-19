using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Sussman.EntityFrameworkCore.Salesforce.Diagnostics;
using Sussman.EntityFrameworkCore.Salesforce.Testing;
using Sussman.EntityFrameworkCore.Salesforce.Tests.Live.Differential;
#if !NET11_0_OR_GREATER
using Xunit.Abstractions; // xunit v3 (EF Core 11) has ITestOutputHelper in Xunit
#endif

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>
/// The live differential catalogue (<see cref="DifferentialCatalogue"/>) against the in-memory org, which evaluates SOQL
/// with the semantics the provider documents: checks the harness and the catalogue without an org, and that the
/// in-memory org answers the queries as LINQ does.
/// </summary>
public class DifferentialInMemoryTests(ITestOutputHelper output)
{
    [Fact]
    public async Task The_differential_catalogue_matches_LINQ_against_the_in_memory_org()
    {
        var org = new InMemorySalesforceOrg();
        var marker = DifferentialData.NewMarker();
        await DifferentialData.SeedAsync(marker, (objectName, rows) => Task.FromResult<IReadOnlyList<string>>(rows.Select(r =>
        {
            if (objectName == "Opportunity")
            {
                // What Salesforce derives from the stage.
                r["IsClosed"] = ((string)r["StageName"]!).StartsWith("Closed");
                r["IsWon"] = (string)r["StageName"]! == "Closed Won";
            }

            return org.Add(objectName, r);
        }).ToList()));

        var soql = new List<string>();
        DifferentialContext Context(bool compareTextOnClient) => new(new DbContextOptionsBuilder<DifferentialContext>()
            .UseSalesforceInMemory(org, o => o.CompareTextOnClient(compareTextOnClient))
            .EnableSensitiveDataLogging()
            .LogTo(m => soql.Add(DifferentialHarness.Soql(m, marker)), [SalesforceEventId.ExecutedQuery], LogLevel.Debug, DbContextLoggerOptions.None)
            .Options);
        await using var context = Context(false);
        await using var textOnClient = Context(true);

        var results = DifferentialHarness.Run(context, textOnClient, marker, soql);
        var report = DifferentialRunner.Report(results, TimeSpan.Zero);
        output.WriteLine(report);
        Assert.False(results.Any(r => r.Failed), report);
    }

    [Fact]
    public void LINQ_to_objects_with_Salesforce_semantics_ignores_case_and_propagates_nulls()
    {
        var contacts = new SalesforceSemanticsQueryable<DiffContact>(
        [
            new() { LastName = "b", Title = "Abe" },
            new() { LastName = "a", Title = null, ReportsTo = new DiffContact { Title = "x" } },
            new() { LastName = "c", Title = "abe" }
        ]);

        Assert.Equal(["b", "c"], contacts.Where(c => c.Title == "ABE").Select(c => c.LastName).ToList());
        Assert.Equal(["a"], contacts.Where(c => !c.Title!.StartsWith("a")).Select(c => c.LastName).ToList());
        Assert.Equal(["a", "b", "c"], contacts.OrderBy(c => c.Title).ThenBy(c => c.LastName).Select(c => c.LastName).ToList());
        Assert.Equal([null, "x", null], contacts.Select(c => c.ReportsTo!.Title).ToList());
        Assert.Equal([1, 2], contacts.GroupBy(c => c.Title).Select(g => g.Count()).Order().ToList());
        Assert.Equal(["b", "c"], contacts.Where(c => EF.Functions.Like(c.Title, "_b%")).Select(c => c.LastName).ToList());
        Assert.Equal(["a"], contacts.Where(c => string.Compare(c.Title, "ABE") < 0).Select(c => c.LastName).ToList());

        // Comparisons that state their own case sensitivity keep it; = and LIKE ignore case as Salesforce does (full case
        // mapping, _ one character of the uppercased text), GroupBy the case of ASCII letters only.
        Assert.Equal(["c"], contacts.Where(c => c.Title != null && c.Title.StartsWith("a", StringComparison.Ordinal)).Select(c => c.LastName).ToList());
        Assert.Equal(["b", "c"], contacts.Where(c => c.Title != null && c.Title.StartsWith("A", StringComparison.OrdinalIgnoreCase)).Select(c => c.LastName).ToList());
        Assert.Equal(["b"], contacts.Where(c => string.Equals(c.Title, "Abe", StringComparison.Ordinal)).Select(c => c.LastName).ToList());
        Assert.True(SalesforceText.Like("Zoë o'Brien", "ZOË O'B%"));
        Assert.False(SalesforceText.Like("Zoe", "ZOË"));
        Assert.True(SalesforceText.Like("Straße", "STRA__E"));
        Assert.False(SalesforceText.Like("Straße", "stra_e"));
        Assert.True(SalesforceText.Equal("Straße", "strasse"));
        Assert.True(SalesforceText.StartsWith("ﬁsh", "FI"));
        Assert.Equal([1, 1], new SalesforceSemanticsQueryable<string>(["Åb", "åb"]).GroupBy(n => n).Select(g => g.Count()).ToList());
        Assert.Equal([2], new SalesforceSemanticsQueryable<string>(["Ab", "aB"]).GroupBy(n => n).Select(g => g.Count()).ToList());
        Assert.True(new SalesforceSemanticsQueryable<string>(["Straße"]).Any(n => new[] { "STRASSE" }.Contains(n)));

        // Ids and lookups order ordinally, as SOQL orders them (seen in an org: ...cZAAR before ...cfAAB), also as a group key.
        var byAccount = new SalesforceSemanticsQueryable<DiffContact>(
        [
            new() { LastName = "f", AccountId = "001g800001R4xcfAAB" },
            new() { LastName = "z", AccountId = "001g800001R4xcZAAR" }
        ]);
        Assert.Equal(["z", "f"], byAccount.OrderBy(c => c.AccountId).Select(c => c.LastName).ToList());
        Assert.Equal(["001g800001R4xcZAAR", "001g800001R4xcfAAB"], byAccount.GroupBy(c => c.AccountId).OrderBy(g => g.Count()).ThenBy(g => g.Key).Select(g => g.Key).ToList());
        Assert.Equal(["f", "z"], byAccount.OrderBy(c => c.LastName).Select(c => c.LastName).ToList());
    }

    [Fact]
    public void Exceptions_match_only_when_both_sides_throw_the_same_one_and_only_translation_failures_are_refusals()
    {
        var provider = new DiffSource(null!, null!, null!, "provider");
        var memory = new DiffSource(null!, null!, null!, "memory");
        DiffOutcome Outcome(Func<DiffSource, object?> query, string? refused = null)
            => DifferentialRunner.Run(new DiffCase("case", query) { Refused = refused }, provider, memory, []).Outcome;
        Exception Throw(DiffSource s, Exception onProvider, Exception inMemory) => s == provider ? onProvider : inMemory;

        Assert.Equal(DiffOutcome.Pass, Outcome(s => throw Throw(s, new InvalidOperationException("no rows"), new InvalidOperationException("none"))));
        Assert.Equal(DiffOutcome.Error, Outcome(s => throw Throw(s, new ArgumentException("x"), new InvalidOperationException("none"))));
        Assert.Equal(DiffOutcome.Error, Outcome(s => s == provider ? throw new NotSupportedException("x") : 1));
        Assert.Equal(DiffOutcome.Error, Outcome(s => s == provider ? throw new NotSupportedException("x") : 1, refused: "documented"));
        Assert.Equal(DiffOutcome.Mismatch, Outcome(s => s == provider ? 1 : throw new InvalidOperationException("none")));
        Assert.Equal(DiffOutcome.RefusedAsDocumented,
            Outcome(s => s == provider ? throw new InvalidOperationException("The LINQ expression 'x' could not be translated.") : 1, refused: "documented"));
        Assert.Equal(DiffOutcome.TranslatesThoughDocumentedRefused, Outcome(_ => 1, refused: "documented"));
    }

    [Fact]
    public void Unordered_results_compared_ignoring_case_sort_ignoring_case()
        => Assert.Equal(
            DifferentialRunner.Format(new[] { "Sales", "ops" }, sort: true, marker: "~", ignoreCase: true),
            DifferentialRunner.Format(new[] { "Ops", "Sales" }, sort: true, marker: "~", ignoreCase: true),
            StringComparer.OrdinalIgnoreCase);
}
