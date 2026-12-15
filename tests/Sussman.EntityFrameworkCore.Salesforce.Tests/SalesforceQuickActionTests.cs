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
        var expected = new SalesforceQuickActionResult("00T000000000001AAA", true, true, "Call logged.", [], []);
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
