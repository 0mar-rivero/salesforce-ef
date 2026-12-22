using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sussman.EntityFrameworkCore.Salesforce.Diagnostics;
using Sussman.Salesforce;
using Sussman.Salesforce.Rest;
#if !NET11_0_OR_GREATER
using Xunit.Abstractions; // xunit v3 (EF Core 11) has ITestOutputHelper in Xunit
#endif

namespace Sussman.EntityFrameworkCore.Salesforce.Tests.Live.Differential;

/// <summary>
/// Runs <see cref="DifferentialCatalogue"/> through the provider against a real org and compares every result with LINQ
/// to objects over the same records, read once. See docs/testing.md ("Differential tests").
/// </summary>
[Trait("Category", "Live")]
public class LiveDifferentialTests(ITestOutputHelper output)
{
    [LiveFact]
    public async Task Provider_queries_return_what_LINQ_to_objects_returns_over_the_same_records()
    {
        var stopwatch = Stopwatch.StartNew();
        await using var services = LiveSettings.CreateServices();
        var client = services.GetRequiredService<ISalesforceClient>();

        // Leftovers of runs that crashed before cleaning up (an hour old, so a parallel run's records stay).
        var stale = DateTime.UtcNow.AddHours(-1).ToString("yyyy-MM-ddTHH:mm:ssZ");
        var cleanupErrors = new List<string>();
        var leftovers = await DifferentialHarness.DeleteAsync(client, DifferentialHarness.SeededObjects, $"LIKE '{DifferentialData.MarkerPrefix}%' AND CreatedDate < {stale}", cleanupErrors);
        if (leftovers > 0)
        {
            output.WriteLine($"Deleted {leftovers} records left by earlier runs.");
        }

        var marker = DifferentialData.NewMarker();
        try
        {
            await DifferentialData.SeedAsync(marker, async (objectName, rows) =>
            {
                var results = await client.CreateRecordsAsync(rows.Select(r => new SalesforceNewRecord(objectName, r)).ToList());
                return results.All(r => r.IsSuccess)
                    ? results.Select(r => r.Id!).ToList()
                    : throw new InvalidOperationException($"Seeding {objectName} failed: {string.Join("; ", results.SelectMany(r => r.Errors))}");
            });
            var seeded = stopwatch.Elapsed;

            var soql = new List<string>();
            DifferentialContext Context(bool compareTextOnClient) => new(new DbContextOptionsBuilder<DifferentialContext>()
                .UseSalesforce(LiveSettings.CreateConfig(), o => o.CompareTextOnClient(compareTextOnClient))
                .EnableSensitiveDataLogging()
                .LogTo(m => soql.Add(DifferentialHarness.Soql(m, marker)), [SalesforceEventId.ExecutedQuery], LogLevel.Debug, DbContextLoggerOptions.None)
                .Options);
            await using var context = Context(false);
            await using var textOnClient = Context(true);

            var results = DifferentialHarness.Run(context, textOnClient, marker, soql);
            output.WriteLine($"Seeded in {seeded.TotalSeconds:0.0}s.");
            var report = DifferentialRunner.Report(results, stopwatch.Elapsed);
            output.WriteLine(report);
            Assert.False(results.Any(r => r.Failed), report);
        }
        finally
        {
            await DifferentialHarness.DeleteAsync(client, DifferentialHarness.SeededObjects, $"LIKE '{marker}%'", cleanupErrors);
            output.WriteLine($"Done in {stopwatch.Elapsed.TotalSeconds:0.0}s.");
            foreach (var error in cleanupErrors)
            {
                output.WriteLine($"Cleanup: {error}");
            }
        }

        Assert.True(cleanupErrors.Count == 0, $"Records of the run weren't deleted: {string.Join("; ", cleanupErrors)}");
    }
}

/// <summary>Runs the catalogue against a context whose org has the seeded records.</summary>
public static class DifferentialHarness
{
    /// <summary>
    /// Runs the catalogue: through <paramref name="context"/>, and the cases marked <c>CompareTextOnClient</c> through
    /// <paramref name="textOnClient"/>, a context of the same org with that option.
    /// </summary>
    public static IReadOnlyList<DiffResult> Run(DifferentialContext context, DifferentialContext textOnClient, string marker, List<string> soqlLog)
    {
        var rows = DifferentialData.Read(context, marker);
        DiffSource Source(DifferentialContext c) => new(
            c.Accounts.AsNoTracking().Where(a => a.Name.StartsWith(marker)),
            c.Contacts.AsNoTracking().Where(x => x.LastName.StartsWith(marker)),
            c.Opportunities.AsNoTracking().Where(o => o.Name.StartsWith(marker)),
            marker);
        var provider = Source(context);
        var providerTextOnClient = Source(textOnClient);
        var memory = new DiffSource(
            new SalesforceSemanticsQueryable<DiffAccount>(rows.Accounts),
            new SalesforceSemanticsQueryable<DiffContact>(rows.Contacts),
            new SalesforceSemanticsQueryable<DiffOpportunity>(rows.Opportunities),
            marker);
        return DifferentialCatalogue.All.Select(c => DifferentialRunner.Run(c, c.CompareTextOnClient ? providerTextOnClient : provider, memory, soqlLog)).ToList();
    }

    /// <summary>The objects the query tests seed, children first, and their name fields.</summary>
    public static readonly (string Object, string NameField)[] SeededObjects = [("Opportunity", "Name"), ("Contact", "LastName"), ("Account", "Name")];

    /// <summary>
    /// Deletes the records of the objects (children first) whose name matches the condition; returns how many, and adds the
    /// records that failed (other than ones already deleted) to <paramref name="errors"/>.
    /// </summary>
    public static async Task<int> DeleteAsync(ISalesforceClient client, IEnumerable<(string Object, string NameField)> objects, string nameCondition, List<string> errors)
    {
        var deleted = 0;
        foreach (var (objectName, nameField) in objects)
        {
            var ids = (await client.ExecuteSoqlAsync($"SELECT Id FROM {objectName} WHERE {nameField} {nameCondition}")).Records
                .Select(r => r.GetProperty("Id").GetString()!).ToList();
            foreach (var chunk in ids.Chunk(200))
            {
                var results = await client.DeleteRecordsAsync(chunk, allOrNone: false);
                errors.AddRange(results.Select((r, i) => (Result: r, Id: chunk[i]))
                    .Where(r => !r.Result.IsSuccess && r.Result.Errors.All(e => e.ErrorCode != "ENTITY_IS_DELETED"))
                    .Select(r => $"{objectName} {r.Id}: {string.Join(", ", r.Result.Errors.Select(e => $"{e.ErrorCode} {e.Message}"))}"));
            }

            deleted += ids.Count;
        }

        return deleted;
    }

    /// <summary>The SOQL of an "Executed SOQL query (12ms): ..." message, with the marker shortened.</summary>
    public static string Soql(string message, string marker)
    {
        var start = message.IndexOf("):", StringComparison.Ordinal);
        return string.Join(" ", (start < 0 ? message : message[(start + 2)..]).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Replace(marker, "~");
    }
}
