using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sussman.Salesforce;
using Sussman.Salesforce.Rest;
#if !NET11_0_OR_GREATER
using Xunit.Abstractions; // xunit v3 (EF Core 11) has ITestOutputHelper in Xunit
#endif

namespace Sussman.EntityFrameworkCore.Salesforce.Tests.Live;

/// <summary>
/// Filters and orderings by counts of the children (<c>Where(a =&gt; a.Contacts.Count &gt; 2)</c>), over accounts the
/// test creates (one with 210 contacts) and deletes: that SOQL can't do it in a semi-join (no GROUP BY there), that the
/// provider's client evaluation counts every child, and that pages, counts and single rows after it are taken on the client.
/// </summary>
[Trait("Category", "Live")]
public class LiveChildCountTests(ITestOutputHelper output)
{
    private const int Many = 210;

    [LiveFact]
    public async Task Rows_are_filtered_and_ordered_by_counts_of_all_their_children()
    {
        var run = LiveSettings.RecordPrefix + "count-" + Guid.NewGuid().ToString("N")[..10];
        await using var services = LiveSettings.CreateServices();
        var client = services.GetRequiredService<ISalesforceClient>();
        var accounts = new Dictionary<string, string>();
        try
        {
            foreach (var (name, contacts) in new[] { ("zero", 0), ("one", 1), ("three", 3), ("many", Many) })
            {
                var id = await client.CreateAsync("Account", new Dictionary<string, object?> { ["Name"] = $"{run}-{name}" });
                accounts[name] = id;
                var records = Enumerable.Range(0, contacts)
                    .Select(i => new SalesforceNewRecord("Contact", new Dictionary<string, object?> { ["LastName"] = $"{run}-{name}-{i}", ["AccountId"] = id }))
                    .ToList();
                foreach (var chunk in records.Chunk(200))
                {
                    Assert.All(await client.CreateRecordsAsync(chunk), r => Assert.True(r.IsSuccess, string.Join("; ", r.Errors)));
                }
            }

            // A semi-join's subquery can't group: the count can't be compared in SOQL.
            var grouped = await Assert.ThrowsAsync<SalesforceApiException>(() => client.ExecuteSoqlAsync(
                $"SELECT Name FROM Account WHERE Name LIKE '{run}-%' AND Id IN (SELECT AccountId FROM Contact GROUP BY AccountId HAVING COUNT(Id) > 1)"));
            Assert.Equal("MALFORMED_QUERY", grouped.ErrorCode);
            output.WriteLine(grouped.Message);

            // How the children of the account with many come (210 came in one page, done: true, in the test org).
            var record = Assert.Single((await client.ExecuteSoqlAsync($"SELECT Id, (SELECT Id FROM Contacts) FROM Account WHERE Id = '{accounts["many"]}'")).Records);
            var children = record.GetProperty("Contacts");
            output.WriteLine($"First page of {Many} children: {children.GetProperty("records").GetArrayLength()} rows, done: {children.GetProperty("done").GetBoolean()}, "
                             + $"nextRecordsUrl: {children.TryGetProperty("nextRecordsUrl", out var next) && next.ValueKind == JsonValueKind.String}");

            await using var context = new CountContext(new DbContextOptionsBuilder<CountContext>()
                .UseSalesforce(LiveSettings.CreateConfig())
                .LogTo(output.WriteLine, LogLevel.Information)
                .Options);
            var prefix = run + "-";
            var ours = context.Accounts.Where(a => a.Name.StartsWith(prefix));
            string Short(string name) => name[prefix.Length..];

            Assert.Equal(["many", "three"], (await ours.Where(a => a.Contacts.Count > 2).Select(a => a.Name).ToListAsync()).Select(Short).Order());
            Assert.Equal(["many"], (await ours.Where(a => a.Contacts.Count() > Many - 1).Select(a => a.Name).ToListAsync()).Select(Short));
            Assert.Equal(["many", "three"], (await ours.Where(a => a.Contacts.Count(c => c.LastName.EndsWith("-1")) == 1).Select(a => a.Name).ToListAsync()).Select(Short).Order());
            Assert.Equal(["zero"], (await ours.Where(a => a.Contacts.Count == 0).Select(a => a.Name).ToListAsync()).Select(Short));

            var ordered = await ours.OrderByDescending(a => a.Contacts.Count).ThenBy(a => a.Name).Select(a => new { a.Name, Count = a.Contacts.Count }).ToListAsync();
            Assert.Equal([("many", Many), ("three", 3), ("one", 1), ("zero", 0)], ordered.Select(r => (Short(r.Name), r.Count)));

            // Pages, counts and single rows after them, taken on the client (SOQL reads every candidate row, no LIMIT).
            var byCount = ours.OrderByDescending(a => a.Contacts.Count).ThenBy(a => a.Name);
            Assert.Equal(["three", "one"], (await byCount.Skip(1).Take(2).Select(a => a.Name).ToListAsync()).Select(Short));
            Assert.Equal(["zero"], (await byCount.Skip(3).Select(a => a.Name).ToListAsync()).Select(Short));
            Assert.Equal("one", Short(await byCount.Select(a => a.Name).ElementAtAsync(2)));
            Assert.Equal("zero", Short((await byCount.LastAsync()).Name));
            Assert.Equal("many", Short((await ours.Where(a => a.Contacts.Count > 2).OrderBy(a => a.Name).FirstAsync()).Name));
            Assert.Equal("three", Short((await ours.Where(a => a.Contacts.Count > 2).OrderBy(a => a.Name).LastAsync()).Name));
            Assert.Equal("many", Short((await ours.SingleAsync(a => a.Contacts.Count() > Many - 1)).Name));
            Assert.Equal(2, await ours.CountAsync(a => a.Contacts.Count > 2));
            Assert.True(await ours.AnyAsync(a => a.Contacts.Count() > Many - 1));
            Assert.False(await ours.AnyAsync(a => a.Contacts.Count() > Many));
            Assert.True(await ours.AllAsync(a => a.Contacts.Count() <= Many));
            // A condition after the client's page: counted by Salesforce over the page's Ids.
            Assert.True(await byCount.Take(2).AnyAsync(a => a.Name == prefix + "three"));
            Assert.Equal(1, await byCount.Take(2).CountAsync(a => a.Name.EndsWith("-many")));
            Assert.False(await byCount.Skip(2).Select(a => a.Name).ContainsAsync(prefix + "many"));
        }
        finally
        {
            foreach (var id in accounts.Values)
            {
                await client.DeleteAsync("Account", id);
            }
        }
    }

    private class CountContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<LiveCountAccount> Accounts => Set<LiveCountAccount>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<LiveCountAccount>().ToSalesforceObject("Account");
            modelBuilder.Entity<LiveCountContact>().ToSalesforceObject("Contact")
                .HasOne(c => c.Account).WithMany(a => a.Contacts).HasForeignKey(c => c.AccountId);
        }
    }

    public class LiveCountAccount
    {
        public string Id { get; set; } = null!;
        public string Name { get; set; } = null!;
        public List<LiveCountContact> Contacts { get; set; } = [];
    }

    public class LiveCountContact
    {
        public string Id { get; set; } = null!;
        public string LastName { get; set; } = null!;
        public string? AccountId { get; set; }
        public LiveCountAccount? Account { get; set; }
    }
}
