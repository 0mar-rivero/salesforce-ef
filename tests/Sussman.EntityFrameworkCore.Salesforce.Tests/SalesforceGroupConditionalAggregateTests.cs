using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sussman.EntityFrameworkCore.Salesforce.Testing;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>
/// Conditional aggregates of a group (<c>g.Count(o =&gt; o.IsWon)</c>, <c>g.Sum(o =&gt; o.IsWon ? o.Amount : 0)</c>): one
/// more query of the groups per condition, whose WHERE adds it, joined with the groups by their key on the client; and the
/// groups filtered, sorted and paged by them on the client.
/// </summary>
public class SalesforceGroupConditionalAggregateTests
{
    private readonly InMemorySalesforceOrg _org = new();
    private readonly List<string> _log = [];
    private readonly List<Opportunity> _rows = [];

    private CrmContext CreateContext()
        => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforceInMemory(_org).LogTo(_log.Add, LogLevel.Information).Options);

    private IReadOnlyList<string> Queries()
        => _log.Where(l => l.Contains("SELECT", StringComparison.Ordinal))
            .Select(l => l[l.IndexOf("SELECT", StringComparison.Ordinal)..].ReplaceLineEndings("\n").Split('\n')[0].Trim())
            .ToList();

    private void Seed()
    {
        var acme = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Acme" });
        var beta = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Beta" });
        var gamma = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Gamma" });
        Add(acme, "Closed Won", true, 1500, 50, new DateOnly(2030, 1, 1));
        Add(acme, "Closed Won", true, 500, 50, new DateOnly(2030, 2, 1));
        Add(acme, "Prospecting", false, 2500, 10, new DateOnly(2030, 3, 1));
        Add(beta, "Prospecting", false, null, 10, new DateOnly(2030, 4, 1));
        Add(beta, "Closed Won", true, 3000, 90, null);
        Add(gamma, "Prospecting", false, 100, null, new DateOnly(2030, 5, 1));
        Add(null, "Closed Won", true, 700, 70, new DateOnly(2030, 6, 1));
    }

    private void Add(string? accountId, string stage, bool won, decimal? amount, int? probability, DateOnly? closeDate)
    {
        var id = _org.Add("Opportunity", new Dictionary<string, object?>
        {
            ["AccountId"] = accountId, ["StageName"] = stage, ["IsWon"] = won, ["Amount"] = amount, ["Probability"] = probability,
            ["CloseDate"] = closeDate?.ToString("yyyy-MM-dd")
        });
        _rows.Add(new Opportunity { Id = id, AccountId = accountId, StageName = stage, IsWon = won, Amount = amount, Probability = probability, CloseDate = closeDate });
    }

    [Fact]
    public async Task Conditional_counts_and_sums_are_read_from_a_query_per_condition_joined_by_the_key()
    {
        Seed();
        await using var context = CreateContext();

        var actual = await context.Opportunities.GroupBy(o => o.AccountId)
            .Select(g => new
            {
                g.Key,
                All = g.Count(),
                Won = g.Count(o => o.IsWon),
                Big = g.Count(o => o.Amount > 1000),
                WonAmount = g.Sum(o => o.IsWon ? o.Amount : 0),
                OpenAmount = g.Where(o => !o.IsWon).Sum(o => o.Amount),
                Total = g.Sum(o => o.Amount)
            })
            .ToListAsync();

        var expected = _rows.GroupBy(o => o.AccountId).Select(g => new
        {
            g.Key,
            All = g.Count(),
            Won = g.Count(o => o.IsWon),
            Big = g.Count(o => o.Amount > 1000),
            WonAmount = g.Sum(o => o.IsWon ? o.Amount : 0),
            OpenAmount = g.Where(o => !o.IsWon).Sum(o => o.Amount),
            Total = g.Sum(o => o.Amount)
        });
        Assert.Equal(expected.OrderBy(x => x.Key), actual.OrderBy(x => x.Key));

        System.IO.File.WriteAllLines(System.Environment.GetEnvironmentVariable("CGA_OUT") ?? "nul", Queries());
        Assert.Equal(
            [
                "SELECT AccountId g0, COUNT(Id) a2, SUM(Amount) a4 FROM Opportunity WHERE (IsWon = TRUE) GROUP BY AccountId",
                "SELECT AccountId g0, COUNT(Id) a3 FROM Opportunity WHERE (Amount > 1000) GROUP BY AccountId",
                "SELECT AccountId g0, SUM(Amount) a5 FROM Opportunity WHERE (IsWon = FALSE) GROUP BY AccountId",
                "SELECT AccountId g0, COUNT(Id) a1, SUM(Amount) a6 FROM Opportunity GROUP BY AccountId"
            ],
            Queries());
    }

    [Fact]
    public async Task Other_forms_of_conditional_aggregates_translate()
    {
        Seed();
        await using var context = CreateContext();
        var since = new DateOnly(2030, 2, 1);

        var actual = await context.Opportunities.Where(o => o.StageName != null).GroupBy(o => o.StageName)
            .Select(g => new
            {
                g.Key,
                Recent = g.Where(o => o.CloseDate >= since).Count(),
                RecentLong = g.LongCount(o => o.CloseDate >= since),
                WonCount = g.Sum(o => o.IsWon ? 1 : 0),
                Lost = g.Sum(o => o.IsWon ? 0 : o.Amount),
                MaxBig = g.Where(o => o.Amount > 1000).Max(o => o.Amount),
                MinRecent = g.Where(o => o.CloseDate >= since).Min(o => o.CloseDate),
                AverageProbability = g.Where(o => o.Amount != null).Average(o => (double?)o.Probability),
                Selected = g.Where(o => o.IsWon).Select(o => o.Amount).Sum()
            })
            .ToListAsync();

        var expected = _rows.Where(o => o.StageName != null).GroupBy(o => o.StageName).Select(g => new
        {
            g.Key,
            Recent = g.Where(o => o.CloseDate >= since).Count(),
            RecentLong = g.LongCount(o => o.CloseDate >= since),
            WonCount = g.Sum(o => o.IsWon ? 1 : 0),
            Lost = g.Sum(o => o.IsWon ? 0 : o.Amount),
            MaxBig = g.Where(o => o.Amount > 1000).Max(o => o.Amount),
            MinRecent = g.Where(o => o.CloseDate >= since).Min(o => o.CloseDate),
            AverageProbability = g.Where(o => o.Amount != null).Average(o => (double?)o.Probability),
            Selected = g.Where(o => o.IsWon).Select(o => o.Amount).Sum()
        });
        Assert.Equal(expected.OrderBy(x => x.Key), actual.OrderBy(x => x.Key));

        // The groups' own filter is in every query; a condition used twice is one query (5 conditions, and the groups').
        Assert.All(Queries(), q => Assert.Contains("StageName != null", q));
        Assert.Equal(6, Queries().Count);
    }

    [Fact]
    public async Task Groups_are_filtered_by_conditional_aggregates_on_the_client_and_by_the_others_in_SOQL()
    {
        Seed();
        await using var context = CreateContext();

        var actual = await context.Opportunities.GroupBy(o => o.AccountId)
            .Select(g => new { g.Key, All = g.Count(), Won = g.Count(o => o.IsWon), WonAmount = g.Sum(o => o.IsWon ? o.Amount : 0) })
            .Where(x => x.Won > 0 && x.All > 1)
            .ToListAsync();
        Assert.Equal(["Acme", "Beta"], actual.Select(x => Name(x.Key)).Order());
        Assert.Contains("HAVING (COUNT(Id) > 1)", Queries()[^1]);

        // Written before the Select, and with a sum: a sum of nulls is 0.
        var minimum = 1000m;
        var big = await context.Opportunities.GroupBy(o => o.AccountId)
            .Where(g => g.Sum(o => o.IsWon ? o.Amount : 0) >= minimum || g.Count(o => o.Amount == null) == 1)
            .Select(g => g.Key)
            .ToListAsync();
        Assert.Equal(_rows.GroupBy(o => o.AccountId).Where(g => g.Sum(o => o.IsWon ? o.Amount : 0) >= minimum || g.Count(o => o.Amount == null) == 1).Select(g => g.Key).Order(),
            big.Order());
        Assert.DoesNotContain("HAVING", Queries()[^1]);

        // A condition SOQL can't send in the condition's query: what to write instead.
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Opportunities.GroupBy(o => o.AccountId)
            .Select(g => new { g.Key, Won = g.Count(o => o.IsWon), Last = g.Max(o => o.CloseDate) })
            .Where(x => x.Won > 0 || x.Last == null)
            .ToListAsync());
        Assert.Contains("compares counts and sums", refused.Message);
    }

    [Fact]
    public async Task Groups_are_ordered_and_paged_by_conditional_aggregates_on_the_client()
    {
        Seed();
        await using var context = CreateContext();

        var top = await context.Opportunities.GroupBy(o => o.AccountId)
            .Select(g => new { g.Key, Won = g.Count(o => o.IsWon), Total = g.Sum(o => o.Amount) })
            .OrderByDescending(x => x.Won).ThenBy(x => x.Key)
            .Skip(1).Take(2)
            .ToListAsync();
        var expected = _rows.GroupBy(o => o.AccountId)
            .Select(g => new { g.Key, Won = g.Count(o => o.IsWon), Total = g.Sum(o => o.Amount) })
            .OrderByDescending(x => x.Won).ThenBy(x => x.Key, StringComparer.Ordinal)
            .Skip(1).Take(2);
        Assert.Equal(expected, top);
        Assert.EndsWith("GROUP BY AccountId ORDER BY AccountId ASC", Queries()[^1]);

        // Orderings of sums before it are sorted with it; First is taken on the client.
        var first = await context.Opportunities.GroupBy(o => o.AccountId)
            .OrderByDescending(g => g.Sum(o => o.Amount)).ThenBy(g => g.Count(o => o.IsWon))
            .Select(g => new { g.Key, Total = g.Sum(o => o.Amount) })
            .FirstAsync();
        Assert.Equal(_rows.GroupBy(o => o.AccountId).OrderByDescending(g => g.Sum(o => o.Amount)).ThenBy(g => g.Count(o => o.IsWon)).First().Key, first.Key);
        Assert.DoesNotContain("ORDER BY", Queries()[^1]);
        Assert.DoesNotContain("LIMIT", Queries()[^1]);

        // Without anything done on the client, the page is SOQL's (the condition's query reads every group).
        var page = await context.Opportunities.GroupBy(o => o.AccountId)
            .Select(g => new { g.Key, Won = g.Count(o => o.IsWon) })
            .OrderBy(x => x.Key).Take(2)
            .ToListAsync();
        Assert.Equal(_rows.GroupBy(o => o.AccountId).Select(g => new { g.Key, Won = g.Count(o => o.IsWon) }).OrderBy(x => x.Key, StringComparer.Ordinal).Take(2), page);
        Assert.Contains("ORDER BY AccountId ASC LIMIT ", Queries()[^1]);
        Assert.DoesNotContain("LIMIT", Queries()[^2]);

        // An ordering by the key before one by a conditional aggregate, or by a conditional maximum: refused.
        var afterKey = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Opportunities.GroupBy(o => o.AccountId)
            .Select(g => new { g.Key, Won = g.Count(o => o.IsWon) }).OrderBy(x => x.Key).ThenBy(x => x.Won).ToListAsync());
        Assert.Contains("comes first, or after orderings of counts and sums", afterKey.Message);
        var byMax = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Opportunities.GroupBy(o => o.AccountId)
            .Select(g => new { g.Key, Last = g.Where(o => o.IsWon).Max(o => o.CloseDate) }).OrderBy(x => x.Last).ToListAsync());
        Assert.Contains("not by MAX", byMax.Message);
    }

    [Fact]
    public async Task What_can_t_follow_or_be_computed_is_refused_saying_what_to_write()
    {
        Seed();
        await using var context = CreateContext();

        // The groups filtered on the client can't be counted in SOQL.
        var counted = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Opportunities.GroupBy(o => o.AccountId)
            .Select(g => new { g.Key, Won = g.Count(o => o.IsWon) }).Where(x => x.Won > 0).CountAsync());
        Assert.Contains("only Where, OrderBy/ThenBy, Skip/Take, First/Single and Select", counted.Message);

        // Without a filter on the client, they can.
        Assert.Equal(4, await context.Opportunities.GroupBy(o => o.AccountId).Select(g => new { g.Key, Won = g.Count(o => o.IsWon) }).CountAsync());

        // A minimum of no rows: LINQ throws for a value type.
        var minimum = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Opportunities.GroupBy(o => o.AccountId)
            .Select(g => new { g.Key, Min = g.Where(o => o.IsWon).Min(o => o.IsWon ? 1 : 2) }).ToListAsync());
        Assert.Contains("Read it as nullable", minimum.Message);

        // Subtotals have no key to join by.
        var rollup = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Opportunities.GroupBy(o => EF.Functions.Rollup(o.AccountId))
            .Select(g => new { Won = g.Count(o => o.IsWon) }).ToListAsync());
        Assert.Contains("not with GROUP BY ROLLUP", rollup.Message);
    }

    [Fact]
    public async Task ToQueryString_shows_every_query()
    {
        await using var context = CreateContext();

        var text = context.Opportunities.GroupBy(o => o.AccountId).Select(g => new { g.Key, Won = g.Count(o => o.IsWon) }).ToQueryString();

        Assert.Equal(
            "SELECT AccountId g0 FROM Opportunity GROUP BY AccountId" + Environment.NewLine
            + "SELECT AccountId g0, COUNT(Id) a1 FROM Opportunity WHERE (IsWon = TRUE) GROUP BY AccountId",
            text);
    }

    private string? Name(string? accountId) => accountId == null ? null : _org.Records("Account").Single(a => (string?)a["Id"] == accountId)["Name"] as string;

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Opportunity> Opportunities => Set<Opportunity>();
    }

    private class Opportunity
    {
        public string Id { get; set; } = null!;
        public string? AccountId { get; set; }
        public string? StageName { get; set; }
        public bool IsWon { get; set; }
        public decimal? Amount { get; set; }
        public int? Probability { get; set; }
        public DateOnly? CloseDate { get; set; }
    }
}
