using Microsoft.EntityFrameworkCore;
using Sussman.EntityFrameworkCore.Salesforce.Testing;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>
/// Orderings by a <c>field ?? fallback</c> (and <c>GetValueOrDefault()</c>): SOQL's own ordering of the field when the
/// fallback sorts below or above every value (nulls first or <c>NULLS LAST</c>), otherwise sorted on the client when
/// nothing pages the rows after it, refused when something does.
/// </summary>
public class SalesforceCoalesceOrderingTests
{
    private readonly InMemorySalesforceOrg _org = new(new DateTime(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc));

    private CrmContext CreateContext(bool textOnClient = false)
        => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforceInMemory(_org, o => o.CompareTextOnClient(textOnClient)).Options);

    // The SOQL sent, with the values of its variables.
    private CrmContext CreateLoggedContext(List<string> log)
        => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforceInMemory(_org).EnableSensitiveDataLogging()
            .LogTo(m => log.Add(m), [SalesforceEventId.ExecutedQuery], Microsoft.Extensions.Logging.LogLevel.Debug).Options);

    // Big's contacts: one born on the cutoff (1990-01-01), one without a birthdate, one after.
    private void SeedMore()
    {
        var big = _org.Records("Account").Single(a => (string?)a["Name"] == "Big")["Id"];
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Nobody", ["AccountId"] = big });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Zed", ["Birthdate"] = "2001-02-03", ["AccountId"] = big });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Mid", ["Birthdate"] = "1990-01-01", ["AccountId"] = big });
    }

    private void Seed()
    {
        var acme = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Acme", ["AnnualRevenue"] = 500m, ["Industry"] = "Energy" });
        var big = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Big", ["AnnualRevenue"] = -50m, ["Industry"] = "banking" });
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Blank" });
        _org.Add("Opportunity", new Dictionary<string, object?> { ["Name"] = "a", ["Amount"] = 1m, ["Tier__c"] = 2, ["Rank__c"] = 2, ["CloseDate"] = "2026-01-10", ["AccountId"] = acme });
        _org.Add("Opportunity", new Dictionary<string, object?> { ["Name"] = "b", ["Amount"] = 20m, ["Tier__c"] = 0, ["Rank__c"] = 0, ["CloseDate"] = "2026-03-01", ["AccountId"] = acme });
        _org.Add("Opportunity", new Dictionary<string, object?> { ["Name"] = "c", ["Amount"] = null, ["Tier__c"] = null, ["CloseDate"] = null, ["AccountId"] = big });
        _org.Add("Opportunity", new Dictionary<string, object?> { ["Name"] = "d", ["Amount"] = 300m, ["Tier__c"] = 1, ["Rank__c"] = 1, ["CloseDate"] = "2027-01-01", ["AccountId"] = big });
        _org.Add("Opportunity", new Dictionary<string, object?> { ["Name"] = "e", ["Amount"] = null, ["CloseDate"] = "2025-01-01", ["AccountId"] = acme });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Old", ["Birthdate"] = "1980-05-01", ["Title"] = "CEO", ["LastSeen"] = "2026-03-01T10:00:00.000+0000", ["AccountId"] = acme });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Unknown", ["Title"] = "VP", ["AccountId"] = acme });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Young", ["Birthdate"] = "1995-07-04", ["LastSeen"] = "2025-06-01T10:00:00.000+0000", ["AccountId"] = acme });
    }

    [Fact]
    public async Task A_fallback_below_every_value_is_the_fields_ordering()
    {
        Seed();
        await using var context = CreateContext();

        // Salesforce saves blank text as null, so "" sorts below every value: nulls first ascending, last descending.
        var text = context.Accounts.OrderBy(a => a.Industry ?? "").ThenBy(a => a.Name).Select(a => a.Name);
        Assert.Equal("SELECT Name FROM Account ORDER BY Industry ASC, Name ASC", text.ToQueryString());
        Assert.Equal(["Blank", "Big", "Acme"], await text.ToListAsync());
        var descending = context.Accounts.OrderByDescending(a => a.Industry ?? "").Select(a => a.Name);
        Assert.Equal("SELECT Name FROM Account ORDER BY Industry DESC NULLS LAST", descending.ToQueryString());
        Assert.Equal(["Acme", "Big", "Blank"], await descending.ToListAsync());

        // string.Empty is a variable to EF Core: text isn't sorted on the client without CompareTextOnClient(), so its value
        // decides when the query runs.
        var empty = context.Accounts.OrderBy(a => a.Industry ?? string.Empty).ThenBy(a => a.Name).Select(a => a.Name);
        Assert.Equal(["Blank", "Big", "Acme"], await empty.ToListAsync());
        Assert.Equal(["Blank", "Big"], await empty.Take(2).ToListAsync());

        // Numbers of 18 digits or more, dates before 1700: also paged.
        var amount = context.Opportunities.OrderBy(o => o.Amount ?? decimal.MinValue).ThenBy(o => o.Name).Select(o => o.Name);
        Assert.Equal("SELECT Name FROM Opportunity ORDER BY Amount ASC, Name ASC", amount.ToQueryString());
        Assert.Equal(["c", "e", "a", "b", "d"], await amount.ToListAsync());
        Assert.Equal(["c", "e"], await amount.Take(2).ToListAsync());
        // A date is a variable to EF Core (new DateOnly(...), DateTime.MinValue): sorted on the client, or paged with SOQL's
        // ordering decided with its value when the query runs.
        var date = context.Opportunities.OrderBy(o => o.CloseDate ?? new DateOnly(1, 1, 1)).ThenBy(o => o.Name).Select(o => o.Name);
        Assert.Equal("SELECT Name, CloseDate FROM Opportunity ORDER BY Name ASC", date.ToQueryString());
        Assert.Equal(["c", "e", "a", "b", "d"], await date.ToListAsync());
        Assert.Equal("c", await date.FirstAsync());
        Assert.Equal(["c", "e"], await context.Opportunities.OrderBy(o => o.CloseDate ?? DateOnly.MinValue).ThenBy(o => o.Name).Take(2).Select(o => o.Name).ToListAsync());
    }

    [Fact]
    public async Task A_fallback_above_every_value_sorts_nulls_last()
    {
        Seed();
        await using var context = CreateContext();

        var amount = context.Opportunities.OrderBy(o => o.Amount ?? decimal.MaxValue).ThenBy(o => o.Name).Select(o => o.Name);
        Assert.Equal("SELECT Name FROM Opportunity ORDER BY Amount ASC NULLS LAST, Name ASC", amount.ToQueryString());
        Assert.Equal(["a", "b", "d", "c", "e"], await amount.ToListAsync());
        // Reversed for Last, the nulls stay the highest.
        Assert.Equal("e", await amount.LastAsync());

        var descending = context.Opportunities.OrderByDescending(o => o.CloseDate ?? new DateOnly(9999, 12, 31)).ThenBy(o => o.Name).Select(o => o.Name);
        Assert.Equal(["c", "d", "b", "a", "e"], await descending.ToListAsync());
        Assert.Equal(["c", "d"], await descending.Take(2).ToListAsync());
        Assert.Equal("e", await descending.LastAsync());

        // A parent's field, and long.MaxValue for a whole number.
        var parent = context.Opportunities.OrderBy(o => o.Account!.AnnualRevenue ?? decimal.MaxValue).ThenBy(o => o.Name).Select(o => o.Name);
        Assert.Equal("SELECT Name FROM Opportunity ORDER BY Account.AnnualRevenue ASC NULLS LAST, Name ASC", parent.ToQueryString());
        Assert.Equal(["c", "d", "a", "b", "e"], await parent.ToListAsync());
        Assert.Equal("SELECT Name FROM Opportunity ORDER BY Rank__c ASC NULLS LAST", context.Opportunities.OrderBy(o => o.Rank ?? long.MaxValue).Select(o => o.Name).ToQueryString());
    }

    [Fact]
    public async Task Another_fallback_is_sorted_on_the_client()
    {
        Seed();
        await using var context = CreateContext();

        // 0 sorts among the amounts: the rows are read and sorted on the client.
        var zero = context.Opportunities.OrderBy(o => o.Amount ?? 0).Select(o => o.Name);
        Assert.Equal("SELECT Name, Amount FROM Opportunity", zero.ToQueryString());
        var sorted = await zero.ToListAsync();
        Assert.Equal(["a", "b", "d"], sorted[2..]);
        Assert.Equal(["c", "e"], sorted[..2].Order());

        // Ties: a null (20) and a 20 are tied, in the following ordering's order, sent as SOQL's ORDER BY.
        var tied = context.Opportunities.OrderBy(o => o.Amount ?? 20).ThenByDescending(o => o.Name).Select(o => o.Name);
        Assert.Equal("SELECT Name, Amount FROM Opportunity ORDER BY Name DESC NULLS LAST", tied.ToQueryString());
        Assert.Equal(["a", "e", "c", "b", "d"], await tied.ToListAsync());
        Assert.Equal(["a", "e", "c", "b", "d"], tied.ToList());

        // GetValueOrDefault(), descending, and a variable read when the query runs.
        Assert.Equal(["d", "b", "a", "c", "e"], await context.Opportunities.OrderByDescending(o => o.Amount.GetValueOrDefault()).ThenBy(o => o.Name).Select(o => o.Name).ToListAsync());
        var fallback = 100m;
        var variable = context.Opportunities.OrderBy(o => o.Amount ?? fallback).ThenBy(o => o.Name).Select(o => o.Name);
        Assert.Equal(["a", "b", "c", "e", "d"], await variable.ToListAsync());
        fallback = 500m;
        Assert.Equal(["a", "b", "d", "c", "e"], await variable.ToListAsync());

        // Entities, tracked.
        var entities = await context.Opportunities.OrderBy(o => o.Amount ?? 10).ThenBy(o => o.Name).ToListAsync();
        Assert.Equal(["a", "c", "e", "b", "d"], entities.Select(o => o.Name));
        Assert.Equal(5, context.ChangeTracker.Entries().Count());

        // A date/time-less date, and the counts and Single that don't need the order.
        Assert.Equal(["e", "a", "b", "c", "d"], await context.Opportunities.OrderBy(o => o.CloseDate ?? new DateOnly(2026, 6, 1)).Select(o => o.Name).ToListAsync());
        Assert.Equal(5, await context.Opportunities.OrderBy(o => o.Amount ?? 0).CountAsync());
        Assert.Equal("c", await context.Opportunities.Where(o => o.Name == "c").OrderBy(o => o.Amount ?? 0).Select(o => o.Name).SingleAsync());
    }

    [Fact]
    public async Task A_ThenBy_by_a_coalesce_is_sorted_within_the_rows_the_orderings_before_it_tie()
    {
        Seed();
        await using var context = CreateContext();

        var query = context.Opportunities.OrderBy(o => o.AccountId).ThenByDescending(o => o.Amount ?? 25).ThenBy(o => o.Name).Select(o => new { o.AccountId, o.Name });
        Assert.Equal("SELECT AccountId, Name, Amount FROM Opportunity ORDER BY AccountId ASC, Name ASC", query.ToQueryString());
        var rows = await query.ToListAsync();
        var acme = rows[0].AccountId;
        Assert.Equal(["e", "b", "a", "d", "c"], rows.Select(r => r.Name));
        Assert.All(rows.Take(3), r => Assert.Equal(acme, r.AccountId));

        // Text before it needs CompareTextOnClient (its ties are told as Salesforce orders text).
        var text = Assert.Throws<InvalidOperationException>(() => context.Opportunities.OrderBy(o => o.Account!.Name).ThenBy(o => o.Amount ?? 0).ToQueryString());
        Assert.Contains("the ordering before it", text.Message);
    }

    [Fact]
    public async Task Text_fallbacks_are_sorted_on_the_client_with_CompareTextOnClient()
    {
        Seed();
        await using (var context = CreateContext())
        {
            var error = Assert.Throws<InvalidOperationException>(() => context.Accounts.OrderBy(a => a.Industry ?? "Media").ToQueryString());
            Assert.Contains("CompareTextOnClient()", error.Message);
        }

        await using var onClient = CreateContext(textOnClient: true);
        // Ignoring case, as Salesforce orders text: banking, Energy, Media.
        Assert.Equal(["Big", "Acme", "Blank"], await onClient.Accounts.OrderBy(a => a.Industry ?? "Media").Select(a => a.Name).ToListAsync());
    }

    [Fact]
    public void A_page_after_a_client_sort_fails_translation()
    {
        using var context = CreateContext();
        var ordered = context.Opportunities.OrderBy(o => o.Amount ?? 0);

        foreach (var paged in new Func<object?>[]
                 {
                     () => ordered.Take(3).ToList(), () => ordered.Skip(1).ToList(), () => ordered.First(), () => ordered.LastOrDefault(),
                     () => ordered.ElementAt(1), () => ordered.ThenBy(o => o.Name).FirstOrDefault()
                 })
        {
            var error = Assert.Throws<InvalidOperationException>(paged);
            Assert.Contains("could not be translated", error.Message);
            Assert.Contains("Skip, Take, First, Last or ElementAt can't follow", error.Message);
            Assert.Contains("Order by the field itself", error.Message);
        }
    }

    [Fact]
    public async Task Children_order_by_a_fallback_below_or_above_every_value_in_SOQL()
    {
        Seed();
        await using var context = CreateContext();

        var lowest = context.Accounts.Where(a => a.Name == "Acme")
            .Select(a => a.Contacts.OrderBy(c => c.Birthdate ?? DateOnly.MinValue).Select(c => c.LastName).ToList());
        Assert.Equal(["Unknown", "Old", "Young"], await lowest.SingleAsync());
        Assert.Equal(["Old", "Young", "Unknown"], await context.Accounts.Where(a => a.Name == "Acme")
            .Select(a => a.Contacts.OrderBy(c => c.Birthdate ?? DateOnly.MaxValue).Select(c => c.LastName).ToList()).SingleAsync());
        var text = context.Accounts.Select(a => a.Contacts.OrderBy(c => c.Title ?? "").Select(c => c.LastName).ToList());
        Assert.Equal("SELECT (SELECT LastName FROM Contacts ORDER BY Title ASC) FROM Account", text.ToQueryString());

        // A variable's value below or above every value: SOQL's ordering, with its nulls first or last, and its LIMIT.
        var log = new List<string>();
        await using var logged = CreateLoggedContext(log);
        var max = DateOnly.MaxValue;
        Assert.Equal(["Young"], await logged.Accounts.Where(a => a.Name == "Acme")
            .Select(a => a.Contacts.OrderBy(c => c.Birthdate ?? max).Skip(1).Take(1).Select(c => c.LastName).ToList()).SingleAsync());
        Assert.Contains("SELECT (SELECT LastName, Birthdate FROM Contacts ORDER BY Birthdate ASC NULLS LAST LIMIT 2) FROM Account", Assert.Single(log));
    }

    [Fact]
    public async Task Children_order_by_a_fallback_among_the_values_on_the_client()
    {
        Seed();
        SeedMore();
        await using var context = CreateContext();
        var cutoff = new DateOnly(1990, 1, 1);

        // A variable's value among the values (also a constant, or EF Core's parameter of new DateOnly(...)): each parent's
        // children sorted on the client, stably, as LINQ sorts them.
        var byDate = context.Accounts.OrderBy(a => a.Name)
            .Select(a => a.Contacts.OrderBy(c => c.Birthdate ?? cutoff).ThenBy(c => c.LastName).Select(c => c.LastName).ToList());
        Assert.Equal([["Old", "Unknown", "Young"], ["Mid", "Nobody", "Zed"], []], await byDate.ToListAsync());
        Assert.Equal([["Young", "Unknown", "Old"], ["Zed", "Nobody", "Mid"], []], await context.Accounts.OrderBy(a => a.Name)
            .Select(a => a.Contacts.OrderByDescending(c => c.Birthdate ?? cutoff).ThenByDescending(c => c.LastName).Select(c => c.LastName).ToList()).ToListAsync());
        Assert.Equal([["Old", "Unknown", "Young"], ["Mid", "Nobody", "Zed"], []], await context.Accounts.OrderBy(a => a.Name)
            .Select(a => a.Contacts.OrderBy(c => c.Birthdate ?? new DateOnly(1990, 1, 1)).ThenBy(c => c.LastName).Select(c => c.LastName).ToList()).ToListAsync());

        // An ordering before it: the children it ties, sorted.
        Assert.Equal([["Mid", "Nobody", "Zed"]], await context.Accounts.Where(a => a.Name == "Big")
            .Select(a => a.Contacts.OrderBy(c => c.AccountId).ThenBy(c => c.Birthdate ?? cutoff).ThenBy(c => c.LastName).Select(c => c.LastName).ToList()).ToListAsync());

        // The entities, included or projected, and the ordering's field not selected.
        var contacts = await context.Accounts.Where(a => a.Name == "Acme").Select(a => a.Contacts.OrderBy(c => c.Birthdate ?? cutoff).ToList()).SingleAsync();
        Assert.Equal(["Old", "Unknown", "Young"], contacts.Select(c => c.LastName));
        await using var other = CreateContext();
        var included = await other.Accounts.Include(a => a.Contacts.OrderByDescending(c => c.Birthdate ?? cutoff)).SingleAsync(a => a.Name == "Acme");
        Assert.Equal(["Young", "Unknown", "Old"], included.Contacts.Select(c => c.LastName));
    }

    [Fact]
    public async Task Children_paged_after_a_client_sorted_ordering_are_paged_on_the_client()
    {
        Seed();
        SeedMore();
        var log = new List<string>();
        await using var context = CreateLoggedContext(log);
        var cutoff = new DateOnly(1990, 1, 1);

        var page = await context.Accounts.Where(a => a.Name == "Acme")
            .Select(a => a.Contacts.OrderBy(c => c.Birthdate ?? cutoff).Skip(1).Take(1).Select(c => c.LastName).ToList()).SingleAsync();
        Assert.Equal(["Unknown"], page);
        // Every child read, in no order (sorted on the client), without the LIMIT the page would have had.
        Assert.Contains("(SELECT LastName, Birthdate FROM Contacts)", Assert.Single(log));

        var taken = await context.Accounts.OrderBy(a => a.Name)
            .Select(a => a.Contacts.OrderByDescending(c => c.Birthdate ?? cutoff).ThenBy(c => c.LastName).Take(2).Select(c => c.LastName).ToList()).ToListAsync();
        Assert.Equal([["Young", "Unknown"], ["Zed", "Mid"], []], taken);

        // Values computed from the page.
        Assert.Equal(new DateOnly(1980, 5, 1), await context.Accounts.Where(a => a.Name == "Acme")
            .Select(a => a.Contacts.OrderBy(c => c.Birthdate ?? cutoff).Take(2).Max(c => c.Birthdate)).SingleAsync());

        // One child: First, Last, ElementAt; Single doesn't need the order.
        var first = await context.Accounts.OrderBy(a => a.Name).Select(a => new
        {
            First = a.Contacts.OrderBy(c => c.Birthdate ?? cutoff).ThenBy(c => c.LastName).Select(c => c.LastName).FirstOrDefault(),
            Last = a.Contacts.OrderBy(c => c.Birthdate ?? cutoff).ThenBy(c => c.LastName).Select(c => c.LastName).LastOrDefault()
        }).ToListAsync();
        Assert.Equal([("Old", "Young"), ("Mid", "Zed"), (null, null)], first.Select(r => (r.First, r.Last)));
        Assert.Equal("Unknown", await context.Accounts.Where(a => a.Name == "Acme")
            .Select(a => a.Contacts.OrderBy(c => c.Birthdate ?? cutoff).Select(c => c.LastName).ElementAt(1)).SingleAsync());
        Assert.Equal("Old", await context.Accounts.Where(a => a.Name == "Acme")
            .Select(a => a.Contacts.Where(c => c.LastName == "Old").OrderBy(c => c.Birthdate ?? cutoff).Select(c => c.LastName).Single()).SingleAsync());
    }

    [Fact]
    public async Task A_child_read_ordered_by_a_coalesce_merges_with_other_reads_of_the_relationship()
    {
        Seed();
        SeedMore();
        var cutoff = new DateOnly(1990, 1, 1);
        await using (var context = CreateContext())
        {
            // Another order first: the ?? read sorts every child on the client.
            var both = await context.Accounts.Where(a => a.Name == "Big").Select(a => new
            {
                Count = a.Contacts.Count(),
                ByDate = a.Contacts.OrderBy(c => c.Birthdate).Select(c => c.LastName).ToList(),
                ByCutoff = a.Contacts.OrderByDescending(c => c.Birthdate ?? cutoff).Take(1).Select(c => c.LastName).ToList()
            }).SingleAsync();
            Assert.Equal(3, both.Count);
            Assert.Equal(["Nobody", "Mid", "Zed"], both.ByDate);
            Assert.Equal(["Zed"], both.ByCutoff);

            // The same order twice.
            var twice = await context.Accounts.Where(a => a.Name == "Acme").Select(a => new
            {
                Top = a.Contacts.OrderBy(c => c.Birthdate ?? cutoff).Select(c => c.LastName).First(),
                All = a.Contacts.OrderBy(c => c.Birthdate ?? cutoff).Select(c => c.LastName).ToList()
            }).SingleAsync();
            Assert.Equal("Old", twice.Top);
            Assert.Equal(["Old", "Unknown", "Young"], twice.All);
        }

        // The ?? read first: the other read in another order sorts on the client too (text with CompareTextOnClient()).
        await using (var context = CreateContext(textOnClient: true))
        {
            var both = await context.Accounts.Where(a => a.Name == "Big").Select(a => new
            {
                ByCutoff = a.Contacts.OrderBy(c => c.Birthdate ?? cutoff).ThenByDescending(c => c.LastName).Select(c => c.LastName).ToList(),
                ByName = a.Contacts.OrderBy(c => c.LastName).Select(c => c.LastName).ToList()
            }).SingleAsync();
            Assert.Equal(["Nobody", "Mid", "Zed"], both.ByCutoff);
            Assert.Equal(["Mid", "Nobody", "Zed"], both.ByName);
        }

        await using (var context = CreateContext())
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Accounts.Select(a => new
            {
                ByCutoff = a.Contacts.OrderBy(c => c.Birthdate ?? cutoff).Select(c => c.LastName).ToList(),
                ByName = a.Contacts.OrderBy(c => c.LastName).Select(c => c.LastName).ToList()
            }).ToListAsync());
            Assert.Contains("only once in a query", error.Message);
            Assert.Contains("Here the ordering by LastName isn't", error.Message);
        }
    }

    [Fact]
    public async Task Children_the_client_cant_sort_by_a_coalesce_are_refused()
    {
        Seed();
        await using var context = CreateContext();

        // Text is sorted on the client only with CompareTextOnClient(): a constant is refused as it's translated, a variable
        // when the query runs (unless its value is below or above every value).
        var constant = Assert.Throws<InvalidOperationException>(() => context.Accounts.Select(a => a.Contacts.OrderBy(c => c.Title ?? "M").ToList()).ToList());
        Assert.Contains("('Title ?? \"M\"')", constant.Message);
        Assert.Contains("CompareTextOnClient()", constant.Message);
        var title = "M";
        var variable = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Accounts.Select(a => a.Contacts.OrderBy(c => c.Title ?? title).Select(c => c.LastName).ToList()).ToListAsync());
        Assert.Contains("with its value (\"M\")", variable.Message);

        await using var textOnClient = CreateContext(textOnClient: true);
        Assert.Equal(["Old", "Young", "Unknown"], await textOnClient.Accounts.Where(a => a.Name == "Acme")
            .Select(a => a.Contacts.OrderBy(c => c.Title ?? "M").ThenBy(c => c.LastName).Select(c => c.LastName).ToList()).SingleAsync());
        Assert.Equal(["Old", "Young", "Unknown"], await textOnClient.Accounts.Where(a => a.Name == "Acme")
            .Select(a => a.Contacts.OrderBy(c => c.Title ?? title).ThenBy(c => c.LastName).Select(c => c.LastName).ToList()).SingleAsync());
    }

    [Fact]
    public async Task Single_after_a_page_of_a_client_sorted_ordering_keeps_the_ordering()
    {
        Seed();
        await using var context = CreateContext();
        var cutoff = new DateOnly(1990, 1, 1);

        // Children: the sorted children's page (Old, Unknown, Young; descending the other way), not a page of unsorted ones.
        Assert.Equal("Young", await context.Accounts.Where(a => a.Name == "Acme")
            .Select(a => a.Contacts.OrderBy(c => c.Birthdate ?? cutoff).Skip(2).Select(c => c.LastName).SingleOrDefault()).SingleAsync());
        Assert.Equal("Old", await context.Accounts.Where(a => a.Name == "Acme")
            .Select(a => a.Contacts.OrderByDescending(c => c.Birthdate ?? cutoff).Skip(2).Select(c => c.LastName).Single()).SingleAsync());

        // Top-level: the page is SOQL's, so the ordering is sent (a variable below or above every value) or refused when it runs.
        var max = decimal.MaxValue;
        Assert.Equal("Acme", await context.Accounts.Where(a => a.Name != "Big").OrderByDescending(a => a.AnnualRevenue ?? max).Skip(1).Select(a => a.Name).SingleOrDefaultAsync());
        var among = 5m;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            context.Accounts.Where(a => a.Name != "Big").OrderBy(a => a.AnnualRevenue ?? among).Skip(1).Select(a => a.Name).SingleOrDefaultAsync());
        Assert.Contains("with its value (5)", error.Message);
    }

    [Fact]
    public async Task Other_subqueries_ordered_by_a_coalesce_are_refused_or_need_no_order()
    {
        Seed();
        await using var context = CreateContext(textOnClient: true);

        // A semi-join doesn't need the order; paged, it's refused (SOQL can't page one), as is a SelectMany's page.
        Assert.Equal(["Acme"], await context.Accounts
            .Where(a => context.Contacts.OrderBy(c => c.Title ?? "M").Select(c => c.AccountId).Contains(a.Id)).Select(a => a.Name).ToListAsync());
        Assert.Contains("which SOQL can't page", (await Assert.ThrowsAsync<InvalidOperationException>(() => context.Accounts
            .Where(a => a.Contacts.OrderBy(c => c.Title ?? "M").Take(1).Any(c => c.LastName == "Old")).Select(a => a.Name).ToListAsync())).Message);
        Assert.Contains("SelectMany over a child relationship", (await Assert.ThrowsAsync<InvalidOperationException>(() => context.Accounts
            .SelectMany(a => a.Contacts.OrderBy(c => c.Title ?? "M").Take(1)).Select(c => c.LastName).ToListAsync())).Message);

        // A correlated query of the children is their child relationship, sorted and paged on the client.
        Assert.Equal([["Old"], [], []], await context.Accounts.OrderBy(a => a.Name)
            .Select(a => context.Contacts.Where(c => c.AccountId == a.Id).OrderBy(c => c.Title ?? "M").Take(1).Select(c => c.LastName).ToList()).ToListAsync());
        Assert.Equal([2, 0, 0], await context.Accounts.OrderBy(a => a.Name).Select(a => a.Contacts.OrderBy(c => c.Title ?? "M").Skip(1).Count()).ToListAsync());
    }

    [Fact]
    public async Task A_child_coalesce_is_compared_in_its_own_type_and_shown_as_sent()
    {
        Seed();
        await using var context = CreateContext(textOnClient: true);

        // A date/time cast to DateTimeOffset (was an InvalidCastException): Young (2025-06), Unknown (null, 2026-01-01), Old (2026-03).
        var offset = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal(["Young", "Unknown", "Old"], await context.Accounts.Where(a => a.Name == "Acme")
            .Select(a => a.Contacts.OrderBy(c => (DateTimeOffset?)c.LastSeen ?? offset).Select(c => c.LastName).ToList()).SingleAsync());

        // ToQueryString shows what's sent: a constant's ordering left out with the LIMIT; a variable's as written.
        Assert.Equal("SELECT (SELECT LastName, Title FROM Contacts) FROM Account",
            context.Accounts.Select(a => a.Contacts.OrderBy(c => c.Title ?? "M").Take(2).Select(c => c.LastName).ToList()).ToQueryString());
        var title = "M";
        Assert.Contains("ORDER BY Title ?? :title ASC LIMIT", context.Accounts.Select(a => a.Contacts.OrderBy(c => c.Title ?? title).Take(2).Select(c => c.LastName).ToList()).ToQueryString());
    }

    [Fact]
    public void Coalesces_the_client_cant_sort_fail_translation()
    {
        using var context = CreateContext();

        var otherField = Assert.Throws<InvalidOperationException>(() => context.Opportunities.OrderBy(o => o.Amount ?? o.Probability).ToQueryString());
        Assert.Contains("not by a ?? of a field with another field", otherField.Message);
        var converted = Assert.Throws<InvalidOperationException>(() => context.Opportunities.OrderBy(o => o.Tier ?? Stage.Closed).ToQueryString());
        Assert.Contains("value converter", converted.Message);
        var grouped = Assert.Throws<InvalidOperationException>(() => context.Opportunities.GroupBy(o => o.AccountId).OrderBy(g => g.Key ?? "x").Select(g => g.Key).ToQueryString());
        Assert.Contains("could not be translated", grouped.Message);
    }

    [Fact]
    public async Task The_coalesce_is_compared_in_its_own_type()
    {
        Seed();
        await using var context = CreateContext();

        // A whole number cast to decimal: the nulls' 2.5 sorts after a 2 (it isn't truncated to 2, a tie), and a variable
        // above long.MaxValue doesn't overflow.
        Assert.Equal(["b", "d", "a", "c", "e"], await context.Opportunities.OrderBy(o => (decimal?)o.Rank ?? 2.5m).ThenBy(o => o.Name).Select(o => o.Name).ToListAsync());
        var big = 50_000_000_000_000_000_000m;
        Assert.Equal(["b", "d", "a", "c", "e"], await context.Opportunities.OrderBy(o => (decimal?)o.Rank ?? big).ThenBy(o => o.Name).Select(o => o.Name).ToListAsync());

        // A nullable fallback that's null: the field's nulls, first.
        decimal? none = null;
        Assert.Equal(["c", "e", "a", "b", "d"], await context.Opportunities.OrderBy(o => o.Amount ?? none).ThenBy(o => o.Name).Select(o => o.Name).ToListAsync());
        decimal? some = 10m;
        Assert.Equal(["a", "c", "e", "b", "d"], await context.Opportunities.OrderBy(o => o.Amount ?? some).ThenBy(o => o.Name).Select(o => o.Name).ToListAsync());
    }

    [Fact]
    public async Task Operators_after_a_client_sorted_ordering_that_need_SOQL_to_order_fail_translation()
    {
        Seed();
        await using var context = CreateContext();

        foreach (var query in new Func<object?>[]
                 {
                     () => context.Accounts.OrderBy(a => a.AnnualRevenue ?? 0).Select(a => a.AnnualRevenue).Distinct().ToList(),
                     () => context.Accounts.OrderBy(a => a.AnnualRevenue ?? 0).Select(a => a.AnnualRevenue).Distinct().ToQueryString(),
                     () => context.Accounts.Where(a => a.Name == "x").OrderBy(a => a.AnnualRevenue ?? 0).DefaultIfEmpty().ToList(),
                     () => context.Accounts.OrderBy(a => a.AnnualRevenue ?? 0).GroupBy(a => a.Industry).ToList()
                 })
        {
            var error = Assert.Throws<InvalidOperationException>(query);
            Assert.Contains("could not be translated", error.Message);
            Assert.Contains("SOQL can't order by 'AnnualRevenue ?? 0'", error.Message);
        }

        // Single doesn't need the order, of a variable's either.
        var date = new DateOnly(1990, 1, 1);
        Assert.Equal("Old", await context.Contacts.OrderBy(c => c.Birthdate ?? date).Where(c => c.LastName == "Old").Select(c => c.LastName).SingleAsync());
    }

    [Fact]
    public void A_coalesce_of_a_field_Salesforce_cant_sort_by_fails_translation()
    {
        using var context = CreateContext();
        var error = Assert.Throws<InvalidOperationException>(() => context.Accounts.OrderBy(a => a.Description ?? "x").ToQueryString());
        Assert.Contains("Description", error.Message);
        Assert.Equal(
            Assert.Throws<InvalidOperationException>(() => context.Accounts.OrderBy(a => a.Description).ToQueryString()).Message.Split("Additional information: ")[1].Split(" Either rewrite")[0],
            error.Message.Split("Additional information: ")[1].Split(" Either rewrite")[0]);
    }

    [Fact]
    public async Task Ids_and_lookups_order_case_sensitively_in_the_in_memory_org_and_in_client_groups()
    {
        // Salesforce orders Ids code unit by code unit (seen in an org: ...cZAAR before ...cfAAB), not as text, whose
        // collation ignores the case of ASCII letters.
        _org.Add("Opportunity", new Dictionary<string, object?> { ["Name"] = "f", ["AccountId"] = "001g800001R4xcfAAB" });
        _org.Add("Opportunity", new Dictionary<string, object?> { ["Name"] = "z", ["AccountId"] = "001g800001R4xcZAAR" });
        await using var context = CreateContext();

        Assert.Equal(["z", "f"], await context.Opportunities.OrderBy(o => o.AccountId).Select(o => o.Name).ToListAsync());
        Assert.Equal(["001g800001R4xcZAAR", "001g800001R4xcfAAB"], (await context.Opportunities.GroupBy(o => o.AccountId).OrderBy(g => g.Key).ToListAsync()).Select(g => g.Key));
        // Within the runs of rows an Id ordering ties, a ?? is sorted on the client.
        Assert.Equal(["z", "f"], await context.Opportunities.OrderBy(o => o.AccountId).ThenBy(o => o.Amount ?? 0).Select(o => o.Name).ToListAsync());
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
        public DbSet<Contact> Contacts => Set<Contact>();
        public DbSet<Opportunity> Opportunities => Set<Opportunity>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Opportunity>(b =>
            {
                b.Property(o => o.Tier).HasSalesforceFieldName("Tier__c").HasConversion<int?>();
                b.Property(o => o.Rank).HasSalesforceFieldName("Rank__c");
            });
            modelBuilder.Entity<Account>().Property(a => a.Description).IsSalesforceSortable(false);
        }
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string Name { get; set; } = null!;
        public decimal? AnnualRevenue { get; set; }
        public string? Industry { get; set; }
        public string? Description { get; set; }
        public List<Contact> Contacts { get; set; } = [];
    }

    private class Contact
    {
        public string Id { get; set; } = null!;
        public string LastName { get; set; } = null!;
        public DateOnly? Birthdate { get; set; }
        public string? Title { get; set; }
        public DateTime? LastSeen { get; set; }
        public string? AccountId { get; set; }
        public Account? Account { get; set; }
    }

    private class Opportunity
    {
        public string Id { get; set; } = null!;
        public string Name { get; set; } = null!;
        public decimal? Amount { get; set; }
        public decimal? Probability { get; set; }
        public Stage? Tier { get; set; }
        public long? Rank { get; set; }
        public DateOnly? CloseDate { get; set; }
        public string? AccountId { get; set; }
        public Account? Account { get; set; }
    }

    private enum Stage
    {
        Prospecting,
        Qualification,
        Closed
    }
}
