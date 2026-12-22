using Microsoft.EntityFrameworkCore;
using Sussman.EntityFrameworkCore.Salesforce.Testing;
using Sussman.Salesforce;
using Sussman.Salesforce.Soap;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>The SOAP API's record operations by entity (conversion, merges, restores, duplicate rules), against an in-memory org.</summary>
public class SalesforceRecordOperationTests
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

    [Fact]
    public async Task Two_duplicates_are_merged_as_a_list()
    {
        foreach (var name in new[] { "Acme", "ACME Inc", "Acme Ltd" })
        {
            _org.Add("Account", new Dictionary<string, object?> { ["Name"] = name });
        }

        await using var context = CreateContext();
        var accounts = await context.Accounts.OrderBy(a => a.Name).ToListAsync();
        var master = accounts.Single(a => a.Name == "Acme");

        // A List<Account> (and a collection expression) binds to the list overload, not to a single duplicate.
        List<Account> duplicates = accounts.Where(a => a != master).ToList();
        var merged = await context.MergeAsync(master, duplicates, CancellationToken.None);

        Assert.Equal(duplicates.Select(d => d.Id).Order(), merged.MergedIds!.Order());
        Assert.Equal("Acme", Assert.Single(_org.Records("Account"))["Name"]);
        Assert.All(duplicates, d => Assert.Equal(EntityState.Detached, context.Entry(d).State));
    }

    [Fact]
    public async Task A_merge_takes_a_token_after_the_duplicate_and_refuses_one_instead_of_it()
    {
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Acme" });
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Duplicate" });
        await using var context = CreateContext();
        var accounts = await context.Accounts.OrderBy(a => a.Name).ToListAsync();
        using var cancellation = new CancellationTokenSource();

        // Each binds to the overload of one duplicate, whose parameter takes any object.
        var token = await Assert.ThrowsAsync<ArgumentException>(() => context.MergeAsync(accounts[0], cancellation.Token));
        Assert.Contains("CancellationToken was passed as the duplicate", token.Message);
        var query = await Assert.ThrowsAsync<ArgumentException>(() => context.MergeAsync(accounts[0], accounts.Skip(1).Where(a => a.Id != "")));
        Assert.Contains("pass the duplicates as a list", query.Message);
        var set = await Assert.ThrowsAsync<ArgumentException>(() => context.MergeAsync(accounts[0], (object)accounts));
        Assert.Contains("pass the duplicates as a list", set.Message);
        await Assert.ThrowsAsync<ArgumentNullException>(() => context.MergeAsync(accounts[0], (object)null!));
        Assert.Equal(2, _org.Records("Account").Count);

        var merged = await context.MergeAsync(accounts[0], accounts[1], cancellation.Token);
        Assert.Equal([accounts[1].Id], merged.MergedIds!);
    }

    [Fact]
    public async Task A_property_bag_entity_is_merged_as_a_duplicate_though_it_is_a_sequence()
    {
        var masterId = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Acme" });
        var duplicateId = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Duplicate" });
        await using var context = new BagContext(new DbContextOptionsBuilder<BagContext>().UseSalesforceInMemory(_org).Options);
        var accounts = await context.Set<Dictionary<string, object>>("Account").ToListAsync();
        var master = accounts.Single(a => (string)a["Id"] == masterId);
        var duplicate = accounts.Single(a => (string)a["Id"] == duplicateId);

        // Another sequence is still refused.
        Assert.Contains("pass the duplicates as a list",
            (await Assert.ThrowsAsync<ArgumentException>(() => context.MergeAsync(master, new[] { duplicate }.Where(_ => true)))).Message);

        var merged = await context.MergeAsync(master, duplicate);

        Assert.Equal([duplicateId], merged.MergedIds!);
        Assert.Null(_org.Find(duplicateId));
    }

    [Fact]
    public async Task The_in_memory_org_refuses_what_Salesforce_refuses()
    {
        var accountId = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Acme" });
        var otherAccountId = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Other" });
        var contactId = _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Doe", ["AccountId"] = otherAccountId });
        var opportunityId = _org.Add("Opportunity", new Dictionary<string, object?> { ["Name"] = "Deal" });
        var duplicateOpportunityId = _org.Add("Opportunity", new Dictionary<string, object?> { ["Name"] = "Deal 2" });
        var leadId = _org.Add("Lead", new Dictionary<string, object?> { ["LastName"] = "Smith", ["Company"] = "Smiths" });
        await using var context = CreateContext();
        var soap = (ISalesforceSoapClient)context.Database.GetSalesforceClient();

        // The master among its duplicates, an object Salesforce doesn't merge: refused, nothing deleted.
        var merges = await soap.MergeAsync([new SalesforceMerge("Account", accountId, [accountId]), new SalesforceMerge("Opportunity", opportunityId, [duplicateOpportunityId])]);
        Assert.Equal(["INVALID_ID_FIELD", "INVALID_TYPE"], merges.Select(m => m.Errors[0].ErrorCode));
        Assert.Equal(2, _org.Records("Account").Count);

        // A contact to convert into without its account, or on another account.
        var converts = await soap.ConvertLeadsAsync(
            [new SalesforceLeadConvert(leadId) { ContactId = contactId }, new SalesforceLeadConvert(leadId) { ContactId = contactId, AccountId = accountId }]);
        Assert.All(converts, c => Assert.False(c.IsSuccess));
        Assert.Equal(2, _org.Records("Account").Count);
        Assert.Contains("duplicates", (await Assert.ThrowsAsync<ArgumentException>(() => context.MergeAsync(context.Find<Account>(accountId)!, [new object(), new object(), new object()]))).ParamName);
    }

    [Fact]
    public async Task Deleted_records_are_restored_all_or_nothing()
    {
        var keptId = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Kept" });
        await using var context = CreateContext();
        var account = new Account { Name = "Restored" };
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        var id = account.Id;
        context.Accounts.Remove(account);
        await context.SaveChangesAsync();

        // One that isn't in the Recycle Bin: none restored.
        var refused = await Assert.ThrowsAsync<SalesforceApiException>(() => context.Accounts.UndeleteAsync([id, keptId]));
        Assert.Equal("UNDELETE_FAILED", refused.ErrorCode);
        Assert.Null(_org.Find(id));

        // Another object's Id: refused before anything is restored.
        var contactId = _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Doe" });
        await Assert.ThrowsAsync<ArgumentException>(() => context.Accounts.UndeleteAsync([id, contactId]));
        Assert.Null(_org.Find(id));

        // The SOAP API's limits hold in memory too.
        await Assert.ThrowsAsync<ArgumentException>(() => ((ISalesforceSoapClient)context.Database.GetSalesforceClient()).UndeleteAsync(Enumerable.Repeat(id, 201).ToList()));

        var restored = await context.Accounts.UndeleteAsync([id]);

        Assert.Equal("Restored", Assert.Single(restored).Name);
        Assert.Equal(EntityState.Unchanged, context.Entry(restored[0]).State);
        Assert.NotNull(_org.Find(id));
    }

    [Fact]
    public async Task Duplicate_rules_run_on_new_and_saved_entities()
    {
        var existingId = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Acme" });
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Globex" });
        _org.AddDuplicateRule("Account", "Same_Name", (a, b) => string.Equals(a["Name"] as string, b["Name"] as string, StringComparison.OrdinalIgnoreCase));
        _org.AddDuplicateRule("Account", "Same_Site", (a, b) => a["Site"] != null && Equals(a["Site"], b["Site"]));   // a field none has: null
        await using var context = CreateContext();

        var unsaved = await context.FindDuplicatesAsync(new Account { Name = "ACME" });
        var copyId = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Acme" });
        var saved = await context.FindDuplicatesAsync(await context.Accounts.SingleAsync(a => a.Id == copyId));

        Assert.Equal(existingId, Assert.Single(unsaved.Matches).Id);
        Assert.Equal(existingId, Assert.Single(saved.Matches).Id);   // not itself
        Assert.Equal(["Same_Name", "Same_Site"], saved.Rules.Select(r => r.Name));
        Assert.Empty((await context.FindDuplicatesAsync(new Account { Name = "Initech" })).Matches);

        // Cleared with the org.
        _org.Clear();
        Assert.Empty((await context.FindDuplicatesAsync(new Account { Name = "Acme" })).Rules);
    }

    [Fact]
    public async Task FindDuplicatesAsync_leaves_the_entity_as_it_is()
    {
        await using var context = CreateContext();
        var contact = new Contact { LastName = "Doe", Account = new Account { Id = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Acme" }) } };

        await context.FindDuplicatesAsync(contact);

        Assert.Null(contact.AccountId);
    }

    private class BagContext(DbContextOptions options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.SharedTypeEntity<Dictionary<string, object>>("Account", b =>
            {
                b.ToSalesforceObject("Account");
                b.IndexerProperty<string>("Id");
                b.IndexerProperty<string>("Name");
                b.HasKey("Id");
            });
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
        public Account? Account { get; set; }
    }

    private class Lead
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public string? Company { get; set; }
    }
}
