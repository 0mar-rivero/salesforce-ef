using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.Salesforce.PubSub;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>Change Data Capture events as typed entity changes.</summary>
public class SalesforceChangeDataCaptureTests
{
    private static readonly DateTimeOffset Commit = new(2026, 12, 11, 10, 0, 0, TimeSpan.Zero);

    private static SalesforceEvent Event(
        string changeType, Dictionary<string, object?> fields, string[] changed, string[]? nulled = null, string[]? diff = null)
        => new() { Topic = "/data/AccountChangeEvent", EventId = "e1", ReplayId = "AAAB", SchemaId = "schema", Fields = fields,
            ChangeEventHeader = new SalesforceChangeEventHeader
            {
                EntityName = "Account",
                ChangeType = changeType,
                RecordIds = ["001A"],
                ChangedFields = changed,
                NulledFields = nulled ?? [],
                DiffFields = diff ?? [],
                CommitTimestamp = Commit,
                CommitUser = "005U",
                TransactionKey = "tx",
                SequenceNumber = 1,
                ChangeOrigin = null
            } };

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
    public void Fields_sent_as_a_diff_are_reported_stale_not_set()
    {
        using var context = CreateContext();
        var e = Event("UPDATE", new Dictionary<string, object?> { ["Description"] = "@@ -1 +1 @@\n-old\n+new\n", ["Name"] = "Acme" },
            ["Description", "Name"], diff: ["Description"]);

        var change = SalesforceChangeDataCaptureExtensions.ToChange<Account>(context.Model.FindEntityType(typeof(Account))!, e, e.ChangeEventHeader!);

        Assert.Null(change.Entity.Description);
        Assert.Equal(["Description"], change.StaleProperties);
        Assert.Equal(["Name"], change.ChangedProperties);
    }

    [Fact]
    public async Task Entities_without_a_parameterless_constructor_fail_before_subscribing()
    {
        await using var provider = new ServiceCollection()
            .AddScoped(_ => Substitute.For<ISalesforcePubSubClient>())
            .AddDbContext<BoundContext>(o => o.UseSalesforce(Substitute.For<ISalesforceClient>()))
            .BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<BoundContext>();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in context.Set<Bound>().SubscribeChangesAsync())
            {
            }
        });

        Assert.Contains("parameterless constructor", exception.Message);
        _ = scope.ServiceProvider.GetRequiredService<ISalesforcePubSubClient>().DidNotReceiveWithAnyArgs().SubscribeAsync(default!);
    }

#pragma warning disable SFEXP001 // Managed subscriptions are experimental.
    [Fact]
    public async Task Changes_can_come_through_a_managed_subscription()
    {
        var pubSub = Substitute.For<ISalesforcePubSubClient>();
        pubSub.SubscribeManagedAsync("Account_Sync", Arg.Any<SalesforceManagedSubscribeOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Events(Event("DELETE", [], [])));
        await using var provider = new ServiceCollection()
            .AddScoped(_ => pubSub)
            .AddDbContext<CrmContext>(o => o.UseSalesforce(Substitute.For<ISalesforceClient>()))
            .BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CrmContext>();

        var change = await context.Accounts.SubscribeManagedChangesAsync("Account_Sync").SingleAsync();

        Assert.Equal(SalesforceChangeType.Delete, change.ChangeType);
        Assert.Equal("001A", change.Entity.Id);
    }
#pragma warning restore SFEXP001

    [Fact]
    public async Task Pooled_contexts_resolve_the_client_in_a_scope()
    {
        var pubSub = Substitute.For<ISalesforcePubSubClient>();
        pubSub.SubscribeAsync("/data/AccountChangeEvent", Arg.Any<SalesforceSubscribeOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Events(Event("DELETE", [], [])));
        await using var provider = new ServiceCollection()
            .AddScoped(_ => pubSub)
            .AddDbContextPool<CrmContext>(o => o.UseSalesforce(Substitute.For<ISalesforceClient>()))
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var scope = provider.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CrmContext>();

        var changes = new List<SalesforceEntityChange<Account>>();
        await foreach (var change in context.Accounts.SubscribeChangesAsync())
        {
            changes.Add(change);
        }

        Assert.Equal("001A", Assert.Single(changes).Entity.Id);
    }

    private static async IAsyncEnumerable<SalesforceEvent> Events(params SalesforceEvent[] events)
    {
        foreach (var e in events)
        {
            await Task.Yield();
            yield return e;
        }
    }

    private class BoundContext(DbContextOptions<BoundContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<Bound>();
    }

    private class Bound(string name)
    {
        public string Id { get; set; } = null!;
        public string Name { get; set; } = name;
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

    private class CrmContext(DbContextOptions<CrmContext> options) : DbContext(options)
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
        public string? Description { get; set; }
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
