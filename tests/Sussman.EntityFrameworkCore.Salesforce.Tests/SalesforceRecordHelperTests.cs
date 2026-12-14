using Microsoft.EntityFrameworkCore;
using Sussman.EntityFrameworkCore.Salesforce.Testing;
using Sussman.Salesforce;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>Lead conversion and merges by entity, against an in-memory org (which runs the Sussman helper as Salesforce does).</summary>
public class SalesforceRecordHelperTests
{
    private readonly InMemorySalesforceOrg _org = new();

    private CrmContext CreateContext() => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforceInMemory(_org).Options);

    [Fact]
    public async Task A_lead_becomes_an_account_a_contact_and_an_opportunity()
    {
        var leadId = _org.Add("Lead", new Dictionary<string, object?> { ["FirstName"] = "Ada", ["LastName"] = "Lovelace", ["Company"] = "Analytical Engines" });
        await using var context = CreateContext();
        var lead = await context.Leads.SingleAsync();

        var converted = await context.ConvertLeadAsync(lead, convertedStatus: "Qualified");

        var account = await context.Accounts.SingleAsync(a => a.Id == converted.AccountId);
        var contact = await context.Contacts.SingleAsync(c => c.Id == converted.ContactId);
        Assert.Equal(("Analytical Engines", "Lovelace", account.Id), (account.Name, contact.LastName, contact.AccountId));
        Assert.NotNull(converted.OpportunityId);
        Assert.Equal((true, "Qualified"), ((bool)_org.Find(leadId)!["IsConverted"]!, (string)_org.Find(leadId)!["Status"]!));

        // Converted already: refused, as Salesforce does.
        var again = await Assert.ThrowsAsync<SalesforceApiException>(() => context.ConvertLeadAsync(lead));
        Assert.Equal("CANNOT_UPDATE_CONVERTED_LEAD", again.ErrorCode);
    }

    [Fact]
    public async Task A_lead_converts_into_an_existing_account_without_an_opportunity()
    {
        var accountId = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Existing" });
        _org.Add("Lead", new Dictionary<string, object?> { ["LastName"] = "Hopper", ["Company"] = "Navy" });
        await using var context = CreateContext();

        var converted = await context.ConvertLeadAsync(await context.Leads.SingleAsync(), accountId: accountId, createOpportunity: false);

        Assert.Equal((accountId, null), (converted.AccountId, converted.OpportunityId));
        Assert.Single(_org.Records("Account"));
        Assert.Empty(_org.Records("Opportunity"));
    }

    [Fact]
    public async Task Duplicates_are_merged_into_the_master_with_their_related_records()
    {
        var masterId = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Acme" });
        var duplicateId = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "ACME Inc" });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Moved", ["AccountId"] = duplicateId });
        await using var context = CreateContext();
        var master = await context.Accounts.SingleAsync(a => a.Id == masterId);
        var duplicate = await context.Accounts.SingleAsync(a => a.Id == duplicateId);

        var merged = await context.MergeAsync(master, duplicate);

        Assert.Equal([duplicateId], merged.MergedIds!);
        Assert.Single(merged.UpdatedRelatedIds!);
        Assert.Null(_org.Find(duplicateId));
        Assert.Equal(masterId, (await context.Contacts.AsNoTracking().SingleAsync()).AccountId);
        Assert.Equal(EntityState.Detached, context.Entry(duplicate).State);
    }

    [Fact]
    public async Task Merges_of_other_objects_or_of_the_master_itself_fail_clearly()
    {
        var accountId = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Acme" });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Doe" });
        await using var context = CreateContext();
        var account = await context.Accounts.SingleAsync();
        var contact = await context.Contacts.SingleAsync();

        Assert.Contains("merge records of one object", (await Assert.ThrowsAsync<ArgumentException>(() => context.MergeAsync(account, contact))).Message);
        await Assert.ThrowsAsync<ArgumentException>(() => context.MergeAsync(account, account));
        Assert.NotNull(_org.Find(accountId));
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
        public DbSet<Contact> Contacts => Set<Contact>();
        public DbSet<Lead> Leads => Set<Lead>();
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
    }

    private class Contact
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public string? AccountId { get; set; }
    }

    private class Lead
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public string? Company { get; set; }
    }
}
