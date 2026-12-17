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
        await using var context = new DifferentialContext(new DbContextOptionsBuilder<DifferentialContext>()
            .UseSalesforceInMemory(org)
            .EnableSensitiveDataLogging()
            .LogTo(m => soql.Add(DifferentialHarness.Soql(m, marker)), [SalesforceEventId.ExecutedQuery], LogLevel.Debug, DbContextLoggerOptions.None)
            .Options);

        var results = DifferentialHarness.Run(context, marker, soql);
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
    }
}
