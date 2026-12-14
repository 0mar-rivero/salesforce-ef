using Microsoft.EntityFrameworkCore;
using Salesforce.EntityFrameworkCore.Testing;

namespace Salesforce.EntityFrameworkCore.Tests;

/// <summary>set.SuggestAsync: type-ahead suggestions as entities (here from an in-memory org).</summary>
public class SalesforceSuggestionTests
{
    private readonly InMemorySalesforceOrg _org = new();

    private CrmContext CreateContext() => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforceInMemory(_org).Options);

    [Fact]
    public async Task Records_whose_name_matches_are_suggested_in_order()
    {
        var first = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Zebulon Inc" });
        var second = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "The Zebra Co" });
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Acme" });
        await using var context = CreateContext();

        var accounts = await context.Accounts.SuggestAsync("zeb");

        Assert.Equal([first, second], accounts.Select(a => a.Id));
        Assert.Single(await context.Accounts.SuggestAsync("zeb", limit: 1));
        Assert.Empty(await context.Accounts.SuggestAsync("nothing"));
        Assert.Equal("INVALID_SEARCH", (await Assert.ThrowsAsync<SalesforceApiException>(() => context.Accounts.SuggestAsync("ze"))).ErrorCode);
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
