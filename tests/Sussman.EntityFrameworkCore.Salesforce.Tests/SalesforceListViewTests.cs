using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>FromListViewAsync: a list view's query, selecting the entity's fields, composed with LINQ.</summary>
public class SalesforceListViewTests
{
    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();
    private readonly List<string> _executedSoql = [];

    // As Salesforce describes them (verified against an org).
    private const string MyAccounts = "SELECT Name, Site, toLabel(BillingStateCode), Phone, toLabel(Type), Owner.Alias, Id, CreatedDate, LastModifiedDate, "
                                      + "SystemModstamp, Owner.Id, OwnerId FROM Account USING SCOPE mine ORDER BY Name ASC NULLS LAST, Id ASC NULLS LAST";

    private const string NewThisWeek = "SELECT Name, Site, Phone, Id, CreatedDate FROM Account WHERE CreatedDate = THIS_WEEK ORDER BY Name ASC NULLS LAST, Id ASC NULLS LAST";

    public SalesforceListViewTests()
    {
        _client.GetListViewsAsync("Account", Arg.Any<CancellationToken>()).Returns(
        [
            new SalesforceListView("00B000000000001AAA", "MyAccounts", "My Accounts"),
            new SalesforceListView("00B000000000002AAA", "NewThisWeek", "New This Week"),
            new SalesforceListView("00B000000000003AAA", "Kanban", "Kanban", SoqlCompatible: false),
            new SalesforceListView("00B000000000004AAA", "MyDeals", "Deals"),
            new SalesforceListView("00B000000000005AAA", "SharedDeals", "Deals")
        ]);
        _client.DescribeListViewAsync("Account", "00B000000000003AAA", Arg.Any<CancellationToken>())
            .Returns(new SalesforceListViewDescription("00B000000000003AAA", null!, []));
        _client.DescribeListViewAsync("Account", "00B000000000009AAA", Arg.Any<CancellationToken>())
            .Returns(new SalesforceListViewDescription("00B000000000009AAA", "SELECT Name, Id FROM Contact ORDER BY Name ASC NULLS LAST", []));
        _client.ExecuteSoqlAsync(Arg.Is<string>(q => q.StartsWith("SELECT Id, DeveloperName FROM RecordType")), Arg.Any<CancellationToken>())
            .Returns(JsonSerializer.Deserialize<SalesforceQueryResult>("""{"totalSize":0,"done":true,"records":[]}""")!);
        _client.DescribeListViewAsync("Account", "00B000000000001AAA", Arg.Any<CancellationToken>())
            .Returns(new SalesforceListViewDescription("00B000000000001AAA", MyAccounts, [], "mine"));
        _client.DescribeListViewAsync("Account", "00B000000000002AAA", Arg.Any<CancellationToken>())
            .Returns(new SalesforceListViewDescription("00B000000000002AAA", NewThisWeek, [], "everything"));
        _client.When(c => c.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call => _executedSoql.Add(call.Arg<string>()));
        _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => JsonSerializer.Deserialize<SalesforceQueryResult>("""{"totalSize":1,"done":true,"records":[{"Id":"001","Name":"Acme","Industry":null,"RecordType":{"DeveloperName":"Partner"}}]}""")!);
    }

    private CrmContext CreateContext() => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(_client).Options);

    [Fact]
    public async Task A_list_view_s_query_selects_the_entity_s_fields()
    {
        await using var context = CreateContext();

        var accounts = await (await context.Accounts.FromListViewAsync("MyAccounts")).ToListAsync();

        Assert.Equal("SELECT Id, Industry, Name, RecordType.DeveloperName FROM Account USING SCOPE mine ORDER BY Name ASC NULLS LAST, Id ASC NULLS LAST", _executedSoql.Single());
        Assert.Equal("Acme", Assert.Single(accounts).Name);
        Assert.Equal(EntityState.Unchanged, context.Entry(accounts[0]).State);
    }

    [Fact]
    public async Task LINQ_composes_onto_the_view()
    {
        await using var context = CreateContext();

        // By label or by Id too.
        await (await context.Accounts.FromListViewAsync("new this week")).Where(a => a.Industry == "Energy").OrderBy(a => a.Name).Take(10).ToListAsync();
        await (await context.Accounts.FromListViewAsync("00B000000000001AAA")).Where(a => a.Industry == "Energy").CountAsync();

        Assert.Equal(
        [
            "SELECT Id, Industry, Name, RecordType.DeveloperName FROM Account WHERE (CreatedDate = THIS_WEEK) AND (Industry = 'Energy') ORDER BY Name ASC LIMIT 10",
            "SELECT COUNT() FROM Account USING SCOPE mine WHERE (Industry = 'Energy')"
        ], _executedSoql);
        await _client.Received(1).GetListViewsAsync("Account", Arg.Any<CancellationToken>());   // by label; by Id needs none
    }

    [Fact]
    public async Task Unknown_or_non_SOQL_views_fail_clearly()
    {
        await using var context = CreateContext();

        var unknown = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Accounts.FromListViewAsync("Nope"));
        Assert.Contains("MyAccounts, NewThisWeek, Kanban", unknown.Message);
        await Assert.ThrowsAsync<NotSupportedException>(() => context.Accounts.FromListViewAsync("Kanban"));

        // By Id: a view that isn't SOQL, or another object's.
        await Assert.ThrowsAsync<NotSupportedException>(() => context.Accounts.FromListViewAsync("00B000000000003AAA"));
        Assert.Contains("a view of 'Contact'", (await Assert.ThrowsAsync<InvalidOperationException>(() => context.Accounts.FromListViewAsync("00B000000000009AAA"))).Message);

        // A label several views share.
        Assert.Contains("MyDeals, SharedDeals", (await Assert.ThrowsAsync<InvalidOperationException>(() => context.Accounts.FromListViewAsync("deals"))).Message);
    }

    [Fact]
    public async Task A_record_type_s_entities_keep_their_record_type_filter()
    {
        await using var context = CreateContext();

        await (await context.Partners.FromListViewAsync("NewThisWeek")).ToListAsync();
        await (await context.Partners.FromListViewAsync("MyAccounts")).ToListAsync();

        Assert.Equal(
        [
            "SELECT Id, Industry, Name, RecordType.DeveloperName FROM Account WHERE (CreatedDate = THIS_WEEK) AND ((RecordType.DeveloperName = 'Partner')) ORDER BY Name ASC NULLS LAST, Id ASC NULLS LAST",
            "SELECT Id, Industry, Name, RecordType.DeveloperName FROM Account USING SCOPE mine WHERE (RecordType.DeveloperName = 'Partner') ORDER BY Name ASC NULLS LAST, Id ASC NULLS LAST"
        ], _executedSoql);
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
        public DbSet<PartnerAccount> Partners => Set<PartnerAccount>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<PartnerAccount>().HasSalesforceRecordType("Partner");
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? Industry { get; set; }
    }

    private class PartnerAccount : Account;
}
