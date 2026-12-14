using Microsoft.EntityFrameworkCore;
using Sussman.EntityFrameworkCore.Salesforce.Testing;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>set.GetChangesAsync: what changed since a sync, through the replication resources (here an in-memory org).</summary>
public class SalesforceReplicationTests
{
    // Writes at 11:59:59, 12:00:00, ... (a second each): Salesforce counts whole minutes.
    private readonly InMemorySalesforceOrg _org = new(new DateTime(2026, 6, 15, 11, 59, 58, DateTimeKind.Utc));

    private CrmContext CreateContext() => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforceInMemory(_org).Options);

    [Fact]
    public async Task Changes_since_a_sync_are_the_updated_entities_and_the_deleted_Ids()
    {
        var before = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Before" });    // 11:59:59
        var since = new DateTimeOffset(2026, 6, 15, 12, 0, 30, TimeSpan.Zero);                         // counted from 12:00
        var changed = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "New" });       // 12:00:00
        var gone = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Gone" });         // 12:00:01
        await using (var setup = CreateContext())
        {
            setup.Accounts.Remove(await setup.Accounts.SingleAsync(a => a.Id == gone));                    // deleted at 12:00:02
            await setup.SaveChangesAsync();
        }

        await using var context = CreateContext();
        var changes = await context.Accounts.GetChangesAsync(since, new DateTimeOffset(2026, 6, 15, 13, 0, 0, TimeSpan.Zero));

        Assert.Equal(["New"], changes.Updated.Select(a => a.Name));
        Assert.Equal(changed, changes.Updated[0].Id);
        Assert.Equal([gone], changes.Deleted.Select(d => d.Id));
        Assert.Equal(new DateTimeOffset(2026, 6, 15, 12, 0, 2, TimeSpan.Zero), changes.Deleted[0].DeletedDate);
        Assert.DoesNotContain(changes.Updated, a => a.Id == before);
        Assert.Equal(new DateTimeOffset(2026, 6, 15, 13, 0, 0, TimeSpan.Zero), changes.LatestDateCovered);
    }

    [Fact]
    public async Task Updated_entities_are_current_even_when_the_context_tracks_older_copies()
    {
        var id = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Old" });
        await using var context = CreateContext();
        var tracked = await context.Accounts.SingleAsync(a => a.Id == id);

        await using (var other = CreateContext())
        {
            (await other.Accounts.SingleAsync(a => a.Id == id)).Name = "New";
            await other.SaveChangesAsync();
        }

        var changes = await context.Accounts.GetChangesAsync(new DateTimeOffset(2026, 6, 15, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 6, 15, 13, 0, 30, TimeSpan.Zero));

        Assert.Equal("New", Assert.Single(changes.Updated).Name);
        Assert.Equal("Old", tracked.Name);
        Assert.Equal(new DateTimeOffset(2026, 6, 15, 13, 0, 0, TimeSpan.Zero), changes.LatestDateCovered);   // to the minute
        Assert.Equal("since", Assert.Throws<ArgumentException>(() => context.Accounts.GetChangesAsync(DateTimeOffset.UtcNow.AddDays(1)).GetAwaiter().GetResult()).ParamName);
    }

    [Fact]
    public async Task No_changes_query_nothing()
    {
        await using var context = CreateContext();

        var changes = await context.Accounts.GetChangesAsync(DateTimeOffset.UtcNow.AddHours(-1));

        Assert.Empty(changes.Updated);
        Assert.Empty(changes.Deleted);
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
