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

            // Grouped by the Id, whose COUNT(Id) Salesforce rejects: counted by another field.
            var byId = await Assert.ThrowsAsync<SalesforceApiException>(() =>
                client.ExecuteSoqlAsync($"SELECT Id, COUNT(Id) FROM Opportunity WHERE Name = '{run}' GROUP BY Id"));
            Assert.Contains("should not be aggregated", byId.Message);
            var each = await context.Opportunities.Where(o => o.Name == run).GroupBy(o => o.Id).Where(g => g.Count() == 1)
                .Select(g => new { g.Key, Count = g.Count(), Won = g.Count(o => o.IsWon) }).OrderByDescending(x => x.Count).ThenBy(x => x.Key).ToListAsync();
            Assert.Equal(ids.Order(StringComparer.Ordinal), each.Select(x => x.Key));
            Assert.All(each, x => Assert.Equal((1, Rows[ids.IndexOf(x.Key)].Stage == "Closed Won" ? 1 : 0), (x.Count, x.Won)));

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

        Assert.Equal(0, (await client.ExecuteSoqlAsync($"SELECT COUNT() FROM Opportunity WHERE Name = '{run}'")).TotalSize);
    }

    [LiveFact]
    public async Task The_conditions_queries_run_in_Composite_requests()
    {
        // Read only: the org's field permissions, of which there are thousands.
        await using var services = LiveSettings.CreateServices();
        var client = services.GetRequiredService<ISalesforceClient>();
        var log = new List<string>();
        await using var context = new PermissionContext(new DbContextOptionsBuilder<PermissionContext>()
            .UseSalesforce(LiveSettings.CreateConfig())
            .LogTo(log.Add, LogLevel.Information)
            .Options);
        var parents = await context.Permissions.GroupBy(p => p.ParentId).Select(g => new { g.Key, Count = g.Count() }).ToListAsync();
        var largest = parents.MaxBy(p => p.Count)!;
        output.WriteLine($"{parents.Sum(p => p.Count)} field permissions, {largest.Count} of one parent");

        // A page of its permissions: each condition's query is restricted to them by several lists of Ids. As each
        // condition's query reads them alone.
        var ofParent = context.Permissions.Where(p => p.ParentId == largest.Key).GroupBy(p => p.Id);
        var edit = await ofParent.Select(g => new { g.Key, Last = g.Where(p => p.PermissionsEdit).Max(p => p.SystemModstamp) })
            .OrderBy(x => x.Key).ToListAsync();
        var noEdit = await ofParent.Select(g => new { g.Key, Last = g.Where(p => !p.PermissionsEdit).Max(p => p.SystemModstamp) })
            .OrderBy(x => x.Key).ToListAsync();
        Assert.DoesNotContain(log, l => l.Contains("(batch of ", StringComparison.Ordinal));
        var page = await ofParent
            .Select(g => new
            {
                g.Key,
                Edit = g.Where(p => p.PermissionsEdit).Max(p => p.SystemModstamp),
                NoEdit = g.Where(p => !p.PermissionsEdit).Max(p => p.SystemModstamp)
            })
            .OrderBy(x => x.Key).Take(1000).ToListAsync();
        Assert.Equal(edit.Zip(noEdit, (e, n) => (e.Key, e.Last, n.Last)).Take(1000), page.Select(g => (g.Key, g.Edit, g.NoEdit)));
        Assert.Contains(page, g => g.Edit != null);
        Assert.Contains(page, g => g.NoEdit != null);
        var sent = log.Count(l => l.Contains("(batch of ", StringComparison.Ordinal));
        output.WriteLine($"{page.Count} groups read, {sent} queries in Composite requests");
        Assert.True(sent > 5, $"{sent} queries sent together");

        // A condition's query of more groups than an aggregate query returns (it's restricted to the page by the key's first
        // field only, and most permissions can be read): the same error from a Composite request, and what to do.
        if (parents.Sum(p => p.Count) > 5000)
        {
            var exceeded = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Permissions
                .GroupBy(p => new { p.PermissionsRead, p.Id })
                .Select(g => new { g.Key.Id, All = g.Where(p => p.ParentId != null).Max(p => p.SystemModstamp), Edit = g.Where(p => p.PermissionsEdit).Max(p => p.SystemModstamp) })
                .OrderBy(x => x.Id).Take(5).ToListAsync());
            output.WriteLine(exceeded.Message);
            output.WriteLine(exceeded.InnerException!.Message);
            Assert.Contains("over 2,000", exceeded.Message);
            Assert.Equal("EXCEEDED_ID_LIMIT", Assert.IsType<SalesforceApiException>(exceeded.InnerException).ErrorCode);
        }

        // The limit on queries in a Composite request the provider splits by: the sixth fails.
        var six = Enumerable.Range(0, 6).Select(i => new SalesforceCompositeSubrequest("GET", "query?q=" + Uri.EscapeDataString("SELECT COUNT() FROM Organization"), "q" + i)).ToList();
        var responses = await client.ExecuteCompositeAsync(six, allOrNone: false);
        Assert.Equal([200, 200, 200, 200, 200, 400], responses.Select(r => r.HttpStatusCode));
        output.WriteLine(responses[5].Errors[0].Message);
    }

    private class PermissionContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<FieldPermission> Permissions => Set<FieldPermission>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<FieldPermission>().ToSalesforceObject("FieldPermissions");
    }

    private class FieldPermission
    {
        public string Id { get; set; } = null!;
        public string ParentId { get; set; } = null!;
        public bool PermissionsEdit { get; set; }
        public bool PermissionsRead { get; set; }
        public DateTime? SystemModstamp { get; set; }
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
