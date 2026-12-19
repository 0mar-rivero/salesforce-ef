using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.Salesforce.Rest;
using Microsoft.Extensions.Logging;
using Sussman.EntityFrameworkCore.Salesforce.Testing;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>
/// Filters and orderings of the rows by aggregates of their children (<c>Where(a =&gt; a.Contacts.Count &gt; 1)</c>,
/// <c>OrderByDescending(a =&gt; a.Contacts.Count)</c>), which SOQL can't express: a count compared with 0 or 1 is a
/// semi-join (<c>Any</c>), other aggregates are read with the rows and applied on the client, when nothing pages the rows
/// after them.
/// </summary>
public class SalesforceChildAggregateFilterTests
{
    private readonly InMemorySalesforceOrg _org = new();
    private readonly List<string> _log = [];

    private CrmContext CreateContext(bool tracking = true)
    {
        var builder = new DbContextOptionsBuilder<CrmContext>().UseSalesforceInMemory(_org).LogTo(_log.Add, LogLevel.Information);
        if (!tracking)
        {
            builder.UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking);
        }

        return new CrmContext(builder.Options);
    }

    private IReadOnlyList<string> Queries() => _log.Where(l => l.Contains("SELECT", StringComparison.Ordinal)).Select(Soql).ToList();

    private static string Soql(string line)
        => System.Text.RegularExpressions.Regex.Replace(
            line[line.IndexOf("SELECT", StringComparison.Ordinal)..].ReplaceLineEndings("\n").Split('\n')[0].Trim(), @":\w+", "?");

    // Acme: 3 contacts (one named Smith), 2 opportunities; Beta: 1 contact; Gamma: 2 contacts (both Smith); Delta: none.
    private void Seed()
    {
        var acme = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Acme", ["Industry"] = "Tech", ["AnnualRevenue"] = 10m });
        var beta = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Beta", ["Industry"] = "Tech" });
        var gamma = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Gamma", ["Industry"] = "Retail", ["AnnualRevenue"] = 3m });
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Delta", ["Industry"] = null });
        foreach (var (name, account) in new[] { ("Doe", acme), ("Roe", acme), ("Smith", acme), ("Zed", beta), ("Smith", gamma), ("Smith", gamma) })
        {
            _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = name, ["AccountId"] = account });
        }

        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Orphan" });
        _org.Add("Opportunity", new Dictionary<string, object?> { ["Name"] = "Big", ["Amount"] = 100m, ["Probability"] = 90, ["Deadline"] = "2030-01-01T12:00:00.000+0000", ["AccountId"] = acme });
        _org.Add("Opportunity", new Dictionary<string, object?> { ["Name"] = "Small", ["Amount"] = 5m, ["Probability"] = 10, ["Deadline"] = "2029-06-01T00:00:00.000+0000", ["AccountId"] = acme });
        _org.Add("Opportunity", new Dictionary<string, object?> { ["Name"] = "Mid", ["Amount"] = 50m, ["Probability"] = 50, ["Deadline"] = "2029-01-01T00:00:00.000+0000", ["AccountId"] = beta });
    }

    [Fact]
    public async Task A_count_of_children_filters_the_rows_on_the_client()
    {
        Seed();
        await using var context = CreateContext();

        var names = await context.Accounts.Where(a => a.Contacts.Count > 1).Select(a => a.Name).ToListAsync();

        Assert.Equal(["Acme", "Gamma"], names.Order());
        Assert.Equal("SELECT Name, (SELECT Id FROM Contacts) FROM Account", Queries().Single());

        // Sync, with a condition of the children (in the subquery), and of entities.
        Assert.Equal(["Gamma"], context.Accounts.Where(a => a.Contacts.Count(c => c.LastName == "Smith") >= 2).Select(a => a.Name).ToList());
        Assert.Equal("SELECT Name, (SELECT Id FROM Contacts WHERE (LastName = 'Smith')) FROM Account", Queries()[^1]);
        var min = 3L;
        Assert.Equal(["Acme"], (await context.Accounts.Where(a => a.Contacts.LongCount() >= min).ToListAsync()).Select(a => a.Name));
        Assert.Equal(["Acme", "Beta"], context.Accounts.Where(a => a.Contacts.Where(c => c.LastName != "Smith").Count() > 0 && a.Contacts.Count < 4)
            .Select(a => a.Name).AsEnumerable().Order());
    }

    [Fact]
    public void The_other_conditions_are_sent_in_SOQL()
    {
        Seed();
        using var context = CreateContext();

        var names = context.Accounts.Where(a => a.Industry == "Tech" && a.Contacts.Count() > 2).Select(a => a.Name).ToList();
        Assert.Equal(["Acme"], names);
        Assert.Equal("SELECT Name, (SELECT Id FROM Contacts) FROM Account WHERE (Industry = 'Tech')", Queries()[^1]);

        // Filters after it too, in either order.
        names = context.Accounts.Where(a => a.Contacts.Count() > 1).Where(a => a.Industry == "Retail").Select(a => a.Name).ToList();
        Assert.Equal(["Gamma"], names);
        Assert.Equal("SELECT Name, (SELECT Id FROM Contacts) FROM Account WHERE (Industry = 'Retail')", Queries()[^1]);
    }

    [Fact]
    public void Counts_compared_with_0_or_1_are_semi_joins()
    {
        Seed();
        using var context = CreateContext();

        Assert.Equal(["Acme", "Beta", "Gamma"], context.Accounts.Where(a => a.Contacts.Count > 0).Select(a => a.Name).AsEnumerable().Order());
        Assert.Equal("SELECT Name FROM Account WHERE Id IN (SELECT AccountId FROM Contact)", Queries()[^1]);
        Assert.Equal(["Delta"], context.Accounts.Where(a => a.Contacts.Count() == 0).Select(a => a.Name).ToList());
        Assert.Equal("SELECT Name FROM Account WHERE Id NOT IN (SELECT AccountId FROM Contact)", Queries()[^1]);
        Assert.Equal(["Acme", "Gamma"], context.Accounts.Where(a => 1 <= a.Contacts.Count(c => c.LastName == "Smith")).Select(a => a.Name).AsEnumerable().Order());
        Assert.Equal("SELECT Name FROM Account WHERE Id IN (SELECT AccountId FROM Contact WHERE (LastName = 'Smith'))", Queries()[^1]);
        Assert.Equal(["Beta", "Delta"], context.Accounts.Where(a => a.Contacts.Count(c => c.LastName == "Smith") < 1).Select(a => a.Name).AsEnumerable().Order());

        // So they can be paged and counted.
        Assert.Equal(["Acme", "Beta"], context.Accounts.Where(a => a.Contacts.Count != 0).OrderBy(a => a.Name).Take(2).Select(a => a.Name).ToList());
        Assert.Equal(1, context.Accounts.Count(a => a.Contacts.Count <= 0));
    }

    [Fact]
    public void Sums_and_maxima_of_children_filter_too()
    {
        Seed();
        using var context = CreateContext();

        Assert.Equal(["Acme"], context.Accounts.Where(a => a.Opportunities.Sum(o => o.Amount) > 60m).Select(a => a.Name).ToList());
        Assert.Equal("SELECT Name, (SELECT Amount FROM Opportunities) FROM Account", Queries()[^1]);
        Assert.Equal(["Beta"], context.Accounts.Where(a => a.Opportunities.Max(o => o.Amount) == 50m).Select(a => a.Name).ToList());

        // Max of text would be compared as .NET compares it, not as Salesforce does.
        var error = Assert.Throws<InvalidOperationException>(() => context.Accounts.Where(a => a.Contacts.Max(c => c.LastName) == "Zed").ToList());
        Assert.Contains("not Max of text", error.Message);
    }

    [Fact]
    public void Min_Max_and_Average_of_no_children_are_null()
    {
        Seed();
        using var context = CreateContext();

        // Probability is an int: LINQ to objects' Max throws for a row without children; as on relational providers, it's null,
        // so a comparison with it is false (true for !=), and it sorts first.
        Assert.Equal(["Acme"], context.Accounts.Where(a => a.Opportunities.Max(o => o.Probability) > 50).Select(a => a.Name).ToList());
        Assert.Equal(["Acme", "Delta", "Gamma"], context.Accounts.Where(a => a.Opportunities.Max(o => o.Probability) != 50).Select(a => a.Name).AsEnumerable().Order());
        Assert.Equal(["Beta"], context.Accounts.Where(a => a.Opportunities.Select(o => o.Probability).Min() >= 50).Select(a => a.Name).ToList());
        Assert.Equal(["Acme", "Beta"], context.Accounts.Where(a => a.Opportunities.Average(o => o.Probability) == 50).Select(a => a.Name).AsEnumerable().Order());
        Assert.Equal(["Delta", "Gamma", "Acme", "Beta"],
            context.Accounts.OrderBy(a => a.Opportunities.Min(o => o.Probability)).ThenBy(a => a.Name).Select(a => a.Name).ToList());
        Assert.Equal(["Beta", "Acme", "Delta", "Gamma"],
            context.Accounts.OrderByDescending(a => a.Opportunities.Min(o => o.Probability)).ThenBy(a => a.Name).Select(a => a.Name).ToList());

        // Computed with, it would be refused rather than throw.
        Assert.Contains("Cast the value to nullable", Assert.Throws<InvalidOperationException>(
            () => context.Accounts.Where(a => a.Opportunities.Max(o => o.Probability) + 1 > 50).ToList()).Message);
        Assert.Equal(["Acme"], context.Accounts.Where(a => a.Opportunities.Max(o => (int?)o.Probability) + 1 > 51).Select(a => a.Name).ToList());
    }

    [Fact]
    public void Date_times_are_compared_in_UTC()
    {
        Seed();
        using var context = CreateContext();

        // Acme's latest is 12:00 UTC: local times an hour before and after it compare as those instants (on a machine not in UTC,
        // local ticks would put one of them on the wrong side).
        var before = new DateTime(2030, 1, 1, 11, 0, 0, DateTimeKind.Utc).ToLocalTime();
        var after = new DateTime(2030, 1, 1, 13, 0, 0, DateTimeKind.Utc).ToLocalTime();
        Assert.Equal(["Acme"], context.Accounts.Where(a => a.Opportunities.Max(o => o.Deadline) > before).Select(a => a.Name).ToList());
        Assert.Equal(["Acme", "Beta"], context.Accounts.Where(a => a.Opportunities.Max(o => o.Deadline) < after).Select(a => a.Name).AsEnumerable().Order());
        Assert.Equal(["Beta", "Acme", "Gamma"], context.Accounts.Where(a => a.Name != "Delta")
            .OrderBy(a => a.Opportunities.Max(o => (DateTime?)o.Deadline) ?? after).Select(a => a.Name).ToList());
    }

    [Fact]
    public void A_failure_evaluating_the_rows_is_logged()
    {
        Seed();
        using var context = CreateContext();
        var zero = 0;

        Assert.Throws<DivideByZeroException>(() => context.Accounts.OrderBy(a => a.Contacts.Count() / zero).ToList());
        Assert.Contains(_log, l => l.Contains("An exception occurred while iterating over the results of a query", StringComparison.Ordinal));
    }

    [Fact]
    public void Rows_are_ordered_by_a_count_of_children_on_the_client()
    {
        Seed();
        using var context = CreateContext();

        Assert.Equal(["Acme", "Gamma", "Beta", "Delta"], context.Accounts.OrderByDescending(a => a.Contacts.Count).Select(a => a.Name).ToList());
        Assert.Equal("SELECT Name, (SELECT Id FROM Contacts) FROM Account", Queries()[^1]);

        // The orderings after it are SOQL's, which the stable sort keeps among ties; an earlier ordering is replaced.
        Assert.Equal(["Gamma", "Delta", "Beta", "Acme"],
            context.Accounts.OrderBy(a => a.Industry).OrderBy(a => a.Opportunities.Count()).ThenByDescending(a => a.Name).Select(a => a.Name).ToList());
        Assert.Equal("SELECT Name, (SELECT Id FROM Opportunities) FROM Account ORDER BY Name DESC NULLS LAST", Queries()[^1]);
        Assert.Equal(["Acme", "Beta", "Delta", "Gamma"],
            context.Accounts.OrderByDescending(a => a.Opportunities.Count()).ThenBy(a => a.Contacts.Count()).ThenBy(a => a.Name).Select(a => a.Name).ToList());

        // Filtered and ordered, with a projection of the count.
        var rows = context.Accounts.Where(a => a.Contacts.Count >= 1).OrderBy(a => a.Contacts.Count).ThenBy(a => a.Name)
            .Select(a => new { a.Name, Contacts = a.Contacts.Count }).ToList();
        Assert.Equal([("Beta", 1), ("Gamma", 2), ("Acme", 3)], rows.Select(r => (r.Name, r.Contacts)));
        Assert.Equal("SELECT Name, (SELECT Id FROM Contacts) FROM Account WHERE Id IN (SELECT AccountId FROM Contact) ORDER BY Name ASC", Queries()[^1]);

        // An ordering of a field after it replaces it.
        Assert.Equal(["Acme", "Beta", "Delta", "Gamma"], context.Accounts.OrderBy(a => a.Contacts.Count).OrderBy(a => a.Name).Select(a => a.Name).ToList());
        Assert.Equal("SELECT Name FROM Account ORDER BY Name ASC", Queries()[^1]);
    }

    [Fact]
    public void Orderings_by_a_coalesce_sorted_on_the_client_are_refused_with_them()
    {
        Seed();
        using var context = CreateContext();

        // A fallback among the values (5, between Gamma's 3 and Acme's 10) is sorted on the client by another sort.
        foreach (var query in new Func<object>[]
                 {
                     () => context.Accounts.OrderBy(a => a.Contacts.Count).ThenBy(a => a.AnnualRevenue ?? 5).ToList(),
                     () => context.Accounts.Where(a => a.Contacts.Count > 1).OrderBy(a => a.AnnualRevenue ?? 5).ToList(),
                     () => context.Accounts.OrderBy(a => a.AnnualRevenue ?? 5).Where(a => a.Contacts.Count > 1).ToList(),
                 })
        {
            Assert.Contains("which doesn't combine them in one query", Assert.Throws<InvalidOperationException>(query).Message);
        }

        // A fallback below every value is the field's own order (nulls first ascending), which composes.
        Assert.Equal(["Beta", "Delta", "Gamma", "Acme"],
            context.Accounts.OrderBy(a => a.Contacts.Count > 1).ThenBy(a => a.AnnualRevenue ?? decimal.MinValue).ThenBy(a => a.Name).Select(a => a.Name).ToList());
        Assert.EndsWith("FROM Account ORDER BY AnnualRevenue ASC, Name ASC", Queries()[^1]);

        // What the message suggests.
        Assert.Equal(["Delta", "Beta", "Gamma", "Acme"], context.Accounts.Select(a => new { Account = a, Contacts = a.Contacts.Count() }).AsEnumerable()
            .OrderBy(x => x.Contacts).ThenBy(x => x.Account.AnnualRevenue ?? 5).Select(x => x.Account.Name));
    }

    [Fact]
    public void Entities_filtered_out_are_not_tracked()
    {
        Seed();
        using var context = CreateContext();

        var accounts = context.Accounts.Where(a => a.Contacts.Count() > 2).ToList();

        Assert.Equal("Acme", Assert.Single(accounts).Name);
        Assert.Single(context.ChangeTracker.Entries());
    }

    [Fact]
    public void Included_children_are_read_once()
    {
        Seed();
        using var context = CreateContext();

        var accounts = context.Accounts.Include(a => a.Contacts).Where(a => a.Contacts.Count() >= 2).OrderBy(a => a.Contacts.Count()).ToList();

        Assert.Equal([("Gamma", 2), ("Acme", 3)], accounts.Select(a => (a.Name, a.Contacts.Count)));
        Assert.DoesNotContain("Contacts), (SELECT", Queries()[^1]);
    }

    [Fact]
    public void Paging_or_counting_after_it_is_refused_saying_what_to_write()
    {
        Seed();
        using var context = CreateContext();

        foreach (var query in new Func<object>[]
                 {
                     () => context.Accounts.Where(a => a.Contacts.Count() > 1).Take(1).ToList(),
                     () => context.Accounts.Where(a => a.Contacts.Count() > 1).Skip(1).ToList(),
                     () => context.Accounts.OrderBy(a => a.Contacts.Count()).First(),
                     () => context.Accounts.Where(a => a.Contacts.Count() > 1).Count(),
                     () => context.Accounts.OrderBy(a => a.Contacts.Count()).Last(),
                     () => context.Accounts.Where(a => a.Contacts.Count() > 1).Select(a => a.Industry).Distinct().ToList(),
                     () => context.Accounts.Where(a => a.Contacts.Count() > 1).Max(a => a.Name)!,
                     () => context.Accounts.Where(a => a.Contacts.Count() > 1).GroupBy(a => a.Industry).Select(g => g.Count()).ToList(),
                 })
        {
            var error = Assert.Throws<InvalidOperationException>(query);
            Assert.Contains("only Where, OrderBy/ThenBy and Select can follow", error.Message);
        }

        // Nor as an operator's own condition, which needs the rows filtered in SOQL (EF Core makes First's and Single's a Where,
        // refused as above).
        Assert.Contains("only Where, OrderBy/ThenBy and Select can follow",
            Assert.Throws<InvalidOperationException>(() => context.Accounts.First(a => a.Contacts.Count() > 2)).Message);
        foreach (var (query, operation) in new (Func<object>, string)[]
                 {
                     (() => context.Accounts.Count(a => a.Contacts.Count() > 2), "Count, Any or All"),
                     (() => context.Accounts.Any(a => a.Contacts.Count() > 2), "Count, Any or All"),
                     (() => context.Accounts.All(a => a.Contacts.Count() > 2), "Count, Any or All"),
                     (() => context.Accounts.OrderBy(a => a.Name).Take(2).Count(a => a.Contacts.Count() > 2), "Count, Any or All"),
                     (() => context.Accounts.DefaultIfEmpty().Where(a => a.Contacts.Count() > 2).ToList(), "a Where after DefaultIfEmpty()"),
                 })
        {
            Assert.Contains($"not as the condition of {operation}", Assert.Throws<InvalidOperationException>(query).Message);
        }

        // Nor is a bulk delete or update of them (EF Core 11 reports its own message for those).
        Assert.Throws<InvalidOperationException>(() => context.Accounts.Where(a => a.Contacts.Count() > 1).ExecuteDelete());
        Assert.Throws<InvalidOperationException>(() => context.Accounts.Where(a => a.Contacts.Count() > 1).ExecuteUpdate(u => u.SetProperty(a => a.Industry, "x")));
        Assert.Equal(4, context.Accounts.Count());

        // What the message suggests: the aggregate projected, then the client; or the children grouped by parent (HAVING).
        Assert.Equal("Acme", context.Accounts.Select(a => new { Account = a, Contacts = a.Contacts.Count() }).AsEnumerable()
            .Where(x => x.Contacts > 1).OrderByDescending(x => x.Contacts).First().Account.Name);
        Assert.Equal(2, context.Contacts.GroupBy(c => c.AccountId).Where(g => g.Count() > 1).Select(g => g.Key).ToList().Count);
        Assert.EndsWith("FROM Contact GROUP BY AccountId HAVING (COUNT(Id) > 1)", Queries()[^1]);

        // A page before it is filtered and sorted on the client.
        Assert.Equal(["Gamma", "Acme"],
            context.Accounts.OrderBy(a => a.Name).Take(4).Where(a => a.Contacts.Count() > 1).OrderBy(a => a.Contacts.Count()).Select(a => a.Name).ToList());
        Assert.Equal("SELECT Name, (SELECT Id FROM Contacts) FROM Account ORDER BY Name ASC LIMIT ?", Queries()[^1]);
    }

    [Fact]
    public void What_the_client_can_not_evaluate_is_refused()
    {
        Seed();
        using var context = CreateContext();

        // Compared with a field of the row.
        Assert.Contains("not with the row's fields", Assert.Throws<InvalidOperationException>(
            () => context.Accounts.Where(a => a.Contacts.Count() > a.Name!.Length).ToList()).Message);
        Assert.Contains("not with the row's fields", Assert.Throws<InvalidOperationException>(
            () => context.Accounts.Where(a => a.Contacts.Count() > 2 || a.Name == "Beta").ToList()).Message);

        // A ThenBy of an aggregate after a field's ordering.
        Assert.Contains("order by the aggregate first", Assert.Throws<InvalidOperationException>(
            () => context.Accounts.OrderBy(a => a.Name).ThenBy(a => a.Contacts.Count()).ToList()).Message);

        // After a Select of the navigation (which EF Core applies before the Select).
        Assert.Equal(["Acme"], context.Accounts.Select(a => new { a.Name, a.Contacts }).Where(x => x.Contacts.Count() > 2).Select(x => x.Name).ToList());
    }

    [Fact]
    public async Task Every_page_of_the_children_is_counted()
    {
        // Salesforce returns a child relationship's rows in pages (done: false, with a nextRecordsUrl), which are all read.
        var client = Substitute.For<ISalesforceClient>();
        client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(JsonSerializer.Deserialize<SalesforceQueryResult>("""
            {"totalSize":2,"done":true,"records":[
              {"Name":"Acme","Contacts":{"totalSize":3,"done":false,"nextRecordsUrl":"/next-contacts","records":[{"Id":"003A"}]}},
              {"Name":"Beta","Contacts":{"totalSize":2,"done":true,"records":[{"Id":"003D"},{"Id":"003E"}]}}]}
            """)!);
        client.GetNextRecordsAsync("/next-contacts", Arg.Any<CancellationToken>()).Returns(JsonSerializer.Deserialize<SalesforceQueryResult>(
            """{"totalSize":3,"done":true,"records":[{"Id":"003B"},{"Id":"003C"}]}""")!);
        await using var context = new CrmContext(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(client).Options);

        Assert.Equal(["Acme"], await context.Accounts.Where(a => a.Contacts.Count > 2).Select(a => a.Name).ToListAsync());
        Assert.Equal(["Acme", "Beta"], await context.Accounts.OrderByDescending(a => a.Contacts.Count).Select(a => a.Name).ToListAsync());
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
        public DbSet<Contact> Contacts => Set<Contact>();
        public DbSet<Opportunity> Opportunities => Set<Opportunity>();
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? Industry { get; set; }
        public decimal? AnnualRevenue { get; set; }
        public List<Contact> Contacts { get; set; } = [];
        public List<Opportunity> Opportunities { get; set; } = [];
    }

    private class Opportunity
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public decimal? Amount { get; set; }
        public int Probability { get; set; }
        public DateTime Deadline { get; set; }
        public string? AccountId { get; set; }
        public Account? Account { get; set; }
    }

    private class Contact
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public string? AccountId { get; set; }
        public Account? Account { get; set; }
    }
}
