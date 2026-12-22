using Microsoft.EntityFrameworkCore;
using Sussman.EntityFrameworkCore.Salesforce.Testing;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>SaveChangesPartialAsync: what Salesforce accepts is saved, the rest reported (here against an in-memory org).</summary>
public class SalesforcePartialSaveTests
{
    private readonly InMemorySalesforceOrg _org = new();

    public SalesforcePartialSaveTests()
    {
        _org.AddValidationRule("Account", a => a["Name"] is string name && name.StartsWith("Bad", StringComparison.Ordinal) ? "Bad names aren't allowed" : null);
        _org.AddValidationRule("Contact", c => c["LastName"] is "Bad" ? "Bad contacts aren't allowed" : null);
    }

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

        // Reported as its parent's failure, not as the halted reference Salesforce reports for it in the same composite
        // request (PROCESSING_HALTED, seen by the live differential tests of saves).
        Assert.Equal("PARENT_NOT_SAVED", Assert.Single(result.Failures, f => f.Entry.Entity is Contact).Errors.Single().ErrorCode);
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

    [Fact]
    public async Task A_parent_whose_moved_child_was_refused_isn_t_deleted()
    {
        var oldParent = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Old" });
        var newParent = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "New" });
        var contactId = _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Moving", ["AccountId"] = oldParent });
        await using var context = CreateContext();
        var contact = await context.Contacts.SingleAsync();
        var old = await context.Accounts.SingleAsync(a => a.Id == oldParent);

        // Moved off the parent being deleted, but refused: deleting the parent would delete it with it (a cascade).
        contact.AccountId = newParent;
        contact.LastName = "Bad";
        context.Accounts.Remove(old);
        var result = await context.SaveChangesPartialAsync();

        Assert.Equal(0, result.Saved);
        Assert.Equal(["CHILD_NOT_MOVED", "FIELD_CUSTOM_VALIDATION_EXCEPTION"], result.Failures.Select(f => f.Errors[0].ErrorCode).Order());
        Assert.NotNull(_org.Find(oldParent));
        Assert.Equal(oldParent, _org.Find(contactId)!["AccountId"]);
        Assert.Equal((EntityState.Modified, EntityState.Deleted), (context.Entry(contact).State, context.Entry(old).State));
    }

    [Fact]
    public async Task Records_a_refused_delete_would_have_deleted_are_reported()
    {
        var accountId = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Parent" });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "First", ["AccountId"] = accountId });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Second", ["AccountId"] = accountId });
        await using var context = CreateContext();
        var account = await context.Accounts.Include(a => a.Contacts).SingleAsync();

        // A contact changes elsewhere: the account's delete (which would delete it) isn't sent.
        await using (var other = CreateContext())
        {
            (await other.Contacts.SingleAsync(c => c.LastName == "First")).LastName = "First (changed)";
            await other.SaveChangesAsync();
        }

        context.Accounts.Remove(account);
        var result = await context.SaveChangesPartialAsync();

        Assert.Equal(0, result.Saved);
        var parent = Assert.Single(result.Failures, f => f.Entry.Entity == account);
        Assert.True(parent.IsConcurrencyConflict);
        Assert.Contains("CHILD_NOT_DELETED", parent.Message);
        Assert.Contains(result.Failures, f => f.Entry.Entity is Contact { LastName: "Second" } && f.Errors[0].ErrorCode == "PARENT_NOT_DELETED");
        Assert.Equal(3, result.Failures.Count);
        Assert.NotNull(_org.Find(accountId));
    }

    [Fact]
    public async Task An_entity_attached_without_its_concurrency_token_is_reported_and_the_others_saved()
    {
        var stubbed = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Stubbed" });
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Loaded" });
        await using var context = CreateContext();
        var loaded = await context.Accounts.SingleAsync(a => a.Name == "Loaded");
        loaded.Name = "Loaded (changed)";
        var stub = new Account { Id = stubbed };
        context.Accounts.Attach(stub);
        stub.Name = "Stubbed (changed)";

        var result = await context.SaveChangesPartialAsync();

        Assert.Equal(1, result.Saved);
        var failure = Assert.Single(result.Failures);
        Assert.Same(stub, failure.Entry.Entity);
        Assert.Equal("CONCURRENCY_TOKEN_UNSET", failure.Errors[0].ErrorCode);
        Assert.Contains("IsConcurrencyToken(false)", failure.Message);
        Assert.False(failure.IsConcurrencyConflict);
        Assert.Equal(EntityState.Modified, context.Entry(stub).State);
        Assert.Equal(["Loaded (changed)", "Stubbed"], _org.Records("Account").Select(r => (string)r["Name"]!).Order());
    }

    [Fact]
    public async Task A_child_deleted_with_its_parent_without_its_concurrency_token_keeps_the_parent()
    {
        var accountId = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Parent" });
        var contactId = _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Child", ["AccountId"] = accountId });

        // Not partial: refused before anything is sent (the child's check, before its parent's delete, would fail with 412).
        await using (var context = CreateContext())
        {
            var account = await context.Accounts.SingleAsync();
            context.Contacts.Attach(new Contact { Id = contactId, AccountId = accountId });
            context.Accounts.Remove(account);
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => context.SaveChangesAsync());
            Assert.Contains("'Contact' being deleted with its parent", exception.Message);
            Assert.NotNull(_org.Find(accountId));
        }

        // Partial: the child is reported, and its parent, whose delete would delete it.
        await using (var context = CreateContext())
        {
            var account = await context.Accounts.SingleAsync();
            context.Contacts.Attach(new Contact { Id = contactId, AccountId = accountId });
            context.Accounts.Remove(account);
            var result = await context.SaveChangesPartialAsync();

            Assert.Equal(0, result.Saved);
            Assert.Equal(["CHILD_NOT_DELETED", "CONCURRENCY_TOKEN_UNSET"], result.Failures.Select(f => f.Errors[0].ErrorCode).Order());
            Assert.NotNull(_org.Find(accountId));
            Assert.NotNull(_org.Find(contactId));
        }
    }

    [Fact]
    public async Task Entries_with_nothing_refused_are_accepted()
    {
        var id = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Original" });
        await using var context = CreateContext();
        var original = await context.Accounts.SingleAsync();

        // A replacement: a deleted and an added entry, saved as one update.
        context.Accounts.Remove(original);
        var replacement = new Account { Id = id, Name = "Replaced" };
        context.Accounts.Add(replacement);
        var result = await context.SaveChangesPartialAsync();

        Assert.True(result.IsSuccess);
        Assert.Equal(EntityState.Unchanged, context.Entry(replacement).State);
        Assert.Equal(EntityState.Detached, context.Entry(original).State);
        Assert.False(context.ChangeTracker.HasChanges());
        Assert.Equal("Replaced", _org.Find(id)!["Name"]);
    }

    [Fact]
    public async Task Other_contexts_saved_meanwhile_save_all_or_nothing()
    {
        await using var context = CreateContext();
        await using var audit = CreateContext();
        context.SavingChanges += (_, _) =>
        {
            audit.Accounts.Add(new Account { Name = "Bad audit" });
            audit.SaveChanges();
        };
        context.Accounts.Add(new Account { Name = "Good" });

        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesPartialAsync());
        Assert.Equal(EntityState.Added, audit.ChangeTracker.Entries().Single().State);
    }

    [Fact]
    public async Task Other_providers_are_refused()
    {
        var inMemory = new DbContextOptionsBuilder<CrmContext>().UseInMemoryDatabase(nameof(Other_providers_are_refused));
        TestContextOptions.IgnoreManyServiceProviders(inMemory);
        await using var context = new CrmContext(inMemory.Options);
        context.Accounts.Add(new Account { Id = "1", Name = "Elsewhere" });

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => context.SaveChangesPartialAsync());
        Assert.Contains("UseSalesforce", exception.Message);
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
        public DbSet<Contact> Contacts => Set<Contact>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Account>().Property(a => a.LastModifiedDate).IsConcurrencyToken();
            modelBuilder.Entity<Contact>().Property(c => c.LastModifiedDate).IsConcurrencyToken();
            modelBuilder.Entity<Contact>().HasOne(c => c.Account).WithMany(a => a.Contacts).HasForeignKey(c => c.AccountId).OnDelete(DeleteBehavior.Cascade);
        }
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
        public DateTime LastModifiedDate { get; set; }
        public string? AccountId { get; set; }
        public Account? Account { get; set; }
    }
}
