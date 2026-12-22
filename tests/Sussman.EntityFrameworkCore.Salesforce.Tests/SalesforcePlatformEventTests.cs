using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Sussman.Salesforce.PubSub;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>Platform Events as entities: subscribing and publishing through the Pub/Sub API.</summary>
public class SalesforcePlatformEventTests
{
    private readonly ISalesforcePubSubClient _pubSub = Substitute.For<ISalesforcePubSubClient>();

    private (ServiceProvider Services, EventContext Context) Create()
    {
        var services = new ServiceCollection()
            .AddScoped(_ => _pubSub)
            .AddDbContext<EventContext>(o => o.UseSalesforce(Substitute.For<ISalesforceClient>()))
            .BuildServiceProvider();
        return (services, services.CreateScope().ServiceProvider.GetRequiredService<EventContext>());
    }

    private static async IAsyncEnumerable<SalesforceEvent> Events(params SalesforceEvent[] events)
    {
        foreach (var e in events)
        {
            await Task.Yield();
            yield return e;
        }
    }

    [Fact]
    public async Task Events_are_received_as_entities()
    {
        var at = new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero);
        _pubSub.SubscribeAsync("/event/Order_Shipped__e", Arg.Any<SalesforceSubscribeOptions?>(), Arg.Any<CancellationToken>()).Returns(Events(
            new SalesforceEvent { Topic = "/event/Order_Shipped__e", EventId = "u1", ReplayId = "AAAB", SchemaId = "s", Fields = new Dictionary<string, object?>
            {
                ["Order_Number__c"] = "42", ["Amount__c"] = 12.5, ["Ship_Date__c"] = 20_000, ["Shipped_At__c"] = at.ToUnixTimeMilliseconds(),
                ["Carrier__c"] = "Fast Freight", ["CreatedById"] = "005A"
            }, ChangeEventHeader = null }));
        var (services, context) = Create();
        await using var _ = services;

        var message = await context.Shipments.SubscribeAsync().SingleAsync();

        Assert.Equal("AAAB", message.ReplayId);
        Assert.Equal("42", message.Entity.OrderNumber);
        Assert.Equal(12.5m, message.Entity.Amount);
        Assert.Equal(DateOnly.FromDayNumber(DateOnly.FromDateTime(DateTime.UnixEpoch).DayNumber + 20_000), message.Entity.ShipDate);
        Assert.Equal(at.UtcDateTime, message.Entity.ShippedAt);
        Assert.Equal(Carrier.FastFreight, message.Entity.Carrier);
    }

    [Fact]
    public async Task Events_are_published_with_their_mapped_values()
    {
        IReadOnlyList<IReadOnlyDictionary<string, object?>>? published = null;
        _pubSub.PublishAsync("/event/Order_Shipped__e", Arg.Do<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(p => published = p), Arg.Any<CancellationToken>())
            .Returns([new SalesforcePublishResult("AAAC", null)]);
        var (services, context) = Create();
        await using var _ = services;

        var results = await context.Shipments.PublishAsync([new OrderShipped
        {
            OrderNumber = "42", Amount = 12.5m, ShipDate = new DateOnly(2026, 12, 11), ShippedAt = new DateTime(2026, 12, 11, 10, 0, 0, DateTimeKind.Utc),
            Carrier = Carrier.FastFreight
        }]);

        Assert.True(results.Single().IsSuccess);
        var fields = Assert.Single(published!);
        Assert.Equal("42", fields["Order_Number__c"]);
        Assert.Equal(12.5m, fields["Amount__c"]);
        Assert.Equal("2026-12-11", fields["Ship_Date__c"]);
        Assert.Equal("2026-12-11T10:00:00.000Z", fields["Shipped_At__c"]);
        Assert.Equal("Fast Freight", fields["Carrier__c"]);
        Assert.False(fields.ContainsKey("Id"));
    }

#pragma warning disable SFEXP001 // Managed subscriptions are experimental.
    [Fact]
    public async Task Managed_subscriptions_deliver_typed_events()
    {
        _pubSub.SubscribeManagedAsync("Shipments_Sync", Arg.Any<SalesforceManagedSubscribeOptions?>(), Arg.Any<CancellationToken>()).Returns(Events(
            new SalesforceEvent
            {
                Topic = "managed:Shipments_Sync",
                EventId = "u1",
                ReplayId = "AAAD",
                SchemaId = "s",
                Fields = new Dictionary<string, object?> { ["Order_Number__c"] = "7" },
                ChangeEventHeader = null
            }));
        var (services, context) = Create();
        await using var disposable = services;

        var message = await context.Shipments.SubscribeManagedAsync("Shipments_Sync").SingleAsync();

        Assert.Equal("7", message.Entity.OrderNumber);
        Assert.Equal("AAAD", message.ReplayId);
        _ = _pubSub.DidNotReceiveWithAnyArgs().SubscribeAsync(default!);
    }

    [Fact]
    public async Task A_managed_subscription_on_another_topic_is_rejected()
    {
        _pubSub.SubscribeManagedAsync("Account_Sync", Arg.Any<SalesforceManagedSubscribeOptions?>(), Arg.Any<CancellationToken>()).Returns(Events(
            new SalesforceEvent
            {
                Topic = "managed:Account_Sync",
                EventId = "u1",
                ReplayId = "AAAE",
                SchemaId = "s",
                Fields = new Dictionary<string, object?>(),
                ChangeEventHeader = null,
                EventName = "AccountChangeEvent"
            }));
        var (services, context) = Create();
        await using var disposable = services;

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () => await context.Shipments.SubscribeManagedAsync("Account_Sync").ToListAsync());

        Assert.Contains("delivers AccountChangeEvent events, not the Order_Shipped__e events", exception.Message);
    }
#pragma warning restore SFEXP001

    [Fact]
    public async Task Mistakes_fail_when_called()
    {
        var (services, context) = Create();
        await using var disposable = services;

        // Not at the first MoveNextAsync: when called.
        Assert.Throws<InvalidOperationException>(() => context.Set<Bound>().SubscribeAsync());
        await Assert.ThrowsAsync<ArgumentException>(() => context.Shipments.PublishAsync([null!]));
        _ = _pubSub.DidNotReceiveWithAnyArgs().SubscribeAsync(default!);
    }

    [Fact]
    public async Task Only_Platform_Events_have_event_topics()
    {
        var (services, context) = Create();
        await using var _ = services;

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Accounts.PublishAsync([new Account()]));

        Assert.Contains("isn't a Platform Event", exception.Message);
        Assert.Contains("SubscribeChangesAsync", exception.Message);
    }

    private class EventContext(DbContextOptions<EventContext> options) : DbContext(options)
    {
        public DbSet<OrderShipped> Shipments => Set<OrderShipped>();
        public DbSet<Account> Accounts => Set<Account>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Bound>().ToSalesforceObject("Bound__e");
            modelBuilder.Entity<OrderShipped>(b =>
            {
                b.ToSalesforceObject("Order_Shipped__e");
                b.Property(e => e.OrderNumber).HasSalesforceFieldName("Order_Number__c");
                b.Property(e => e.Amount).HasSalesforceFieldName("Amount__c");
                b.Property(e => e.ShipDate).HasSalesforceFieldName("Ship_Date__c");
                b.Property(e => e.ShippedAt).HasSalesforceFieldName("Shipped_At__c");
                b.Property(e => e.Carrier).HasSalesforceFieldName("Carrier__c");
            });
        }
    }

    private class Bound(string message)
    {
        public string? Id { get; set; }
        public string Message { get; set; } = message;
    }

    private class OrderShipped
    {
        public string? Id { get; set; }
        public string? OrderNumber { get; set; }
        public decimal? Amount { get; set; }
        public DateOnly? ShipDate { get; set; }
        public DateTime? ShippedAt { get; set; }
        public Carrier? Carrier { get; set; }
    }

    private enum Carrier
    {
        [System.Text.Json.Serialization.JsonStringEnumMemberName("Fast Freight")] FastFreight
    }

    private class Account
    {
        public string Id { get; set; } = null!;
    }
}
