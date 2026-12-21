using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sussman.Salesforce;
using Sussman.Salesforce.Rest;
#if !NET11_0_OR_GREATER
using Xunit.Abstractions; // xunit v3 (EF Core 11) has ITestOutputHelper in Xunit
#endif

namespace Sussman.EntityFrameworkCore.Salesforce.Tests.Live;

/// <summary>
/// Conditional aggregates of a group (<c>g.Count(o =&gt; o.IsWon)</c>, <c>g.Sum(o =&gt; o.IsWon ? o.Amount : 0)</c>,
/// <c>g.Count(o =&gt; o.Amount &gt; 1000)</c>) against an org: SOQL can't group by a comparison, so each condition is a
/// query of the groups whose WHERE adds it, joined with them by the key on the client; and what the provider computes
/// over opportunities the test creates and deletes is what LINQ to objects computes.
/// </summary>
[Trait("Category", "Live")]
public class LiveGroupConditionalAggregateTests(ITestOutputHelper output)
{
    // Groups by close date; won when Closed Won.
    private static readonly (string Date, string Stage, decimal? Amount)[] Rows =
    [
        ("2031-01-01", "Closed Won", 1500), ("2031-01-01", "Closed Won", 500), ("2031-01-01", "Prospecting", 2500),
        ("2031-01-02", "Prospecting", null), ("2031-01-02", "Closed Won", 3000),
        ("2031-01-03", "Prospecting", 100), ("2031-01-04", "Closed Won", null)
    ];

    [LiveFact]
    public async Task Conditional_aggregates_are_read_from_a_query_per_condition_as_LINQ_computes_them()
    {
        var run = LiveSettings.RecordPrefix + Guid.NewGuid().ToString("N")[..12];
        await using var services = LiveSettings.CreateServices();
        var client = services.GetRequiredService<ISalesforceClient>();
        var ids = new List<string>();
        try
        {
            foreach (var (date, stage, amount) in Rows)
            {
                ids.Add(await client.CreateAsync("Opportunity", new Dictionary<string, object?>
                {
                    ["Name"] = run, ["StageName"] = stage, ["CloseDate"] = date, ["Amount"] = amount
                }));
            }

            // GROUP BY takes fields (a checkbox among them), not a comparison.
            var byComparison = await Assert.ThrowsAsync<SalesforceApiException>(() =>
                client.ExecuteSoqlAsync($"SELECT CloseDate, COUNT(Id) FROM Opportunity WHERE Name = '{run}' GROUP BY CloseDate, (Amount > 1000)"));
            output.WriteLine($"GROUP BY a comparison => {byComparison.ErrorCode}: {byComparison.Message}");
            Assert.Equal("MALFORMED_QUERY", byComparison.ErrorCode);
            var byCheckbox = await client.ExecuteSoqlAsync($"SELECT CloseDate, IsWon, COUNT(Id) n FROM Opportunity WHERE Name = '{run}' GROUP BY CloseDate, IsWon");
            Assert.Equal(6, byCheckbox.Records.Count);

            await using var context = new OpportunityContext(new DbContextOptionsBuilder<OpportunityContext>()
                .UseSalesforce(LiveSettings.CreateConfig())
                .LogTo(output.WriteLine, LogLevel.Information)
                .Options);
            var rows = Rows.Select(r => new LiveConditionalOpportunity
            {
                Name = run, StageName = r.Stage, IsWon = r.Stage == "Closed Won", Amount = r.Amount, CloseDate = DateOnly.Parse(r.Date)
            }).ToList();

            var actual = await context.Opportunities.Where(o => o.Name == run).GroupBy(o => o.CloseDate)
                .Select(g => new
                {
                    g.Key,
                    All = g.Count(),
                    Won = g.Count(o => o.IsWon),
                    Big = g.Count(o => o.Amount > 1000),
                    WonAmount = g.Sum(o => o.IsWon ? o.Amount : 0),
                    OpenMax = g.Where(o => !o.IsWon).Max(o => o.Amount)
                })
                .ToListAsync();
            var expected = rows.GroupBy(o => o.CloseDate).Select(g => new
            {
                g.Key,
                All = g.Count(),
                Won = g.Count(o => o.IsWon),
                Big = g.Count(o => o.Amount > 1000),
                WonAmount = g.Sum(o => o.IsWon ? o.Amount : 0),
                OpenMax = g.Where(o => !o.IsWon).Max(o => o.Amount)
            });
            Assert.Equal(expected.OrderBy(x => x.Key), actual.OrderBy(x => x.Key));

            // Filtered, ordered and paged on the client by them.
            var top = await context.Opportunities.Where(o => o.Name == run).GroupBy(o => o.CloseDate)
                .Select(g => new { g.Key, Won = g.Count(o => o.IsWon), WonAmount = g.Sum(o => o.IsWon ? o.Amount : 0) })
                .Where(x => x.Won > 0)
                .OrderByDescending(x => x.WonAmount).ThenBy(x => x.Key)
                .Take(2)
                .ToListAsync();
            Assert.Equal(
                rows.GroupBy(o => o.CloseDate).Select(g => new { g.Key, Won = g.Count(o => o.IsWon), WonAmount = g.Sum(o => o.IsWon ? o.Amount : 0) })
                    .Where(x => x.Won > 0).OrderByDescending(x => x.WonAmount).ThenBy(x => x.Key).Take(2),
                top);
        }
        finally
        {
            foreach (var id in ids)
            {
                await client.DeleteAsync("Opportunity", id);
            }
        }
    }

    private class OpportunityContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<LiveConditionalOpportunity> Opportunities => Set<LiveConditionalOpportunity>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<LiveConditionalOpportunity>().ToSalesforceObject("Opportunity");
    }

    public class LiveConditionalOpportunity
    {
        public string Id { get; set; } = null!;
        public string Name { get; set; } = null!;
        public string? StageName { get; set; }
        public bool IsWon { get; set; }
        public decimal? Amount { get; set; }
        public DateOnly CloseDate { get; set; }
    }
}
