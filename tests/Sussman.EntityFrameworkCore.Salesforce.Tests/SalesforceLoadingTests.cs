using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>Explicit loading (Entry(...).Collection/Reference(...).Load) and lazy loading proxies.</summary>
public class SalesforceLoadingTests
{
    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();
    private readonly List<string> _executedSoql = [];

    public SalesforceLoadingTests()
    {
        _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var soql = call.Arg<string>();
                _executedSoql.Add(soql);
                var records = soql.Contains("FROM Contact")
                    ? """[{"attributes":{"type":"Contact"},"Id":"003A","AccountId":"001A","LastName":"Smith"},{"attributes":{"type":"Contact"},"Id":"003B","AccountId":"001A","LastName":"Jones"}]"""
                    : """[{"attributes":{"type":"Account"},"Id":"001A","Name":"Acme"}]""";
                return JsonSerializer.Deserialize<SalesforceQueryResult>($$"""{"totalSize":1,"done":true,"records":{{records}}}""")!;
            });
    }

    [Fact]
    public async Task Collections_and_references_load_explicitly()
    {
        await using var context = new CrmContext(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(_client).Options);
        var account = await context.Accounts.SingleAsync();

        await context.Entry(account).Collection(a => a.Contacts).LoadAsync();
        var smith = account.Contacts.Single(c => c.LastName == "Smith");
        context.Entry(smith).Reference(c => c.Account).Load(); // already fixed up: no query
        var filtered = await context.Entry(account).Collection(a => a.Contacts).Query().Where(c => c.LastName == "Jones").CountAsync();

        Assert.Equal(2, account.Contacts.Count);
        Assert.Same(account, smith.Account);
        Assert.Equal(
        [
            "SELECT Id, Name FROM Account LIMIT 2",
            "SELECT Id, AccountId, LastName FROM Contact WHERE (AccountId = '001A')",
            "SELECT COUNT() FROM Contact WHERE ((AccountId = '001A') AND (LastName = 'Jones'))"
        ], _executedSoql);
        Assert.True(context.Entry(account).Collection(a => a.Contacts).IsLoaded);
    }

    [Fact]
    public async Task Lazy_loading_proxies_load_navigations_on_first_access()
    {
        await using var context = new LazyContext(new DbContextOptionsBuilder<LazyContext>()
            .UseLazyLoadingProxies()
            .UseSalesforce(_client)
            .Options);

        var account = await context.Accounts.SingleAsync();
        var contacts = account.Contacts;

        Assert.Equal(2, contacts.Count);
        Assert.Same(account, contacts.First().Account);
        Assert.Equal(2, _executedSoql.Count);
        Assert.Equal("SELECT Id, AccountId, LastName FROM Contact WHERE (AccountId = '001A')", _executedSoql[1]);
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Contact>().HasOne(c => c.Account).WithMany(a => a.Contacts).HasForeignKey(c => c.AccountId);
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
        public string? AccountId { get; set; }
        public string? LastName { get; set; }
        public Account? Account { get; set; }
    }

    public class LazyContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<LazyAccount> Accounts => Set<LazyAccount>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<LazyAccount>().ToSalesforceObject("Account");
            modelBuilder.Entity<LazyContact>().ToSalesforceObject("Contact")
                .HasOne(c => c.Account).WithMany(a => a.Contacts).HasForeignKey(c => c.AccountId);
            modelBuilder.Entity<LazyAccount>().Navigation(a => a.Contacts).HasSalesforceRelationshipName("Contacts");
        }
    }

    public class LazyAccount
    {
        public virtual string Id { get; set; } = null!;
        public virtual string? Name { get; set; }
        public virtual ICollection<LazyContact> Contacts { get; set; } = [];
    }

    public class LazyContact
    {
        public virtual string Id { get; set; } = null!;
        public virtual string? AccountId { get; set; }
        public virtual string? LastName { get; set; }
        public virtual LazyAccount? Account { get; set; }
    }
}
