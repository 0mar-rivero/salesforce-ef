using Microsoft.EntityFrameworkCore;
using Sussman.EntityFrameworkCore.Salesforce.Testing;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>Recently viewed records and record counts, against an in-memory org.</summary>
public class SalesforceRecentlyViewedTests
{
    private readonly InMemorySalesforceOrg _org = new();

    private CrmContext CreateContext() => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforceInMemory(_org).Options);

    [Fact]
    public async Task Recently_viewed_records_come_last_viewed_first()
    {
        var older = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Older", ["LastViewedDate"] = "2026-12-01T10:00:00.000+0000" });
        var newer = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Newer", ["LastViewedDate"] = "2026-12-14T10:00:00.000+0000" });
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Never viewed" });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Doe", ["LastViewedDate"] = "2026-12-15T10:00:00Z" });   // another form of timestamp
        _org.Add("Case", new Dictionary<string, object?> { ["Subject"] = "Broken", ["LastViewedDate"] = 42 });                     // not one: skipped
        await using var context = CreateContext();

        var accounts = await context.Accounts.GetRecentlyViewedAsync();
        var any = await context.Database.GetSalesforceClient().GetRecentlyViewedAsync(limit: 2);

        Assert.Equal([newer, older], accounts.Select(a => a.Id));
        Assert.All(accounts, a => Assert.Equal(EntityState.Unchanged, context.Entry(a).State));
        Assert.Equal([("Contact", "Doe"), ("Account", "Newer")], any.Select(r => (r.ObjectName, r.Name)));
        Assert.Equal(new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero), any[0].LastViewedDate);
        Assert.Single(await context.Accounts.GetRecentlyViewedAsync(limit: 1));
        await Assert.ThrowsAsync<ArgumentException>(() => context.Database.GetSalesforceClient().GetRecentlyViewedAsync("Account' OR"));
    }

    [Fact]
    public async Task A_record_type_s_entities_get_their_recent_records()
    {
        var partnerType = _org.AddRecordType("Account", "Partner");
        var partner = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Partner", ["RecordTypeId"] = partnerType, ["LastViewedDate"] = "2026-12-01T10:00:00.000+0000" });

        // Newer customer accounts, viewed after it: the partner account still comes back for a limit of 1.
        for (var i = 0; i < 3; i++)
        {
            _org.Add("Account", new Dictionary<string, object?> { ["Name"] = $"Customer {i}", ["LastViewedDate"] = $"2026-12-1{i + 2}T10:00:00.000+0000" });
        }

        await using var context = CreateContext();

        Assert.Equal(partner, Assert.Single(await context.Partners.GetRecentlyViewedAsync(1)).Id);
        Assert.Equal(4, (await context.Accounts.GetRecentlyViewedAsync(10)).Count);
    }

    [Fact]
    public async Task Entities_keyed_by_something_else_than_their_Id_are_refused()
    {
        await using var context = new KeyedContext(new DbContextOptionsBuilder<KeyedContext>().UseSalesforceInMemory(_org).Options);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Products.GetRecentlyViewedAsync());
        Assert.Contains("mapped to Id", exception.Message);
    }

    private class KeyedContext(DbContextOptions<KeyedContext> options) : DbContext(options)
    {
        public DbSet<Product> Products => Set<Product>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Product>(b =>
            {
                b.ToSalesforceObject("Product2");
                b.HasKey(p => p.Code);
                b.Property(p => p.Code).HasSalesforceFieldName("ProductCode");
            });
    }

    private class Product
    {
        public string Code { get; set; } = null!;
    }

    [Fact]
    public async Task Records_are_counted_by_object()
    {
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "A" });
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "B" });
        await using var context = CreateContext();
        var client = context.Database.GetSalesforceClient();

        var counts = await client.GetRecordCountsAsync(["Account", "Lead"]);

        Assert.Equal((2L, 0L), (counts["account"], counts["Lead"]));
        Assert.Equal(2, (await client.GetRecordCountsAsync())["Account"]);
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetRecordCountsAsync([]));
        Assert.Equal(2, (await client.GetRecordCountsAsync(["Account", "account"]))["Account"]);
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
    }

    private class PartnerAccount : Account;
}
