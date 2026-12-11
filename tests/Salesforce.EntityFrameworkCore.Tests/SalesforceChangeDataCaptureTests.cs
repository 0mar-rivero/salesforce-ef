using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Salesforce.PubSub;
using Salesforce.Rest;

namespace Salesforce.EntityFrameworkCore.Tests;

/// <summary>Change Data Capture events as typed entity changes.</summary>
public class SalesforceChangeDataCaptureTests
{
    private static readonly DateTimeOffset Commit = new(2026, 12, 11, 10, 0, 0, TimeSpan.Zero);

    private static SalesforceEvent Event(string changeType, Dictionary<string, object?> fields, string[] changed, string[]? nulled = null)
        => new("/data/AccountChangeEvent", "e1", "AAAB", "schema", fields,
            new SalesforceChangeEventHeader("Account", changeType, ["001A"], changed, nulled ?? [], [], Commit, "005U", "tx", 1, null));

    private static CrmContext CreateContext()
        => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(Substitute.For<ISalesforceClient>()).Options);

    [Fact]
    public void Creates_set_every_field_given_including_compound_components()
    {
        using var context = CreateContext();
        var fields = new Dictionary<string, object?>
        {
            ["Name"] = "Acme", ["Industry"] = null, ["Type"] = "Customer - Direct", ["AnnualRevenue"] = 1500.5,
            ["BillingAddress"] = new Dictionary<string, object?> { ["City"] = "Paris", ["Street"] = null },
            ["LastModifiedDate"] = Commit.ToUnixTimeMilliseconds(), ["FoundedOn"] = 20_000
        };

        var e = Event("CREATE", fields, []);
        var change = SalesforceChangeDataCaptureExtensions.ToChange<Account>(context.Model.FindEntityType(typeof(Account))!, e, e.ChangeEventHeader!);

        Assert.Equal(SalesforceChangeType.Create, change.ChangeType);
        Assert.Equal("001A", change.Entity.Id);
        Assert.Equal("Acme", change.Entity.Name);
        Assert.Equal(AccountType.CustomerDirect, change.Entity.Type);
        Assert.Equal(1500.5m, change.Entity.AnnualRevenue);
        Assert.Equal("Paris", change.Entity.BillingCity);
        Assert.Equal(Commit.UtcDateTime, change.Entity.LastModifiedDate);
        Assert.Equal(DateOnly.FromDayNumber(DateOnly.FromDateTime(DateTime.UnixEpoch).DayNumber + 20_000), change.Entity.FoundedOn);
        Assert.Equal(
            new[] { "AnnualRevenue", "BillingCity", "FoundedOn", "LastModifiedDate", "Name", "Type" },
            change.ChangedProperties.Order().ToArray());
    }

    [Fact]
    public void Updates_set_only_the_changed_and_nulled_fields()
    {
        using var context = CreateContext();
        var fields = new Dictionary<string, object?>
        {
            ["Name"] = null, ["Industry"] = null,
            ["BillingAddress"] = new Dictionary<string, object?> { ["City"] = "Lyon", ["Street"] = null }
        };
        var e = Event("UPDATE", fields, ["Industry", "BillingAddress.City"], ["Industry"]);

        var change = SalesforceChangeDataCaptureExtensions.ToChange<Account>(context.Model.FindEntityType(typeof(Account))!, e, e.ChangeEventHeader!);

        Assert.Equal(SalesforceChangeType.Update, change.ChangeType);
        Assert.Equal(new[] { "BillingCity", "Industry" }, change.ChangedProperties.Order().ToArray());
        Assert.Null(change.Entity.Industry);
        Assert.Equal("Lyon", change.Entity.BillingCity);
    }

    [Fact]
    public void Deletes_carry_only_the_Id_and_topics_follow_the_object_name()
    {
        using var context = CreateContext();
        var e = Event("DELETE", new Dictionary<string, object?> { ["Name"] = null }, []);

        var change = SalesforceChangeDataCaptureExtensions.ToChange<Account>(context.Model.FindEntityType(typeof(Account))!, e, e.ChangeEventHeader!);

        Assert.Equal(SalesforceChangeType.Delete, change.ChangeType);
        Assert.Equal("001A", change.Entity.Id);
        Assert.Empty(change.ChangedProperties);
        Assert.Equal("/data/AccountChangeEvent", SalesforceChangeDataCaptureExtensions.ChangeTopic(context.Model.FindEntityType(typeof(Account))!));
        Assert.Equal("/data/Invoice__ChangeEvent", SalesforceChangeDataCaptureExtensions.ChangeTopic(context.Model.FindEntityType(typeof(Invoice))!));
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
        public DbSet<Invoice> Invoices => Set<Invoice>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Account>().Property(a => a.FoundedOn).HasSalesforceFieldName("FoundedOn");
            modelBuilder.Entity<Invoice>().ToSalesforceObject("Invoice__c");
        }
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? Industry { get; set; } = "unset";
        public AccountType? Type { get; set; }
        public decimal? AnnualRevenue { get; set; }
        public string? BillingCity { get; set; }
        public DateTime? LastModifiedDate { get; set; }
        public DateOnly? FoundedOn { get; set; }
    }

    private enum AccountType
    {
        [System.Text.Json.Serialization.JsonStringEnumMemberName("Customer - Direct")] CustomerDirect
    }

    private class Invoice
    {
        public string Id { get; set; } = null!;
    }
}
