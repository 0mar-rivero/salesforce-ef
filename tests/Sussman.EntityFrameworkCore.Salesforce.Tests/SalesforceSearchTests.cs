using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>SOSL searches (Search) composed with LINQ operators.</summary>
public class SalesforceSearchTests
{
    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();
    private readonly List<string> _searches = [];

    public SalesforceSearchTests()
    {
        _client.SearchAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _searches.Add(call.Arg<string>());
                return JsonSerializer.Deserialize<SalesforceQueryResult>("""
                    {"totalSize":2,"done":true,"records":[
                      {"attributes":{"type":"Account"},"Id":"001A","Name":"Acme","Industry":"Energy","Owner":{"Name":"Ann"}},
                      {"attributes":{"type":"Account"},"Id":"001B","Name":"Acme Labs","Industry":null,"Owner":null}]}
                    """)!;
            });
    }

    private CrmContext CreateContext() => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(_client).Options);

    [Fact]
    public void Search_runs_SOSL_and_materializes_tracked_entities()
    {
        using var context = CreateContext();

        var accounts = context.Accounts.Search("acme*").ToList();

        Assert.Equal("FIND {acme*} IN ALL FIELDS RETURNING Account(Id, Industry, Name, OwnerId)", _searches.Single());
        Assert.Equal(["Acme", "Acme Labs"], accounts.Select(a => a.Name));
        Assert.Equal(2, context.ChangeTracker.Entries().Count());
        _ = _client.DidNotReceiveWithAnyArgs().ExecuteSoqlAsync(default!);
    }

    [Fact]
    public void LINQ_operators_go_into_the_RETURNING_clause()
    {
        using var context = CreateContext();
        var industry = "Energy";

        _ = context.Accounts.Search("acme", SalesforceSearchScope.NameFields)
            .Where(a => a.Industry == industry)
            .OrderBy(a => a.Name)
            .Skip(10)
            .Take(5)
            .Select(a => new { a.Name, Owner = a.Owner!.Name })
            .ToList();

        Assert.Equal(
            "FIND {acme} IN NAME FIELDS RETURNING Account(Name, Owner.Name WHERE (Industry = 'Energy') ORDER BY Name ASC LIMIT 5 OFFSET 10)",
            _searches.Single());
    }

    [Fact]
    public void Terms_are_parameters_of_one_compiled_query_and_can_not_leave_the_braces()
    {
        using var context = CreateContext();

        _ = context.Accounts.Search("\"big deal\" AND NOT old").ToList();
        _ = context.Accounts.Search(@"x} RETURNING User(Id) \").ToList();
        _ = context.Accounts.Search(SalesforceSearch.Escape("O'Brien & Sons (UK) 50%-off?")).ToList();
        var query = context.Accounts.Search("acme").Select(a => a.Name);

        Assert.Equal(
        [
            "FIND {\"big deal\" AND NOT old} IN ALL FIELDS RETURNING Account(Id, Industry, Name, OwnerId)",
            @"FIND {x\} RETURNING User(Id) \\} IN ALL FIELDS RETURNING Account(Id, Industry, Name, OwnerId)",
            @"FIND {O\'Brien \& Sons \(UK\) 50%\-off\?} IN ALL FIELDS RETURNING Account(Id, Industry, Name, OwnerId)"
        ], _searches);
        Assert.StartsWith("FIND {:", query.ToQueryString());
    }

    [Fact]
    public void Unsupported_operators_fail_clearly()
    {
        using var context = CreateContext();

        Assert.Contains("can't be counted", Assert.Throws<InvalidOperationException>(() => context.Accounts.Search("acme").Count()).Message);
        Assert.Contains("child relationships", Assert.Throws<InvalidOperationException>(
            () => context.Accounts.Search("acme").Include(a => a.Contacts).ToList()).Message);
        Assert.Contains("WithUserMode", Assert.Throws<InvalidOperationException>(
            () => context.Accounts.Search("acme").WithUserMode().ToList()).Message);
        Assert.Throws<ArgumentException>(() => context.Accounts.Search(" "));
        Assert.Empty(_searches);
    }

    [Fact]
    public void Synchronous_searches_use_synchronous_IO()
    {
        var client = Substitute.For<ISalesforceClient, ISalesforceSyncClient>();
        ((ISalesforceSyncClient)client).SupportsSynchronousIO.Returns(true);
        ((ISalesforceSyncClient)client).Search(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new SalesforceQueryResult(0, true, null, []));
        using var context = new CrmContext(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(client).Options);

        Assert.Empty(context.Accounts.Search("acme").ToList());

        ((ISalesforceSyncClient)client).Received(1).Search(Arg.Any<string>(), Arg.Any<CancellationToken>());
        _ = client.DidNotReceiveWithAnyArgs().SearchAsync(default!);
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Account>().HasOne(a => a.Owner).WithMany().HasForeignKey(a => a.OwnerId);
            modelBuilder.Entity<Account>().HasMany(a => a.Contacts).WithOne().HasForeignKey(c => c.AccountId);
        }
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? Industry { get; set; }
        public string? OwnerId { get; set; }
        public User? Owner { get; set; }
        public List<Contact> Contacts { get; set; } = [];
    }

    private class User
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
    }

    private class Contact
    {
        public string Id { get; set; } = null!;
        public string? AccountId { get; set; }
    }
}
