using Microsoft.EntityFrameworkCore;
using Sussman.EntityFrameworkCore.Salesforce.Testing;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>GetPicklistAsync: a property's picklist values, for its entity type's record type (here against an in-memory org).</summary>
public class SalesforcePicklistTests
{
    private readonly InMemorySalesforceOrg _org = new();
    private readonly string _partnerType;

    public SalesforcePicklistTests()
    {
        _partnerType = _org.AddRecordType("Account", "Partner");
        _org.SetPicklist("Account", new SalesforcePicklistField("Industry",
            [new("Agriculture", "Agriculture", []), new("Banking", "Banking", []), new("Retail", "Retail", [])], null, new Dictionary<string, int>()));
        _org.SetPicklist("Account", new SalesforcePicklistField("Industry",
            [new("Retail", "Retail (partners)", [])], "Retail", new Dictionary<string, int>()), _partnerType);
        _org.SetPicklist("Account", new SalesforcePicklistField("Rating",
            [new("Hot", "Hot", [])], null, new Dictionary<string, int>()));
    }

    private CrmContext CreateContext() => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforceInMemory(_org).Options);

    [Fact]
    public async Task A_property_s_values_are_those_of_its_record_type()
    {
        await using var context = CreateContext();

        var all = await context.Accounts.GetPicklistAsync(a => a.Industry);
        var partners = await context.Partners.GetPicklistAsync(p => p.Industry);
        var explicitType = await context.Accounts.GetPicklistAsync(a => a.Industry, _partnerType);

        Assert.Equal(["Agriculture", "Banking", "Retail"], all.Values.Select(v => v.Value));
        Assert.Equal(("Retail (partners)", "Retail"), (partners.LabelOf("Retail"), partners.DefaultValue));
        Assert.Equal(partners, explicitType);

        // Either length of the record type's Id; a record type the org doesn't have fails, as in Salesforce.
        Assert.Equal(partners, await context.Accounts.GetPicklistAsync(a => a.Industry, _partnerType[..15]));
        await Assert.ThrowsAsync<Sussman.Salesforce.SalesforceApiException>(() => context.Accounts.GetPicklistAsync(a => a.Industry, "012000000000999AAA"));
        await Assert.ThrowsAsync<ArgumentException>(() => context.Accounts.GetPicklistAsync(a => a.Industry, " "));
    }

    [Fact]
    public async Task All_picklists_of_an_object_are_read_at_once()
    {
        await using var context = CreateContext();

        var picklists = await context.Partners.GetPicklistsAsync();

        Assert.Equal(["Industry", "Rating"], picklists.Keys.Order());
        Assert.Equal("Retail (partners)", picklists["Industry"].Values.Single().Label);
    }

    [Fact]
    public async Task Fields_that_aren_t_picklists_fail_clearly()
    {
        await using var context = CreateContext();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Accounts.GetPicklistAsync(a => a.Name));
        Assert.Contains("'Account.Name'", exception.Message);
        Assert.Contains("isn't a picklist field", exception.Message);
        await Assert.ThrowsAsync<ArgumentException>(() => context.Accounts.GetPicklistAsync(a => a.Name!.Length));
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
        public DbSet<PartnerAccount> Partners => Set<PartnerAccount>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Account>().Property(a => a.Industry).HasSalesforceFieldName("Industry");
            modelBuilder.Entity<PartnerAccount>().HasSalesforceRecordType("Partner");
        }
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? Industry { get; set; }
    }

    private class PartnerAccount : Account;
}
