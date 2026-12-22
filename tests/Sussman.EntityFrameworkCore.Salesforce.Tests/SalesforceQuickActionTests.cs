using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>Quick actions run by entity: on its record's Id.</summary>
public class SalesforceQuickActionTests
{
    private const string AccountId = "001000000000001AAA";
    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();

    private CrmContext CreateContext() => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(_client).Options);

    [Fact]
    public async Task A_quick_action_runs_on_the_entitys_record()
    {
        var expected = new SalesforceQuickActionResult
        {
            Id = "00T000000000001AAA",
            IsSuccess = true,
            Created = true,
            SuccessMessage = "Call logged.",
            FeedItemIds = [],
            Errors = []
        };
        _client.InvokeQuickActionAsync("LogACall", AccountId, Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<CancellationToken>()).Returns(expected);
        await using var context = CreateContext();
        var account = new Account { Id = AccountId, Name = "Acme" };
        context.Attach(account);

        var result = await context.InvokeQuickActionAsync(account, "LogACall", new Dictionary<string, object?> { ["Subject"] = "Call" });
        await context.InvokeQuickActionAsync(account, "LogACall");

        Assert.Same(expected, result);
        await _client.Received(1).InvokeQuickActionAsync(
            "LogACall", AccountId, Arg.Is<IReadOnlyDictionary<string, object?>>(r => (string?)r["Subject"] == "Call"), Arg.Any<CancellationToken>());
        await _client.Received(1).InvokeQuickActionAsync(
            "LogACall", AccountId, Arg.Is<IReadOnlyDictionary<string, object?>>(r => r.Count == 0), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_unsaved_entity_or_a_blank_action_fails_clearly()
    {
        await using var context = CreateContext();
        var unsaved = context.Add(new Account { Name = "New" }).Entity;
        var saved = new Account { Id = AccountId };
        context.Attach(saved);

        Assert.Contains("call SaveChanges first", (await Assert.ThrowsAsync<InvalidOperationException>(() => context.InvokeQuickActionAsync(unsaved, "LogACall"))).Message);
        await Assert.ThrowsAsync<ArgumentException>(() => context.InvokeQuickActionAsync(saved, " "));
        Assert.Contains("isn't an entity type", (await Assert.ThrowsAsync<ArgumentException>(() => context.InvokeQuickActionAsync("not an entity", "LogACall"))).Message);
        Assert.Empty(_client.ReceivedCalls());
    }

    [Fact]
    public async Task The_action_name_is_checked_first_and_an_other_objects_action_is_refused()
    {
        _client.InvokeQuickActionAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<CancellationToken>())
            .Returns(new SalesforceQuickActionResult
            {
                Id = "001000000000001AAA",
                IsSuccess = true,
                Created = false,
                SuccessMessage = "Account edited.",
                FeedItemIds = [],
                Errors = []
            });
        await using var context = CreateContext();
        var unsaved = context.Add(new Account { Name = "New" }).Entity;
        var saved = new Account { Id = AccountId };
        context.Attach(saved);

        // A blank name is reported before the entity's missing Id.
        Assert.Equal("actionName", (await Assert.ThrowsAsync<ArgumentException>(() => context.InvokeQuickActionAsync(unsaved, ""))).ParamName);
        var other = await Assert.ThrowsAsync<ArgumentException>(() => context.InvokeQuickActionAsync(unsaved, "Contact._LightningRelatedContact"));
        Assert.Contains("'Contact._LightningRelatedContact' is an action of the Contact object, but 'Account' is a Account", other.Message);
        Assert.Empty(_client.ReceivedCalls());

        // The entity's own object's actions run, whatever their prefix's case.
        await context.InvokeQuickActionAsync(saved, "account.Update_Rating");
        await _client.Received(1).InvokeQuickActionAsync("account.Update_Rating", AccountId, Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<CancellationToken>());
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
    }
}
