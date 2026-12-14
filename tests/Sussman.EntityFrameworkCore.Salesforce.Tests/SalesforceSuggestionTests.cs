using Microsoft.EntityFrameworkCore;
using Sussman.EntityFrameworkCore.Salesforce.Testing;
using Sussman.Salesforce;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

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

    [Fact]
    public async Task Each_typed_word_must_start_a_word_of_the_name()
    {
        var zebulon = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Zebulon Ultra" });
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Zebulon Basic" });
        var doe = _org.Add("Contact", new Dictionary<string, object?> { ["FirstName"] = "Jane", ["LastName"] = "Doe" });
        await using var context = CreateContext();

        Assert.Equal([zebulon], (await context.Accounts.SuggestAsync("zeb ul")).Select(a => a.Id));
        Assert.Equal([doe], (await context.Contacts.SuggestAsync("jan do")).Select(c => c.Id));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => context.Accounts.SuggestAsync("zeb", limit: 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _org.Client.SuggestAsync("Account", "zeb", limit: 0));
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
        public DbSet<Contact> Contacts => Set<Contact>();
    }

    private class Contact
    {
        public string Id { get; set; } = null!;
        public string? FirstName { get; set; }
        public string? LastName { get; set; }
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
    }
}
