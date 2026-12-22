using System.Globalization;
using System.Linq.Expressions;
using System.Runtime.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Sussman.EntityFrameworkCore.Salesforce.Query.Expressions.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Query.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Testing;
using Sussman.Salesforce.Bulk;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>The in-memory org (Sussman.EntityFrameworkCore.Salesforce.Testing): queries and saves without an org.</summary>
public class InMemoryOrgTests
{
    private readonly InMemorySalesforceOrg _org = new(new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero));

    private CrmContext CreateContext() => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforceInMemory(_org).Options);

    [Fact]
    public void The_clock_is_in_UTC_whatever_the_offset_it_started_with()
    {
        var org = new InMemorySalesforceOrg(new DateTimeOffset(2026, 6, 15, 1, 0, 0, TimeSpan.FromHours(5)));

        Assert.Equal(new DateTime(2026, 6, 14, 20, 0, 0), org.Now.DateTime);
        Assert.Equal(TimeSpan.Zero, org.Now.Offset);
    }

    [Fact]
    public async Task Seeded_records_are_queried_with_SOQL_semantics()
    {
        var acme = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Acme", ["Industry"] = "Energy", ["AnnualRevenue"] = 500m });
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Globex", ["Industry"] = "energy", ["AnnualRevenue"] = 1500m });
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Initech", ["Industry"] = null });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Doe", ["AccountId"] = acme, ["Interests__c"] = "Golf;Tennis" });
        await using var context = CreateContext();

        // Text compares case-insensitively; a range comparison with null is false; nulls sort first.
        Assert.Equal(["Acme", "Globex"], await context.Accounts.Where(a => a.Industry == "ENERGY").OrderBy(a => a.Name).Select(a => a.Name).ToListAsync());
        Assert.Equal(["Globex"], await context.Accounts.Where(a => a.AnnualRevenue > 1000).Select(a => a.Name).ToListAsync());
        Assert.Equal(["Initech", "Acme"], await context.Accounts.OrderBy(a => a.Industry).ThenBy(a => a.Name).Take(2).Select(a => a.Name).ToListAsync());

        // Parent paths, child collections, aggregates, multi-select picklists.
        Assert.Equal("Acme", await context.Contacts.Select(c => c.Account!.Name).SingleAsync());
        var withContacts = await context.Accounts.Where(a => a.Contacts.Any()).Select(a => new { a.Name, Names = a.Contacts.Select(c => c.LastName).ToList() }).SingleAsync();
        Assert.Equal("Acme", withContacts.Name);
        Assert.Equal(["Doe"], withContacts.Names);
        Assert.Equal(2000m, await context.Accounts.SumAsync(a => a.AnnualRevenue));
        Assert.Equal(2, await context.Accounts.CountAsync(a => a.Industry != null));
        Assert.Equal(1, await context.Contacts.CountAsync(c => c.Interests.Contains("Tennis")));
        Assert.Equal(
            [("energy", 2)],
            (await context.Accounts.Where(a => a.Industry != null).GroupBy(a => a.Industry).Select(g => new { g.Key, Count = g.Count() }).ToListAsync())
            .Select(g => (g.Key!.ToLowerInvariant(), g.Count)));
    }

    [Fact]
    public async Task Saves_are_atomic_and_read_back_Ids_and_audit_fields()
    {
        await using var context = CreateContext();
        var account = new Account { Name = "Acme" };
        account.Contacts.Add(new Contact { LastName = "Doe" });
        account.Contacts.Add(new Contact { LastName = "Roe" });
        context.Accounts.Add(account);

        Assert.Equal(3, await context.SaveChangesAsync());

        Assert.StartsWith("001", account.Id);
        Assert.All(account.Contacts, c => Assert.Equal(account.Id, c.AccountId));
        Assert.Equal(new DateTime(2026, 6, 15, 12, 0, 1, DateTimeKind.Utc), account.LastModifiedDate);
        Assert.Equal(2, _org.Records("Contact").Count);

        // A record a rule rejects fails the request: nothing in it is saved.
        _org.AddValidationRule("Contact", c => c["Email"] is string email && !email.Contains('@') ? "Email isn't valid" : null);
        context.Contacts.Add(new Contact { LastName = "Valid", AccountId = account.Id });
        context.Contacts.Add(new Contact { LastName = "Invalid", Email = "nope", AccountId = account.Id });
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        Assert.Contains("FIELD_CUSTOM_VALIDATION_EXCEPTION: Email isn't valid", error.Message);
        Assert.Equal(2, _org.Records("Contact").Count);
    }

    [Fact]
    public async Task A_record_changed_since_it_was_read_is_a_concurrency_conflict()
    {
        var id = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Acme" });
        await using var first = CreateContext();
        await using var second = CreateContext();
        var mine = await first.Accounts.SingleAsync(a => a.Id == id);
        var theirs = await second.Accounts.SingleAsync(a => a.Id == id);

        theirs.Name = "Acme (theirs)";
        await second.SaveChangesAsync();

        mine.Name = "Acme (mine)";
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => first.SaveChangesAsync());
        Assert.Equal("Acme (theirs)", _org.Find(id)!["Name"]);

        // Deleting it is checked too; once reloaded, it goes through.
        first.Accounts.Remove(mine);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => first.SaveChangesAsync());
        await first.Entry(mine).ReloadAsync();
        first.Accounts.Remove(mine);
        await first.SaveChangesAsync();
        Assert.Null(_org.Find(id));
    }

    [Fact]
    public async Task Set_based_updates_deletes_upserts_and_large_saves_work()
    {
        await using var context = CreateContext();
        context.Accounts.AddRange(Enumerable.Range(0, 40).Select(i => new Account { Name = $"A{i:00}", Industry = i % 2 == 0 ? "Energy" : "Media" }));
        await context.SaveChangesAsync();
        Assert.Equal(40, _org.Records("Account").Count);

        Assert.Equal(20, await context.Accounts.Where(a => a.Industry == "Media").ExecuteUpdateAsync(s => s.SetProperty(a => a.Industry, "Broadcasting")));
        Assert.Equal(20, await context.Accounts.CountAsync(a => a.Industry == "Broadcasting"));
        Assert.Equal(20, await context.Accounts.Where(a => a.Industry == "Broadcasting").ExecuteDeleteAsync());
        Assert.Equal(20, _org.Records("Account").Count);

        // Upsert by external Id: created, then updated in place.
        context.Accounts.Upsert(new Account { ExternalKey = "EXT-1", Name = "Upserted" });
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        context.Accounts.Upsert(new Account { ExternalKey = "EXT-1", Name = "Upserted again" });
        await context.SaveChangesAsync();
        Assert.Equal("Upserted again", Assert.Single(_org.Records("Account"), r => (string?)r.GetValueOrDefault("External_Key__c") == "EXT-1")["Name"]);
    }

    [Fact]
    public void Record_types_and_synchronous_calls_work()
    {
        _org.AddRecordType("Account", "Partner");
        using var context = CreateContext();
        context.Add(new PartnerAccount { Name = "Partner Co" });
        context.Add(new Account { Name = "Plain Co" });
        context.SaveChanges();

        Assert.Equal(["Partner Co"], context.Accounts.OfType<PartnerAccount>().Select(a => a.Name).ToList());
        Assert.Equal(2, context.Accounts.Count());
    }

    [Fact]
    public async Task Includes_paging_and_dates_are_evaluated()
    {
        await using (var setup = CreateContext())
        {
            setup.Accounts.AddRange(Enumerable.Range(0, 5).Select(i => new Account { Name = $"A{i}", Contacts = [new Contact { LastName = $"C{i}" }] }));
            await setup.SaveChangesAsync();
        }

        await using var context = CreateContext();
        var accounts = await context.Accounts.Include(a => a.Contacts).OrderBy(a => a.Name).Skip(1).Take(2).ToListAsync();
        Assert.Equal(["A1", "A2"], accounts.Select(a => a.Name));
        Assert.Equal(["C1"], accounts[0].Contacts.Select(c => c.LastName));

        var contact = await context.Contacts.Include(c => c.Account).SingleAsync(c => c.LastName == "C4");
        Assert.Equal("A4", contact.Account!.Name);

        // Audit fields are on the org's clock (here 2026-06-15): THIS_YEAR matches, LAST_YEAR doesn't.
        Assert.Equal(5, await context.Accounts.CountAsync(a => a.LastModifiedDate == EF.Functions.DateLiteral("THIS_YEAR")));
        Assert.Equal(0, await context.Accounts.CountAsync(a => a.LastModifiedDate == EF.Functions.DateLiteral("LAST_YEAR")));
        var since = new DateTime(2026, 6, 15, 12, 0, 3, DateTimeKind.Utc);
        Assert.Equal(_org.Records("Account").Count(r => DateTime.Parse((string)r["LastModifiedDate"]!).ToUniversalTime() > since),
            await context.Accounts.CountAsync(a => a.LastModifiedDate > since));
    }

    [Fact]
    public async Task Failed_requests_leave_nothing_behind_and_don_t_move_the_clock()
    {
        // A rule reading a field the record doesn't have sees null.
        _org.AddValidationRule("Contact", c => c["Email"] is null ? "Email is required" : null);
        var client = _org.Client;

        await Assert.ThrowsAsync<Sussman.Salesforce.SalesforceApiException>(() => client.CreateAsync("Contact", new Dictionary<string, object?> { ["LastName"] = "Doe" }));
        var id = await client.CreateAsync("Account", new Dictionary<string, object?> { ["Name"] = "Acme" });
        Assert.Equal("2026-06-15T12:00:01.000+0000", _org.Find(id)!["CreatedDate"]);

        // A rule that throws (not a save failure) still rolls the request back.
        _org.AddValidationRule("Lead", _ => throw new InvalidOperationException("broken rule"));
        await using var context = CreateContext();
        context.Accounts.Add(new Account { Name = "Rolled back" });
        context.Add(new Lead { LastName = "X" });
        await Assert.ThrowsAnyAsync<Exception>(() => context.SaveChangesAsync());
        Assert.DoesNotContain(_org.Records("Account"), r => (string?)r["Name"] == "Rolled back");

        // Audit fields can't be written, whatever their case.
        await client.UpdateAsync("Account", id, new Dictionary<string, object?> { ["createdDate"] = "2000-01-01T00:00:00.000+0000" });
        Assert.Equal("2026-06-15T12:00:01.000+0000", _org.Find(id)!["CreatedDate"]);
    }

    [Fact]
    public async Task NEXT_N_DAYS_starts_tomorrow_as_in_Salesforce()
    {
        _org.Add("Opportunity", new Dictionary<string, object?> { ["Name"] = "Today", ["CloseDate"] = "2026-06-15" });
        _org.Add("Opportunity", new Dictionary<string, object?> { ["Name"] = "Tomorrow", ["CloseDate"] = "2026-06-16" });
        await using var context = CreateContext();

        Assert.Equal(["Tomorrow"], await context.Opportunities.Where(o => o.CloseDate == EF.Functions.DateLiteral("NEXT_N_DAYS:7")).Select(o => o.Name).ToListAsync());
        Assert.Equal(["Today"], await context.Opportunities.Where(o => o.CloseDate == EF.Functions.DateLiteral("TODAY")).Select(o => o.Name).ToListAsync());
    }

    [Fact]
    public async Task Rollup_and_cube_subtotals_are_evaluated()
    {
        foreach (var (industry, name) in new[] { ("Energy", "A"), ("Energy", "B"), ("Media", "A"), (null, "A") })
        {
            _org.Add("Account", new Dictionary<string, object?> { ["Name"] = name, ["Industry"] = industry, ["AnnualRevenue"] = 10 });
        }

        await using var context = CreateContext();
        var rollup = await context.Accounts
            .GroupBy(a => EF.Functions.Rollup(a.Industry))
            .Select(g => new { Industry = g.Key, Count = g.Count(), Total = EF.Functions.Grouping(g.Key) })
            .ToListAsync();
        // A null industry's group and the grand total are told apart by GROUPING, as in Salesforce.
        Assert.Equal([(null, 4, true), (null, 1, false), ("Energy", 2, false), ("Media", 1, false)],
            rollup.OrderByDescending(r => r.Total).ThenBy(r => r.Industry).Select(r => (r.Industry, r.Count, r.Total)));

        var cube = await context.Accounts
            .GroupBy(a => EF.Functions.Cube(new { a.Industry, a.Name }))
            .Select(g => new { g.Key.Industry, g.Key.Name, Revenue = g.Sum(a => a.AnnualRevenue), AllIndustries = EF.Functions.Grouping(g.Key.Industry), AllNames = EF.Functions.Grouping(g.Key.Name) })
            .Where(g => g.Revenue > 10)
            .ToListAsync();
        Assert.Equal([(null, null, 40m, true, true), (null, "A", 30m, true, false), ("Energy", null, 20m, false, true)],
            cube.OrderBy(r => r.Industry).ThenBy(r => r.Name).Select(r => (r.Industry, r.Name, r.Revenue, r.AllIndustries, r.AllNames)));
    }

    [Fact]
    public async Task An_enum_picklist_sorts_in_the_enum_s_order_as_Salesforce_sorts_a_picklist_in_its_values_order()
    {
        foreach (var (name, stage) in new[] { ("a", "Closed Won"), ("b", "Prospecting"), ("c", null), ("d", "Needs Analysis"), ("e", "Prospecting") })
        {
            _org.Add("Opportunity", new Dictionary<string, object?> { ["Name"] = name, ["StageName"] = stage });
        }

        await using var context = CreateContext();

        // The enum declares the values in the field's order (as scaffolded), not alphabetically.
        Assert.Equal(["c", "b", "e", "d", "a"], await context.Opportunities.OrderBy(o => o.Stage).ThenBy(o => o.Name).Select(o => o.Name).ToListAsync());
        Assert.Equal(["a", "d", "b", "e", "c"], await context.Opportunities.OrderByDescending(o => o.Stage).ThenBy(o => o.Name).Select(o => o.Name).ToListAsync());
        Assert.Equal("a", (await context.Opportunities.OrderBy(o => o.Stage).ThenBy(o => o.Name).LastAsync()).Name);
        // Grouped by SOQL, and on the client.
        Assert.Equal([null, Stage.Prospecting, Stage.NeedsAnalysis, Stage.ClosedWon],
            await context.Opportunities.GroupBy(o => o.Stage).OrderBy(g => g.Key).Select(g => g.Key).ToListAsync());
        Assert.Equal([Stage.ClosedWon, Stage.NeedsAnalysis],
            await context.Opportunities.GroupBy(o => o.Stage).OrderByDescending(g => g.Key).Take(2).Select(g => g.Key).ToListAsync());

        // A value no member matches comes after the members ascending and before them descending (only the names are read
        // here), as Salesforce sorts a value its picklist doesn't have (checked in an org); nulls first ascending and last
        // descending, as always.
        _org.Add("Opportunity", new Dictionary<string, object?> { ["Name"] = "m", ["StageName"] = "Mystery" });
        Assert.Equal(["c", "b", "e", "d", "a", "m"], await context.Opportunities.OrderBy(o => o.Stage).ThenBy(o => o.Name).Select(o => o.Name).ToListAsync());
        Assert.Equal(["m", "a", "d", "b", "e", "c"], await context.Opportunities.OrderByDescending(o => o.Stage).ThenBy(o => o.Name).Select(o => o.Name).ToListAsync());

        // An enum stored with HasConversion<string>() (its member names): sorted as the text Salesforce sorts.
        foreach (var (name, status) in new[] { ("x", "Working"), ("y", "Open"), ("z", "Closed") })
        {
            _org.Add("Lead", new Dictionary<string, object?> { ["LastName"] = name, ["Status"] = status });
        }

        Assert.Equal(["z", "y", "x"], await context.Leads.OrderBy(l => l.Status).Select(l => l.LastName).ToListAsync());

        // A picklist mapped to a string: the model doesn't know its order, so the in-memory org sorts it as text.
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "x", ["Industry"] = "Other" });
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "y", ["Industry"] = "Energy" });
        Assert.Equal(["y", "x"], await context.Accounts.OrderBy(a => a.Industry).Select(a => a.Name).ToListAsync());
    }

    [Fact]
    public async Task A_string_picklist_with_its_values_listed_sorts_in_their_order_as_Salesforce_sorts_a_picklist()
    {
        // As in the org (checked): the listed values in their order, then the values the picklist doesn't have, as text;
        // descending is the reverse, with nulls last (NULLS LAST).
        foreach (var (name, rating) in new[] { ("a", "Cold"), ("b", "Hot"), ("c", null), ("d", "Zesty"), ("e", "warm"), ("f", "Lukewarm"), ("g", "Hot") })
        {
            var account = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = name, ["Rating"] = rating });
            _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = name, ["AccountId"] = account });
        }

        await using var context = CreateContext();

        // [SalesforcePicklist("Hot", "Warm", "Cold")], matched ignoring case as Salesforce compares picklist values.
        Assert.Equal(["c", "b", "g", "e", "a", "f", "d"], await context.Accounts.OrderBy(a => a.Rating).ThenBy(a => a.Name).Select(a => a.Name).ToListAsync());
        Assert.Equal(["d", "f", "a", "e", "b", "g", "c"], await context.Accounts.OrderByDescending(a => a.Rating).ThenBy(a => a.Name).Select(a => a.Name).ToListAsync());
        Assert.Equal("d", (await context.Accounts.OrderBy(a => a.Rating).ThenBy(a => a.Name).LastAsync()).Name);
        // A parent's picklist.
        Assert.Equal(["c", "b", "g", "e", "a", "f", "d"], await context.Contacts.OrderBy(c => c.Account!.Rating).ThenBy(c => c.LastName).Select(c => c.LastName).ToListAsync());

        // Grouped by SOQL (ordered by the org), and on the client (the groups of a final GroupBy, ordered by the key).
        string?[] ascending = [null, "Hot", "warm", "Cold", "Lukewarm", "Zesty"];
        Assert.Equal(ascending, await context.Accounts.GroupBy(a => a.Rating).OrderBy(g => g.Key).Select(g => g.Key).ToListAsync());
        Assert.Equal(ascending[..3], await context.Accounts.GroupBy(a => a.Rating).OrderBy(g => g.Key).Take(3).Select(g => g.Key).ToListAsync());
        Assert.Equal(["Zesty", "Lukewarm", "Cold"], await context.Accounts.GroupBy(a => a.Rating).OrderByDescending(g => g.Key).Take(3).Select(g => g.Key).ToListAsync());
        Assert.Equal(["Hot", "warm"], await context.Accounts.GroupBy(a => a.Rating).Where(g => g.Key != null).OrderBy(g => g.Key).Take(2).Select(g => g.Key).ToListAsync());
        Assert.Equal(["Hot", "warm", "Cold"],
            await context.Accounts.GroupBy(a => new { a.Rating }).OrderBy(g => g.Key.Rating).Skip(1).Take(3).Select(g => g.Key.Rating).ToListAsync());
        Assert.Equal(ascending[..3], await context.Contacts.GroupBy(c => c.Account!.Rating).OrderBy(g => g.Key).Take(3).Select(g => g.Key).ToListAsync());
        Assert.Equal(["Zesty", "Lukewarm", "Cold", "warm", "Hot"],
            await context.Accounts.GroupBy(a => a.Rating).Where(g => g.Key != null).OrderBy(g => g.Count()).ThenByDescending(g => g.Key).Take(5).Select(g => g.Key).ToListAsync());

        // A key of a class, a tuple's member, a derived type's picklist.
        Assert.Equal(["Hot", "warm", "Cold"],
            await context.Accounts.GroupBy(a => new RatingKey { Rating = a.Rating }).OrderBy(g => g.Key.Rating).Skip(1).Take(3).Select(g => g.Key.Rating).ToListAsync());
        Assert.Equal(["Hot", "warm", "Cold"],
            await context.Accounts.GroupBy(a => ValueTuple.Create(a.Rating, 1)).OrderBy(g => g.Key.Item1).Skip(1).Take(3).Select(g => g.Key.Item1).ToListAsync());
        var partner = _org.AddRecordType("Account", "Partner");
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "p1", ["Tier__c"] = "Silver", ["RecordTypeId"] = partner });
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "p2", ["Tier__c"] = "Gold", ["RecordTypeId"] = partner });
        Assert.Equal(["Gold", "Silver"],
            await context.Accounts.OfType<PartnerAccount>().GroupBy(p => p.Tier).OrderBy(g => g.Key).Take(2).Select(g => g.Key).ToListAsync());
        Assert.Equal([null, "Gold"],
            await context.Accounts.GroupBy(a => ((PartnerAccount)a).Tier).OrderBy(g => g.Key).Take(2).Select(g => g.Key).ToListAsync());
        // Groups ordered by a Sum, then by the key: the key's order is the org's (sent as ORDER BY), here the in-memory org's.
        Assert.Equal(["Hot", "warm", "Cold", "Lukewarm", "Zesty"],
            await context.Accounts.Where(a => a.Rating != null).GroupBy(a => a.Rating)
                .OrderBy(g => g.Sum(a => a.AnnualRevenue)).ThenBy(g => g.Key).Select(g => g.Key).ToListAsync());

        // IsSalesforcePicklist("Web", ...) is the fluent form.
        foreach (var (name, source) in new[] { ("x", "Other"), ("y", "Web"), ("z", "Partner Referral") })
        {
            _org.Add("Opportunity", new Dictionary<string, object?> { ["Name"] = name, ["LeadSource"] = source });
        }

        Assert.Equal(["y", "z", "x"], await context.Opportunities.OrderBy(o => o.LeadSource).Select(o => o.Name).ToListAsync());
    }

    [Fact]
    public async Task An_enum_marked_as_a_text_field_sorts_as_text_as_Salesforce_sorts_a_text_field()
    {
        foreach (var (name, rating) in new[] { ("x", "Hot"), ("y", "Cold"), ("z", null), ("w", "Warm") })
        {
            _org.Add("Lead", new Dictionary<string, object?> { ["LastName"] = name, ["Rating__c"] = rating });
        }

        await using var context = CreateContext();

        // IsSalesforcePicklist(false): Cold, Hot, Warm as text, not Hot, Warm, Cold as the enum declares them.
        Assert.Equal(["z", "y", "x", "w"], await context.Leads.OrderBy(l => l.Rating).Select(l => l.LastName).ToListAsync());
        Assert.Equal(["w", "x", "y", "z"], await context.Leads.OrderByDescending(l => l.Rating).Select(l => l.LastName).ToListAsync());

        // Its ranges are still refused: SOQL compares the text, not the enum's order, which LINQ compares.
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Leads.Where(l => l.Rating > LeadRating.Hot).ToListAsync());
        Assert.Contains("SOQL compares the text field 'Rating__c' as text", exception.Message);
        Assert.DoesNotContain("nulls", exception.Message);
    }

    [Fact]
    public async Task The_groups_of_a_final_GroupBy_by_an_enum_marked_as_a_text_field_are_ordered_by_the_text()
    {
        foreach (var (name, rating) in new[] { ("x", "Hot"), ("y", "Cold"), ("z", null), ("w", "Warm"), ("v", "Hot") })
        {
            _org.Add("Lead", new Dictionary<string, object?> { ["LastName"] = name, ["Rating__c"] = rating });
        }

        await using var context = CreateContext();

        // As Salesforce sorts the text field: null, Cold, Hot, Warm, not the enum's Hot, Warm, Cold.
        Assert.Equal([null, LeadRating.Cold, LeadRating.Hot, LeadRating.Warm],
            (await context.Leads.GroupBy(l => l.Rating).OrderBy(g => g.Key).ToListAsync()).Select(g => g.Key).ToList());
        Assert.Equal([LeadRating.Warm, LeadRating.Hot, LeadRating.Cold, null],
            (await context.Leads.GroupBy(l => l.Rating).OrderByDescending(g => g.Key).ToListAsync()).Select(g => g.Key).ToList());
        Assert.Equal([LeadRating.Cold, LeadRating.Hot],
            await context.Leads.GroupBy(l => l.Rating).Where(g => g.Count() > 0 && g.Key != null).OrderBy(g => g.Key).Take(2).Select(g => g.Key).ToListAsync());

        // A member of a composite key, then another.
        Assert.Equal(["z", "y", "v", "x", "w"],
            (await context.Leads.GroupBy(l => new { l.Rating, l.LastName }).OrderBy(g => g.Key.Rating).ThenBy(g => g.Key.LastName).ToListAsync())
            .Select(g => g.Key.LastName).ToList());

        // An enum mapped to a picklist still sorts in the enum's order (the picklist's, as Salesforce sorts it).
        foreach (var (name, stage) in new[] { ("a", "Closed Won"), ("b", "Prospecting") })
        {
            _org.Add("Opportunity", new Dictionary<string, object?> { ["Name"] = name, ["StageName"] = stage });
        }

        Assert.Equal(["b", "a"], (await context.Opportunities.GroupBy(o => o.Stage).OrderBy(g => g.Key).ToListAsync()).Select(g => g.Single().Name).ToList());
    }

    [Fact]
    public async Task Min_and_Max_of_groups_by_an_enum_marked_as_a_text_field_compare_the_text()
    {
        foreach (var (name, rating) in new[] { ("x", "Hot"), ("y", "Cold"), ("z", null), ("w", "Warm") })
        {
            _org.Add("Lead", new Dictionary<string, object?> { ["LastName"] = name, ["Rating__c"] = rating });
        }

        await using var context = CreateContext();

        // Cold < Hot < Warm as text, where the enum declares Hot, Warm, Cold; the null key skipped, as LINQ skips it.
        Assert.Equal(LeadRating.Warm, await context.Leads.GroupBy(l => l.Rating).Take(10).MaxAsync(g => g.Key));
        Assert.Equal(LeadRating.Cold, await context.Leads.GroupBy(l => l.Rating).Take(10).MinAsync(g => g.Key));
        Assert.Equal(LeadRating.Warm, await context.Leads.GroupBy(l => new { l.Rating, l.LastName }).Take(10).MaxAsync(g => g.Key.Rating));
        Assert.Null(await context.Leads.Where(l => l.Rating == null).GroupBy(l => l.Rating).Take(10).MaxAsync(g => g.Key));
    }

    [Fact]
    public async Task Groups_by_an_enum_marked_as_a_text_field_cast_to_a_number_order_by_the_number()
    {
        foreach (var (name, rating) in new[] { ("x", "Hot"), ("y", "Cold"), ("w", "Warm") })
        {
            _org.Add("Lead", new Dictionary<string, object?> { ["LastName"] = name, ["Rating__c"] = rating });
        }

        await using var context = CreateContext();

        // A cast key (or a cast of the key) isn't the field's text: ordered by the number, as written (Hot 0, Warm 1, Cold 2).
        Assert.Equal([0, 1, 2], (await context.Leads.GroupBy(l => (int?)l.Rating).OrderBy(g => g.Key).ToListAsync()).Select(g => g.Key));
        Assert.Equal([LeadRating.Hot, LeadRating.Warm, LeadRating.Cold],
            (await context.Leads.GroupBy(l => l.Rating).OrderBy(g => (int?)g.Key).ToListAsync()).Select(g => g.Key));
    }

    [Fact]
    public async Task Groups_by_an_enum_stored_as_its_names_with_a_converter_order_by_the_names_stored()
    {
        foreach (var (name, source) in new[] { ("x", "Web"), ("y", "Phone") })
        {
            _org.Add("Lead", new Dictionary<string, object?> { ["LastName"] = name, ["Source__c"] = source });
        }

        await using var context = CreateContext();

        // HasConversion<string>() stores the member names: Phone before Web (by the picklist values, Aa and Zz, Web first).
        Assert.Equal([LeadSource.Phone, LeadSource.Web], await context.Leads.GroupBy(l => l.Source).OrderBy(g => g.Key).Take(10).Select(g => g.Key).ToListAsync());
        // The groups with their rows, the leads read through the converter.
        Assert.Equal([("y", LeadSource.Phone), ("x", LeadSource.Web)],
            (await context.Leads.GroupBy(l => l.Source).OrderBy(g => g.Key).ToListAsync()).Select(g => (g.Single().LastName, g.Single().Source)));
        Assert.Equal(LeadSource.Web, await context.Leads.GroupBy(l => l.Source).Take(10).MaxAsync(g => g.Key));
    }

    [Fact]
    public async Task Groups_by_a_nested_composite_key_with_an_enum_marked_as_a_text_field_order_by_the_text()
    {
        foreach (var (name, rating) in new[] { ("x", "Hot"), ("y", "Cold"), ("w", "Warm") })
        {
            _org.Add("Lead", new Dictionary<string, object?> { ["LastName"] = name, ["Rating__c"] = rating });
        }

        await using var context = CreateContext();

        Assert.Equal(["y", "x", "w"],
            (await context.Leads.GroupBy(l => new { Inner = new { l.Rating }, l.LastName }).OrderBy(g => g.Key.Inner.Rating).ToListAsync())
            .Select(g => g.Key.LastName));
    }

    [Fact]
    public async Task Text_is_ordered_as_Salesforce_orders_it()
    {
        // Checked in an org (en_US): ASCII first, punctuation before digits before letters, the letters ignoring case (a
        // tie the next ordering breaks), then other characters by code point, with case.
        string[] names = ["b", "_x", "Éclair", "9", "a-b", "éclair", "ab", "AB", "zeta", "Ábaco", "[x", "ß", "st"];
        for (var i = 0; i < names.Length; i++)
        {
            _org.Add("Account", new Dictionary<string, object?> { ["Name"] = names[i], ["Industry"] = i.ToString("00", CultureInfo.InvariantCulture) });
        }

        await using var context = CreateContext();

        string[] expected = ["_x", "[x", "9", "a-b", "ab", "AB", "b", "st", "zeta", "Ábaco", "Éclair", "ß", "éclair"];
        Assert.Equal(expected, await context.Accounts.OrderBy(a => a.Name).ThenBy(a => a.Industry).Select(a => a.Name).ToListAsync());
        Assert.Equal(["éclair", "ß", "Éclair", "Ábaco", "zeta", "st", "b", "AB", "ab", "a-b", "9", "[x", "_x"],
            await context.Accounts.OrderByDescending(a => a.Name).ThenByDescending(a => a.Industry).Select(a => a.Name).ToListAsync());

        // Ranges compare the same way (checked in an org), equality as SOQL's = does (Éclair = éclair).
        Assert.Equal(["9", "[x", "_x"], (await context.Accounts.Where(a => string.Compare(a.Name, "a") < 0).Select(a => a.Name).ToListAsync()).Order(StringComparer.Ordinal));
        Assert.Equal(["ß", "éclair"], (await context.Accounts.Where(a => string.Compare(a.Name, "Éclair") > 0).Select(a => a.Name).ToListAsync()).Order(StringComparer.Ordinal));
        Assert.Equal(["Éclair", "éclair"], (await context.Accounts.Where(a => a.Name == "ÉCLAIR").Select(a => a.Name).ToListAsync()).Order(StringComparer.Ordinal));

        // The groups of a final GroupBy, and Min/Max of their text keys, are ordered the same way on the client (ab and AB
        // are one group, keyed by its first row's).
        Assert.Equal(expected.Where(n => n != "AB"), (await context.Accounts.GroupBy(a => a.Name).OrderBy(g => g.Key).ToListAsync()).Select(g => g.Key));
        Assert.Equal("_x", await context.Accounts.GroupBy(a => a.Name).Take(20).MinAsync(g => g.Key));
        Assert.Equal("éclair", await context.Accounts.GroupBy(a => a.Name).Take(20).MaxAsync(g => g.Key));
    }

    [Fact]
    public async Task Conditions_and_orderings_on_fields_Salesforce_can_t_filter_or_sort_are_rejected_as_Salesforce_rejects_them()
    {
        _org.Add("Lead", new Dictionary<string, object?> { ["LastName"] = "x", ["Description"] = "notes" });
        await using var context = CreateContext();

        // The provider refuses them before they reach the org; the org rejects them too, whatever the data, with
        // Salesforce's error, as for any query that reaches it otherwise.
        Assert.Contains("can't filter on the field 'Description'",
            (await Assert.ThrowsAsync<InvalidOperationException>(() => context.Leads.Where(l => l.Description != null).ToListAsync())).Message);

        var lead = context.Model.FindEntityType(typeof(Lead))!;
        var description = lead.FindProperty(nameof(Lead.Description))!;
        var field = SoqlExpression.CreateField(description);
        var executor = context.GetService<ISalesforceQueryExecutor>();
        var filtered = new SoqlExpression(lead).WithPredicate(new SoqlBinary("!=", field, new SoqlValue(Expression.Constant(null, typeof(string)), description)));
        var ordered = new SoqlExpression(lead).WithOrderings([new SoqlOrdering(field, true)]);

        Assert.Equal("field 'Description' can not be filtered in a query call",
            (await Assert.ThrowsAsync<NotSupportedException>(() => executor.ExecuteAsync(new SoqlBatch(filtered.ToString(), filtered), new Dictionary<string, object?>(), default))).Message);
        Assert.Equal("field 'Description' can not be sorted in a query call",
            (await Assert.ThrowsAsync<NotSupportedException>(() => executor.ExecuteAsync(new SoqlBatch(ordered.ToString(), ordered), new Dictionary<string, object?>(), default))).Message);
    }

    [Fact]
    public async Task What_the_org_doesn_t_model_fails_clearly()
    {
        await using var context = CreateContext();

        Assert.Contains("FromSoql queries can't be evaluated by the in-memory org",
            (await Assert.ThrowsAsync<NotSupportedException>(() => context.Accounts.FromSoql($"SELECT Id FROM Account").ToListAsync())).Message);
        Assert.Contains("Not available in the in-memory Salesforce org",
            (await Assert.ThrowsAsync<NotSupportedException>(() => context.Database.ValidateSalesforceModelAsync())).Message);
        // Not that a Bulk API client is missing, which passing one wouldn't solve.
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Acme" });
        Assert.Contains("the Bulk API. Test it against a sandbox",
            (await Assert.ThrowsAsync<NotSupportedException>(() => context.Accounts.WithBulkApi().ExecuteDeleteAsync())).Message);
        Assert.Contains("the Bulk API. Test it against a sandbox",
            (await Assert.ThrowsAsync<NotSupportedException>(() => context.Accounts.WithBulkApi().ToListAsync())).Message);
    }

    [Fact]
    public async Task UseBulkApi_works_below_its_threshold_and_says_that_there_is_no_Bulk_API_above_it()
    {
        await using var context = new CrmContext(
            new DbContextOptionsBuilder<CrmContext>().UseSalesforceInMemory(_org, o => o.UseBulkApi(minimumRecords: 2)).Options);
        context.Accounts.Add(new Account { Name = "One" });
        await context.SaveChangesAsync();
        Assert.Single(_org.Records("Account"));

        // A group below the threshold beside one that needs a job: nothing is written.
        context.Accounts.Add(new Account { Name = "Two" });
        context.Contacts.AddRange(new Contact { LastName = "Doe" }, new Contact { LastName = "Roe" });
        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());

        Assert.Contains("Nothing was saved", exception.Message);
        Assert.Contains("the Bulk API. Test it against a sandbox", exception.Message);
        Assert.IsType<NotSupportedException>(exception.InnerException);
        Assert.Single(_org.Records("Account"));
        Assert.Empty(_org.Records("Contact"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_bulk_client_of_the_app_s_own_is_used_with_the_in_memory_org(bool registered)
    {
        var bulk = Substitute.For<ISalesforceBulkClient>();
        bulk.RunBulkJobAsync(default!, default!).ReturnsForAnyArgs(Task.FromException<SalesforceBulkResult>(new HttpRequestException("The app's own.")));
        var services = new ServiceCollection();
        if (registered)
        {
            services.AddSingleton(_org.Client).AddSingleton(bulk);
            services.AddDbContext<CrmContext>(o => o.UseSalesforce(s => s.UseBulkApi(minimumRecords: 2)));
        }
        else
        {
            services.AddDbContext<CrmContext>(o => o.UseSalesforceInMemory(_org, s => s.UseBulkApi(minimumRecords: 2).UseBulkClient(bulk)));
        }

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CrmContext>();
        context.Contacts.AddRange(new Contact { LastName = "Doe" }, new Contact { LastName = "Roe" });

        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());

        await bulk.ReceivedWithAnyArgs(1).RunBulkJobAsync(default!, default!);
    }

    [Fact]
    public async Task Text_is_compared_and_grouped_as_salesforce_does()
    {
        var account = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Straße", ["Industry"] = "Énergie" });
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "STRASSE", ["Industry"] = "éNERGIE" });
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "𐐨", ["Industry"] = "x" });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Doe", ["AccountId"] = account, ["Interests__c"] = "Straße" });
        await using var context = CreateContext();

        // =, IN, LIKE and a written pattern: full case mapping (checked in an org).
        Assert.Equal(2, await context.Accounts.CountAsync(a => a.Name == "strasse"));
        Assert.Equal(2, await context.Accounts.CountAsync(a => new[] { "STRASSE" }.Contains(a.Name)));
        Assert.Equal(2, await context.Accounts.CountAsync(a => a.Name!.StartsWith("STRAS")));
        Assert.Equal(2, await context.Accounts.CountAsync(a => EF.Functions.Like(a.Name, "STRA__E")));
        Assert.Equal(0, await context.Accounts.CountAsync(a => EF.Functions.Like(a.Name, "stra_e")));

        // _ is a code point: 𐐨 is one (two UTF-16 units).
        Assert.Equal(1, await context.Accounts.CountAsync(a => EF.Functions.Like(a.Name, "_")));
        Assert.Equal(0, await context.Accounts.CountAsync(a => EF.Functions.Like(a.Name, "__")));

        // A range compares text as it's ordered, not as = does (checked in an org): Straße = strasse, but ß sorts after
        // the ASCII letters, so only STRASSE is in [strasse, strasse].
        Assert.Equal(["STRASSE"], await context.Accounts.Where(a => string.Compare(a.Name, "strasse") >= 0 && string.Compare(a.Name, "strasse") <= 0).Select(a => a.Name).ToListAsync());

        // GROUP BY ignores the case of ASCII letters only: Énergie and éNERGIE are two groups.
        Assert.Equal(3, (await context.Accounts.GroupBy(a => a.Industry).Select(g => new { g.Key, Count = g.Count() }).ToListAsync()).Count);

        // INCLUDES compares a multi-select's values as = does (not checked in an org beyond case).
        Assert.Equal(1, await context.Contacts.CountAsync(c => c.Interests.Contains("STRASSE")));
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
        public DbSet<Contact> Contacts => Set<Contact>();
        public DbSet<Opportunity> Opportunities => Set<Opportunity>();
        public DbSet<Lead> Leads => Set<Lead>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Account>(b =>
            {
                b.Property(a => a.LastModifiedDate).IsConcurrencyToken();
                b.Property(a => a.ExternalKey).HasSalesforceFieldName("External_Key__c").IsSalesforceExternalId();
            });
            modelBuilder.Entity<PartnerAccount>().HasSalesforceRecordType("Partner");
            modelBuilder.Entity<Contact>().Property(c => c.Interests).HasSalesforceFieldName("Interests__c");
            modelBuilder.Entity<Opportunity>().Property(o => o.Stage).HasSalesforceFieldName("StageName");
            modelBuilder.Entity<Opportunity>().Property(o => o.LeadSource).IsSalesforcePicklist("Web", "Phone Inquiry", "Partner Referral", "Other");
            modelBuilder.Entity<Lead>().Property(l => l.Status).HasConversion<string>();
            modelBuilder.Entity<Lead>().Property(l => l.Rating).HasSalesforceFieldName("Rating__c").IsSalesforcePicklist(false);
            modelBuilder.Entity<Lead>().Property(l => l.Source).HasSalesforceFieldName("Source__c").HasConversion<string>().IsSalesforcePicklist(false);
            modelBuilder.Entity<Lead>().Property(l => l.Description).IsSalesforceFilterable(false).IsSalesforceSortable(false);
        }
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? Industry { get; set; }

        [SalesforcePicklist("Hot", "Warm", "Cold")]
        public string? Rating { get; set; }

        public decimal? AnnualRevenue { get; set; }
        public string? ExternalKey { get; set; }
        public DateTime LastModifiedDate { get; set; }
        public List<Contact> Contacts { get; set; } = [];
    }

    private class PartnerAccount : Account
    {
        [SalesforceField("Tier__c"), SalesforcePicklist("Gold", "Silver")]
        public string? Tier { get; set; }
    }

    private class RatingKey
    {
        public string? Rating { get; set; }
    }

    private class Opportunity
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public DateTime? CloseDate { get; set; }
        public Stage? Stage { get; set; }
        public string? LeadSource { get; set; }
    }

    // As the scaffolder declares a picklist's values: in the field's order.
    private enum Stage
    {
        Prospecting,
        [System.Text.Json.Serialization.JsonStringEnumMemberName("Needs Analysis")]
        NeedsAnalysis,
        [System.Text.Json.Serialization.JsonStringEnumMemberName("Closed Won")]
        ClosedWon
    }

    private class Lead
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public LeadStatus? Status { get; set; }
        public LeadRating? Rating { get; set; }
        public LeadSource? Source { get; set; }
        public string? Description { get; set; }
    }

    // Stored with HasConversion<string>() as the member names (Phone, Web), not the picklist values the attributes name.
    private enum LeadSource
    {
        [EnumMember(Value = "Aa")] Web,
        [EnumMember(Value = "Zz")] Phone
    }

    private enum LeadRating
    {
        Hot,
        Warm,
        Cold
    }

    private enum LeadStatus
    {
        Open,
        Working,
        Closed
    }

    private class Contact
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public string? Email { get; set; }
        public string[] Interests { get; set; } = [];
        public string? AccountId { get; set; }
        public Account? Account { get; set; }
    }
}
