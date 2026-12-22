using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Sussman.Salesforce;
using Sussman.Salesforce.Rest;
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
    public async Task Counts_of_groups_keyed_by_the_Id_count_another_field()
    {
        // Salesforce rejects COUNT(Id) with GROUP BY Id.
        Seed();
        await using var context = CreateContext();

        var counted = await context.Opportunities.GroupBy(o => o.Id).Select(g => new { g.Key, Count = g.Count(), Total = g.Sum(o => o.Amount) }).ToListAsync();
        Assert.Equal("SELECT Id g0, COUNT(SystemModstamp) a1, SUM(Amount) a2 FROM Opportunity GROUP BY Id", Assert.Single(Queries()));
        Assert.Equal(_rows.Select(o => (o.Id, 1, o.Amount ?? 0)).Order(), counted.Select(x => (x.Key, x.Count, x.Total ?? 0)).Order());

        // With other keys, a condition, and in filters and orderings of the groups.
        _log.Clear();
        var won = await context.Opportunities.GroupBy(o => new { o.StageName, o.Id }).Where(g => g.Count() == 1).OrderByDescending(g => g.LongCount())
            .Select(g => new { g.Key.Id, Won = g.Count(o => o.IsWon) }).ToListAsync();
        Assert.Equal(_rows.Select(o => (o.Id, o.IsWon ? 1 : 0)).Order(), won.Select(x => (x.Id, x.Won)).Order());
        Assert.All(Queries(), q => Assert.DoesNotContain("COUNT(Id)", q));
        Assert.Empty(await context.Opportunities.GroupBy(o => o.Id).Where(g => g.Count() > 1).Select(g => g.Key).ToListAsync());

        // By another key, or a lookup: the Id, as before.
        _log.Clear();
        _ = await context.Opportunities.GroupBy(o => o.AccountId).Select(g => new { g.Key, Count = g.Count() }).ToListAsync();
        Assert.Contains("COUNT(Id)", Assert.Single(Queries()));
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

        // The groups' query, then one per condition (the aggregates under the same condition in one).
        Assert.Equal(
            [
                "SELECT AccountId g0, COUNT(Id) a1, SUM(Amount) a6 FROM Opportunity GROUP BY AccountId",
                "SELECT AccountId g0, COUNT(Id) a2, SUM(Amount) a4 FROM Opportunity WHERE (IsWon = TRUE) GROUP BY AccountId",
                "SELECT AccountId g0, COUNT(Id) a3 FROM Opportunity WHERE (Amount > 1000) GROUP BY AccountId",
                "SELECT AccountId g0, SUM(Amount) a5 FROM Opportunity WHERE (IsWon = FALSE) GROUP BY AccountId"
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
        Assert.Contains("HAVING (COUNT(Id) > 1)", Queries()[0]);
        // The groups filtered in SOQL: the condition's query reads only theirs.
        Assert.Contains("IsWon = TRUE", Queries()[1]);
        Assert.Contains("AccountId IN ('", Queries()[1]);

        // Written before the Select, and with a sum: a sum of nulls is 0.
        var minimum = 1000m;
        _log.Clear();
        var big = await context.Opportunities.GroupBy(o => o.AccountId)
            .Where(g => g.Sum(o => o.IsWon ? o.Amount : 0) >= minimum || g.Count(o => o.Amount == null) == 1)
            .Select(g => g.Key)
            .ToListAsync();
        Assert.Equal(_rows.GroupBy(o => o.AccountId).Where(g => g.Sum(o => o.IsWon ? o.Amount : 0) >= minimum || g.Count(o => o.Amount == null) == 1).Select(g => g.Key).Order(),
            big.Order());
        Assert.DoesNotContain("HAVING", Queries()[0]);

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
        Assert.EndsWith("GROUP BY AccountId ORDER BY AccountId ASC", Queries()[0]);

        // Orderings of sums before it are sorted with it; First is taken on the client.
        _log.Clear();
        var first = await context.Opportunities.GroupBy(o => o.AccountId)
            .OrderByDescending(g => g.Sum(o => o.Amount)).ThenBy(g => g.Count(o => o.IsWon))
            .Select(g => new { g.Key, Total = g.Sum(o => o.Amount) })
            .FirstAsync();
        Assert.Equal(_rows.GroupBy(o => o.AccountId).OrderByDescending(g => g.Sum(o => o.Amount)).ThenBy(g => g.Count(o => o.IsWon)).First().Key, first.Key);
        Assert.DoesNotContain("ORDER BY", Queries()[0]);
        Assert.DoesNotContain("LIMIT", Queries()[0]);

        // Without anything done on the client, the page is SOQL's, and the condition's query reads the page's groups (a null key
        // as a null check).
        _log.Clear();
        var page = await context.Opportunities.GroupBy(o => o.AccountId)
            .Select(g => new { g.Key, Won = g.Count(o => o.IsWon) })
            .OrderBy(x => x.Key).Take(2)
            .ToListAsync();
        Assert.Equal(_rows.GroupBy(o => o.AccountId).Select(g => new { g.Key, Won = g.Count(o => o.IsWon) }).OrderBy(x => x.Key, StringComparer.Ordinal).Take(2), page);
        Assert.Contains("ORDER BY AccountId ASC LIMIT ", Queries()[0]);
        Assert.DoesNotContain("LIMIT", Queries()[1]);
        Assert.Contains("AccountId IN ('", Queries()[1]);
        Assert.Contains("OR (AccountId = null)", Queries()[1]);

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
    public async Task First_with_a_condition_and_after_Take_and_Count_of_a_Where_translate()
    {
        Seed();
        await using var context = CreateContext();
        var groups = _rows.GroupBy(o => o.AccountId).Select(g => new { g.Key, Won = g.Count(o => o.IsWon) }).ToList();

        // FirstOrDefault with a condition of a conditional aggregate: filtered and taken on the client.
        var first = await context.Opportunities.GroupBy(o => o.AccountId).Select(g => new { g.Key, Won = g.Count(o => o.IsWon) })
            .FirstOrDefaultAsync(x => x.Won > 1);
        Assert.Equal(groups.First(x => x.Won > 1), first);
        Assert.Null(await context.Opportunities.GroupBy(o => o.AccountId).Select(g => new { g.Key, Won = g.Count(o => o.IsWon) })
            .FirstOrDefaultAsync(x => x.Won > 5));

        // Take(n).First(): the fewest of the two; Take(n).Take(m) too.
        var top = await context.Opportunities.GroupBy(o => o.AccountId).Select(g => new { g.Key, Won = g.Count(o => o.IsWon) })
            .OrderByDescending(x => x.Won).ThenBy(x => x.Key).Take(5).FirstAsync();
        Assert.Equal(groups.OrderByDescending(x => x.Won).ThenBy(x => x.Key, StringComparer.Ordinal).First(), top);
        var taken = await context.Opportunities.GroupBy(o => o.AccountId).Select(g => new { g.Key, Won = g.Count(o => o.IsWon) })
            .OrderBy(x => x.Won).ThenBy(x => x.Key).Take(3).Take(2).ToListAsync();
        Assert.Equal(groups.OrderBy(x => x.Won).ThenBy(x => x.Key, StringComparer.Ordinal).Take(3).Take(2), taken);

        // g.Where(a).Count(b): the rows matching both.
        var both = await context.Opportunities.GroupBy(o => o.AccountId)
            .Select(g => new { g.Key, WonBig = g.Where(o => o.IsWon).Count(o => o.Amount > 1000) }).ToListAsync();
        Assert.Equal(_rows.GroupBy(o => o.AccountId).Select(g => new { g.Key, WonBig = g.Where(o => o.IsWon).Count(o => o.Amount > 1000) }).OrderBy(x => x.Key),
            both.OrderBy(x => x.Key));
    }

    [Fact]
    public async Task Sums_of_doubles_are_compared_and_ordered_as_doubles()
    {
        foreach (var (account, score, won) in new[] { ("a", 1e20, true), ("a", 1e20, true), ("b", 5.0, true), ("b", 1e20, false), ("c", -1e20, true) })
        {
            var id = _org.Add("Opportunity", new Dictionary<string, object?> { ["AccountId"] = account, ["IsWon"] = won, ["Score"] = score });
            _rows.Add(new Opportunity { Id = id, AccountId = account, IsWon = won, Score = score });
        }

        await using var context = CreateContext();
        var limit = 1e19;

        // As doubles: NaN (which a decimal can't hold) is a value no comparison but != holds for.
        var big = await context.Opportunities.GroupBy(o => o.AccountId).Select(g => new { g.Key, Won = g.Sum(o => o.IsWon ? o.Score : 0) })
            .Where(x => x.Won > limit).ToListAsync();
        Assert.Equal(["a"], big.Select(x => x.Key));
        var ordered = await context.Opportunities.GroupBy(o => o.AccountId).Select(g => new { g.Key, Won = g.Sum(o => o.IsWon ? o.Score : 0) })
            .OrderBy(x => x.Won).Select(x => x.Key).ToListAsync();
        Assert.Equal(_rows.GroupBy(o => o.AccountId).Select(g => new { g.Key, Won = g.Sum(o => o.IsWon ? o.Score : 0) }).OrderBy(x => x.Won).Select(x => x.Key), ordered);
        var nan = double.NaN;
        Assert.Equal(["a", "b", "c"], (await context.Opportunities.GroupBy(o => o.AccountId).Select(g => new { g.Key, Won = g.Sum(o => o.IsWon ? o.Score : 0) })
            .Where(x => x.Won != nan).Select(x => x.Key).ToListAsync()).Order());
    }

    [Fact]
    public async Task The_conditions_queries_read_only_the_groups_filtered_or_paged_in_SOQL()
    {
        // More groups than an aggregate query returns (2,000): the groups' query fails as Salesforce's does.
        for (var i = 0; i < 2100; i++)
        {
            _org.Add("Opportunity", new Dictionary<string, object?> { ["AccountId"] = $"001{i:D15}", ["IsWon"] = i % 3 == 0, ["Amount"] = i });
        }

        await using var context = CreateContext();
        var exceeded = await Assert.ThrowsAsync<Sussman.Salesforce.SalesforceApiException>(() => context.Opportunities.GroupBy(o => o.AccountId)
            .Select(g => new { g.Key, Won = g.Count(o => o.IsWon) }).ToListAsync());
        Assert.Equal("EXCEEDED_ID_LIMIT", exceeded.ErrorCode);

        // A page of them: the conditions' queries read the page's groups, in queries short enough for a request.
        _log.Clear();
        var page = await context.Opportunities.GroupBy(o => o.AccountId).Select(g => new { g.Key, Won = g.Count(o => o.IsWon) })
            .OrderByDescending(x => x.Key).Take(1500).ToListAsync();
        Assert.Equal(1500, page.Count);
        Assert.Equal(Enumerable.Range(600, 1500).Reverse().Select(i => (Key: $"001{i:D15}", Won: i % 3 == 0 ? 1 : 0)), page.Select(x => (x.Key!, x.Won)));
        Assert.True(Queries().Count > 2);
        Assert.All(Queries().Skip(1), q => Assert.Contains("AccountId IN (", q));
        Assert.All(Queries(), q => Assert.True(q.Length < 10_000));

        // Filtered by HAVING.
        _log.Clear();
        var filtered = await context.Opportunities.GroupBy(o => o.AccountId).Where(g => g.Sum(o => o.Amount) < 3)
            .Select(g => new { g.Key, Won = g.Count(o => o.IsWon) }).ToListAsync();
        Assert.Equal([1, 0, 0], filtered.OrderBy(x => x.Key).Select(x => x.Won));
        Assert.Contains("AccountId IN (", Queries()[1]);
    }

    [Fact]
    public async Task Conditional_aggregates_of_one_group_of_every_row_are_refused()
    {
        await using var context = CreateContext();

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Opportunities.GroupBy(o => new { })
            .Select(g => new { Won = g.Count(o => o.IsWon) }).Where(x => x.Won > 1).ToListAsync());
        Assert.Contains("a GroupBy by a constant or an empty key", refused.Message);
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

    private const string TwoGroups = """{"totalSize":2,"done":true,"records":[{"g0":"001A"},{"g0":"001B"}]}""";

    /// <summary>A client whose groups' query returns <paramref name="groups"/>, and whose Composite requests are recorded and answered.</summary>
    private static (ISalesforceClient Client, List<List<string>> Composites) HttpClient(
        string groups, Func<string, (int Status, string Body)> respond, bool sync = false)
    {
        var client = sync ? Substitute.For<ISalesforceClient, ISalesforceSyncClient>() : Substitute.For<ISalesforceClient>();
        var composites = new List<List<string>>();
        IReadOnlyList<SalesforceCompositeSubresponse> Composite(NSubstitute.Core.CallInfo call)
        {
            var subrequests = call.Arg<IReadOnlyList<SalesforceCompositeSubrequest>>();
            composites.Add(subrequests.Select(r => Uri.UnescapeDataString(r.Url[(r.Url.IndexOf("?q=", StringComparison.Ordinal) + 3)..])).ToList());
            return subrequests.Select((r, i) =>
            {
                var (status, body) = respond(composites[^1][i]);
                return new SalesforceCompositeSubresponse(r.ReferenceId, status, JsonDocument.Parse(body).RootElement.Clone());
            }).ToList();
        }

        SalesforceQueryResult Groups() => JsonSerializer.Deserialize<SalesforceQueryResult>(groups)!;
        if (sync)
        {
            var syncClient = (ISalesforceSyncClient)client;
            syncClient.SupportsSynchronousIO.Returns(true);
            syncClient.ExecuteSoql(default!).ReturnsForAnyArgs(_ => Groups());
            syncClient.ExecuteComposite(default!, false).ReturnsForAnyArgs(Composite);
        }
        else
        {
            client.ExecuteSoqlAsync(default!).ReturnsForAnyArgs(_ => Groups());
            client.ExecuteCompositeAsync(default!, false).ReturnsForAnyArgs(Composite);
        }

        return (client, composites);
    }

    private CrmContext CreateContext(ISalesforceClient client)
        => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(client).LogTo(_log.Add, LogLevel.Information).Options);

    private static (int, string) Counts(string soql)
        => (200, soql.Contains("IsWon = TRUE")
            ? """{"totalSize":1,"done":true,"records":[{"g0":"001A","a1":3}]}"""
            // A page and its rest, fetched as any query's.
            : """{"totalSize":2,"done":false,"nextRecordsUrl":"/next","records":[{"g0":"001A","a2":5}]}""");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Queries_too_long_for_the_URL_are_sent_in_the_body(bool async)
    {
        var (client, composites) = HttpClient(TwoGroups, soql => (200, soql.Contains("IsWon = TRUE") ? """{"totalSize":1,"done":true,"records":[{"g0":"001A","a1":3}]}"""
            : soql.Contains("Amount > 1000") ? """{"totalSize":1,"done":true,"records":[{"g0":"001B","a2":7}]}"""
            : TwoGroups), sync: !async);
        await using var context = CreateContext(client);
        var ids = Enumerable.Range(0, 1200).Select(i => $"001{i:D15}").ToList();

        var query = context.Opportunities.Where(o => ids.Contains(o.AccountId!)).GroupBy(o => o.AccountId)
            .Select(g => new { g.Key, Won = g.Count(o => o.IsWon), Big = g.Count(o => o.Amount > 1000) });
        var groups = async ? await query.ToListAsync() : query.ToList();

        Assert.Equal([("001A", 3, 0), ("001B", 0, 7)], groups.Select(g => (g.Key!, g.Won, g.Big)));
        // The groups' query, then the conditions' together: none in a URL, none split (a group's rows could be in several parts).
        Assert.Equal([1, 2], composites.Select(c => c.Count));
        Assert.All(composites.SelectMany(c => c), q => Assert.True(q.Length > 15_000));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_conditions_queries_are_sent_together_in_a_Composite_request(bool async)
    {
        var (client, composites) = HttpClient(TwoGroups, Counts, sync: !async);
        var rest = JsonSerializer.Deserialize<SalesforceQueryResult>("""{"totalSize":2,"done":true,"records":[{"g0":"001B","a2":7}]}""")!;
        client.GetNextRecordsAsync("/next", Arg.Any<CancellationToken>()).Returns(rest);
        (client as ISalesforceSyncClient)?.GetNextRecords("/next", Arg.Any<CancellationToken>()).Returns(rest);
        await using var context = CreateContext(client);
        using var cancellation = new CancellationTokenSource();

        var query = context.Opportunities.GroupBy(o => o.AccountId)
            .Select(g => new { g.Key, Won = g.Count(o => o.IsWon), Big = g.Count(o => o.Amount > 1000) });
        var groups = async ? await query.ToListAsync(cancellation.Token) : query.ToList();

        Assert.Equal([("001A", 3, 5), ("001B", 0, 7)], groups.Select(g => (g.Key!, g.Won, g.Big)));
        Assert.Equal(
            [
                "SELECT AccountId g0, COUNT(Id) a1 FROM Opportunity WHERE (IsWon = TRUE) GROUP BY AccountId",
                "SELECT AccountId g0, COUNT(Id) a2 FROM Opportunity WHERE (Amount > 1000) GROUP BY AccountId"
            ],
            Assert.Single(composites));
        if (async)
        {
            await client.Received(1).ExecuteSoqlAsync(Arg.Any<string>(), cancellation.Token);
            await client.Received(1).ExecuteCompositeAsync(Arg.Any<IReadOnlyList<SalesforceCompositeSubrequest>>(), false, cancellation.Token);
        }
        else
        {
            // Synchronous I/O only.
            await client.DidNotReceiveWithAnyArgs().ExecuteSoqlAsync(default!);
            await client.DidNotReceiveWithAnyArgs().ExecuteCompositeAsync(default!);
        }

        // Each is logged, as part of the batch.
        Assert.Equal(3, Queries().Count);
        Assert.Equal(2, _log.Count(l => l.Contains("(batch of 2) SELECT", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task One_condition_s_query_is_sent_by_itself()
    {
        var (client, composites) = HttpClient(TwoGroups, Counts);
        await using var context = CreateContext(client);

        await context.Opportunities.GroupBy(o => o.AccountId)
            .Select(g => new { g.Key, Won = g.Count(o => o.IsWon), WonAmount = g.Sum(o => o.IsWon ? o.Amount : 0) }).ToListAsync();

        Assert.Empty(composites);
        await client.ReceivedWithAnyArgs(2).ExecuteSoqlAsync(default!);
    }

    [Fact]
    public async Task Conditions_queries_split_by_a_long_key_list_are_sent_5_per_request()
    {
        // 700 keys of 18 characters: 3 lists of keys for each of the 2 conditions.
        var keys = Enumerable.Range(0, 700).Select(i => $"001{i:D15}").ToList();
        var groups = JsonSerializer.Serialize(new { totalSize = 700, done = true, records = keys.Select(k => new { g0 = k }) });
        var (client, composites) = HttpClient(groups, soql =>
        {
            var alias = soql.Contains("IsWon = TRUE") ? "a1" : "a2";
            var records = keys.Where(soql.Contains).Select(k => new Dictionary<string, object> { ["g0"] = k, [alias] = alias == "a1" ? 1 : 2 }).ToList();
            return (200, JsonSerializer.Serialize(new { totalSize = records.Count, done = true, records }));
        });
        await using var context = CreateContext(client);

        var page = await context.Opportunities.GroupBy(o => o.AccountId)
            .Select(g => new { g.Key, Won = g.Count(o => o.IsWon), Big = g.Count(o => o.Amount > 1000) })
            .OrderBy(x => x.Key).Take(700).ToListAsync();

        Assert.Equal(keys.Select(k => (k, 1, 2)), page.Select(g => (g.Key!, g.Won, g.Big)));
        Assert.Equal([5, 1], composites.Select(c => c.Count));
        Assert.All(composites.SelectMany(c => c), q => Assert.Contains("AccountId IN ('", q));
    }

    [Fact]
    public async Task A_condition_s_query_of_too_many_groups_says_what_to_do()
    {
        var (client, _) = HttpClient(TwoGroups, soql => soql.Contains("Amount > 1000")
            ? (400, """[{"errorCode":"EXCEEDED_ID_LIMIT","message":"Aggregate query does not support queryMore(), use LIMIT to restrict the results to a single batch"}]""")
            : Counts(soql));
        await using var context = CreateContext(client);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Opportunities.GroupBy(o => o.AccountId)
            .Select(g => new { g.Key, Won = g.Count(o => o.IsWon), Big = g.Count(o => o.Amount > 1000) }).ToListAsync());

        Assert.Contains("over 2,000", error.Message);
        Assert.Contains("WHERE (Amount > 1000)", error.Message);
        Assert.Contains("page the groups (Take)", error.Message);
        Assert.Equal("EXCEEDED_ID_LIMIT", Assert.IsType<SalesforceApiException>(error.InnerException).ErrorCode);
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
        public double? Score { get; set; }
    }
}
