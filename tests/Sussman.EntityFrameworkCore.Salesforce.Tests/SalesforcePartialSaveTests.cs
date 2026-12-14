using Microsoft.EntityFrameworkCore;
using Sussman.EntityFrameworkCore.Salesforce.Testing;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>SaveChangesPartialAsync: what Salesforce accepts is saved, the rest reported (here against an in-memory org).</summary>
public class SalesforcePartialSaveTests
{
    private readonly InMemorySalesforceOrg _org = new();

    public SalesforcePartialSaveTests()
        => _org.AddValidationRule("Account", a => a["Name"] is string name && name.StartsWith("Bad", StringComparison.Ordinal) ? "Bad names aren't allowed" : null);

    private CrmContext CreateContext() => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforceInMemory(_org).Options);

    [Fact]
    public async Task Refused_records_are_reported_and_the_others_saved()
    {
        await using var context = CreateContext();
        var good = new Account { Name = "Good" };
        var bad = new Account { Name = "Bad one" };
        var other = new Account { Name = "Other" };
        context.Accounts.AddRange(good, bad, other);

        var result = await context.SaveChangesPartialAsync();

        Assert.Equal(2, result.Saved);
        var failure = Assert.Single(result.Failures);
        Assert.Same(bad, failure.Entry.Entity);
        Assert.Equal(EntityState.Added, failure.Entry.State);
        Assert.Contains("Bad names aren't allowed", failure.Message);
        Assert.False(failure.IsConcurrencyConflict);
        Assert.Equal((EntityState.Unchanged, EntityState.Unchanged), (context.Entry(good).State, context.Entry(other).State));
        Assert.Equal(["Good", "Other"], _org.Records("Account").Select(r => (string)r["Name"]!).Order());

        // Fixed, the refused record saves with the next SaveChanges.
        bad.Name = "Fixed";
        Assert.Equal(1, await context.SaveChangesAsync());
        Assert.Equal(3, _org.Records("Account").Count);
    }

    [Fact]
    public async Task A_child_of_a_refused_parent_isn_t_saved()
    {
        await using var context = CreateContext();
        var bad = new Account { Name = "Bad parent", Contacts = [new Contact { LastName = "Orphan" }] };
        var good = new Account { Name = "Good parent", Contacts = [new Contact { LastName = "Kept" }] };
        context.Accounts.AddRange(bad, good);

        var result = await context.SaveChangesPartialAsync();

        Assert.Equal(2, result.Saved);
        Assert.Equal(["Bad parent", "Orphan"], result.Failures.Select(f => f.Entry.Entity switch { Account a => a.Name, Contact c => c.LastName, _ => null }).Order());
        Assert.Equal(["Kept"], _org.Records("Contact").Select(r => (string)r["LastName"]!));
    }

    [Fact]
    public async Task Concurrency_conflicts_are_reported_per_record()
    {
        var first = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "First" });
        var second = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Second" });
        await using var context = CreateContext();
        var accounts = await context.Accounts.OrderBy(a => a.Name).ToListAsync();

        // Someone else changes the first, and deletes nothing.
        await using (var other = CreateContext())
        {
            (await other.Accounts.SingleAsync(a => a.Id == first)).Name = "Changed elsewhere";
            await other.SaveChangesAsync();
        }

        accounts[0].Name = "Mine";
        context.Accounts.Remove(accounts[1]);
        var result = await context.SaveChangesPartialAsync();

        Assert.Equal(1, result.Saved);
        var conflict = Assert.Single(result.Failures);
        Assert.True(conflict.IsConcurrencyConflict);
        Assert.Same(accounts[0], conflict.Entry.Entity);
        Assert.Null(_org.Find(second));
        Assert.Equal("Changed elsewhere", _org.Find(first)!["Name"]);
    }

    [Fact]
    public async Task A_large_save_reports_each_refused_record()
    {
        await using var context = CreateContext();
        context.Accounts.AddRange(Enumerable.Range(0, 60).Select(i => new Account { Name = i % 20 == 0 ? $"Bad {i}" : $"Account {i}" }));

        var result = await context.SaveChangesPartialAsync();

        Assert.Equal((57, 3), (result.Saved, result.Failures.Count));
        Assert.Equal(57, _org.Records("Account").Count);
        Assert.All(result.Failures, f => Assert.Equal(EntityState.Added, f.Entry.State));
        Assert.Contains("3 failed", result.ToString());
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
        public DbSet<Contact> Contacts => Set<Contact>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Account>().Property(a => a.LastModifiedDate).IsConcurrencyToken();
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public DateTime LastModifiedDate { get; set; }
        public List<Contact> Contacts { get; set; } = [];
    }

    private class Contact
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public string? AccountId { get; set; }
        public Account? Account { get; set; }
    }
}
