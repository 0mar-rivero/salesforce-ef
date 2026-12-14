using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>Several Search() queries run as one SOSL request (context.SearchAsync).</summary>
public class SalesforceMultiSearchTests
{
    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();
    private readonly List<string> _searches = [];

    public SalesforceMultiSearchTests()
    {
        _client.SearchAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _searches.Add(call.Arg<string>());
                return JsonSerializer.Deserialize<SalesforceQueryResult>("""
                    {"totalSize":3,"done":true,"records":[
                      {"attributes":{"type":"Account"},"Id":"001A","Name":"Acme"},
                      {"attributes":{"type":"Contact"},"Id":"003A","LastName":"Acme-Smith","AccountId":"001A"},
                      {"attributes":{"type":"Account"},"Id":"001B","Name":"Acme Labs"}]}
                    """)!;
            });
    }

    private CrmContext CreateContext() => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(_client).Options);

    [Fact]
    public async Task Searches_over_several_objects_are_one_request()
    {
        await using var context = CreateContext();
        var terms = "acme*";

        var results = await context.SearchAsync(
            context.Accounts.Search(terms).OrderBy(a => a.Name).Take(10),
            context.Contacts.Search(terms).Select(c => new ContactName(c.Id, c.LastName)));

        Assert.Equal(
            "FIND {acme*} IN ALL FIELDS RETURNING Account(Id, Name ORDER BY Name ASC LIMIT 10), Contact(Id, LastName)",
            _searches.Single());
        Assert.Equal(["Acme", "Acme Labs"], results.Of<Account>().Select(a => a.Name));
        Assert.Equal("Acme-Smith", results.Of<ContactName>().Single().LastName);
        Assert.Equal(2, results.Count);
        Assert.Equal(2, context.ChangeTracker.Entries<Account>().Count());

        // The context is back to normal afterwards.
        _ = await context.Accounts.Search(terms).ToListAsync();
        Assert.Equal("FIND {acme*} IN ALL FIELDS RETURNING Account(Id, Name)", _searches[1]);
    }

    [Fact]
    public async Task Searches_must_share_their_terms_and_return_different_objects()
    {
        await using var context = CreateContext();

        var terms = await Assert.ThrowsAsync<ArgumentException>(() =>
            context.SearchAsync(context.Accounts.Search("acme"), context.Contacts.Search("smith")));
        var objects = await Assert.ThrowsAsync<ArgumentException>(() =>
            context.SearchAsync(context.Accounts.Search("acme"), context.Accounts.Search("acme").Where(a => a.Name != null)));
        var notSearch = await Assert.ThrowsAsync<ArgumentException>(() =>
            context.SearchAsync(context.Accounts.Search("acme"), context.Contacts));

        Assert.Contains("same terms and scope", terms.Message);
        Assert.Contains("Two searches return 'Account' records", objects.Message);
        Assert.Contains("must be a Search()", notSearch.Message);
        Assert.Empty(_searches);

        // Nothing was sent, not even the query that isn't a search.
        _ = _client.DidNotReceiveWithAnyArgs().ExecuteSoqlAsync(default!);
        Assert.Empty(context.ChangeTracker.Entries());
    }

    [Fact]
    public async Task A_querys_own_error_is_reported()
    {
        await using var context = CreateContext();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            context.SearchAsync(context.Accounts.Search("acme").Where(a => a.Contacts.Any()), context.Contacts.Search("acme")));

        Assert.Contains("filtered by child records", exception.Message);
    }

    [Fact]
    public async Task Values_evaluated_again_when_replayed_still_get_their_records()
    {
        await using var context = CreateContext();
        using var cancellation = new CancellationTokenSource();
        var changing = new ChangingValue();

        // The parameter's value (so the SOSL text) differs between the capture and the replay.
        var results = await context.SearchAsync(cancellation.Token,
            context.Accounts.Search("acme").Where(a => a.Name != changing.Next),
            context.Contacts.Search("acme"));

        Assert.Equal(2, results.Of<Account>().Count);
        Assert.Single(results.Of<Contact>());
    }

    private sealed record ContactName(string Id, string? LastName);

    private sealed class ChangingValue
    {
        private int _calls;

        public string Next => "value-" + _calls++;
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
        public DbSet<Contact> Contacts => Set<Contact>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Account>().HasMany(a => a.Contacts).WithOne().HasForeignKey(c => c.AccountId);
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public List<Contact> Contacts { get; set; } = [];
    }

    private class Contact
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public string? AccountId { get; set; }
    }
}
