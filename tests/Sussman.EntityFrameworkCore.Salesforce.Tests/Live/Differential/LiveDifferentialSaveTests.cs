using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sussman.Salesforce;
using Sussman.Salesforce.Rest;
#if !NET11_0_OR_GREATER
using Xunit.Abstractions; // xunit v3 (EF Core 11) has ITestOutputHelper in Xunit
#endif

namespace Sussman.EntityFrameworkCore.Salesforce.Tests.Live.Differential;

/// <summary>
/// Runs <see cref="DifferentialSaveCatalogue"/> through the provider against a real org and compares the records read
/// back with the state each save intends. See docs/testing.md ("Differential tests of saves").
/// </summary>
[Trait("Category", "Live")]
public class LiveDifferentialSaveTests(ITestOutputHelper output)
{
    /// <summary>The start of every record name of these tests, which finds leftovers of crashed runs.</summary>
    public const string MarkerPrefix = LiveSettings.RecordPrefix + "dsave-";

    private static readonly (string Object, string NameField)[] Objects =
        [("Opportunity", "Name"), ("Contact", "LastName"), ("QuickText", "Name"), ("Account", "Name")];

    [LiveFact]
    public Task Saves_leave_the_org_in_the_state_they_intend() => RunAsync(DifferentialSaveCatalogue.Rest);

    /// <summary>The Bulk API cases, apart: jobs take seconds each (filter them out with <c>Live!=Bulk</c>).</summary>
    [LiveFact]
    [Trait("Live", "Bulk")]
    public Task Bulk_API_saves_and_reads_match_the_REST_ones() => RunAsync(DifferentialSaveCatalogue.Bulk);

    private async Task RunAsync(IEnumerable<SaveCase> cases)
    {
        var stopwatch = Stopwatch.StartNew();
        await using var services = LiveSettings.CreateServices();
        var client = services.GetRequiredService<ISalesforceClient>();

        // Leftovers of runs that crashed before cleaning up (an hour old, so a parallel run's records stay).
        var stale = DateTime.UtcNow.AddHours(-1).ToString("yyyy-MM-ddTHH:mm:ssZ");
        var cleanupErrors = new List<string>();
        var leftovers = await DifferentialHarness.DeleteAsync(client, Objects, $"LIKE '{MarkerPrefix}%' AND CreatedDate < {stale}", cleanupErrors);
        if (leftovers > 0)
        {
            output.WriteLine($"Deleted {leftovers} records left by earlier runs.");
        }

        // Upserts need an External ID field on Account; the tests don't create one (LiveSalesforceTests' setup does).
        var account = await client.DescribeAsync("Account");
        var hasExternalId = account.FindField(LiveSettings.ExternalIdField) is { ExternalId: true, Createable: true, Updateable: true };
        var channel = (await client.DescribeAsync("QuickText")).FindField("Channel")
                      ?? throw new InvalidOperationException("QuickText.Channel (a multi-select picklist) isn't visible to the API user.");

        var config = LiveSettings.CreateConfig();
        var environment = new SaveEnvironment(
            configure => new DbContextOptionsBuilder<SaveContext>().UseSalesforce(config, configure).EnableSensitiveDataLogging().Options,
            hasExternalId ? () => new DbContextOptionsBuilder<SaveUpsertContext>().UseSalesforce(config).Options : null,
            channel.PicklistValues?.Select(v => v.Value).ToList() ?? []);

        var marker = MarkerPrefix + Guid.NewGuid().ToString("N")[..8] + "-";
        try
        {
            var results = await DifferentialSaveRunner.RunAsync(cases, environment, marker, hasExternalId);
            var report = DifferentialSaveRunner.Report(results, stopwatch.Elapsed);
            output.WriteLine(report);
            Assert.False(results.Any(r => r.Failed), report);
        }
        finally
        {
            await DifferentialHarness.DeleteAsync(client, Objects, $"LIKE '{marker}%'", cleanupErrors);
            output.WriteLine($"Done in {stopwatch.Elapsed.TotalSeconds:0.0}s.");
            foreach (var error in cleanupErrors)
            {
                output.WriteLine($"Cleanup: {error}");
            }
        }

        Assert.True(cleanupErrors.Count == 0, $"Records of the run weren't deleted: {string.Join("; ", cleanupErrors)}");
    }
}
