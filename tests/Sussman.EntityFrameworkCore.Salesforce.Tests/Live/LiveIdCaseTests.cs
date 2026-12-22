using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sussman.EntityFrameworkCore.Salesforce.Query.Internal;
using Sussman.Salesforce;
using Sussman.Salesforce.Rest;
#if !NET11_0_OR_GREATER
using Xunit.Abstractions; // xunit v3 (EF Core 11) has ITestOutputHelper in Xunit
#endif

namespace Sussman.EntityFrameworkCore.Salesforce.Tests.Live;

/// <summary>
/// How SOQL matches Ids by case, on a contact of an account created for the run (deleted after): an Id compared with its
/// case (an 18-character Id matches its 18 characters and its first 15, and no other case of them), LIKE of an Id or a
/// lookup rejected, and the provider's comparisons ignoring case (<see cref="SalesforceClientText.IdIgnoringCase"/>).
/// </summary>
[Trait("Category", "Live")]
public class LiveIdCaseTests(ITestOutputHelper output)
{
    [LiveFact]
    public async Task Ids_are_matched_with_their_case_and_not_with_LIKE()
    {
        var run = LiveSettings.RecordPrefix + Guid.NewGuid().ToString("N")[..12];
        await using var services = LiveSettings.CreateServices();
        var client = services.GetRequiredService<ISalesforceClient>();
        var accountId = await client.CreateAsync("Account", new Dictionary<string, object?> { ["Name"] = run });
        try
        {
            var contactId = await client.CreateAsync("Contact", new Dictionary<string, object?> { ["LastName"] = run, ["AccountId"] = accountId });
            Assert.Equal(18, contactId.Length);
            Assert.Contains(contactId[..15], c => char.IsAsciiLetter(c));

            async Task<int> CountAsync(string condition)
                => (await client.ExecuteSoqlAsync($"SELECT Id FROM Contact WHERE AccountId = '{accountId}' AND ({condition})")).Records.Count();

            // = with case: the 18 characters or the first 15, not another case of either, nor the first 15 with another suffix.
            foreach (var value in new[]
                     {
                         contactId,
                         contactId[..15],
                         contactId.ToLowerInvariant(),
                         contactId.ToUpperInvariant(),
                         contactId[..15].ToLowerInvariant(),
                         contactId[..15].ToLowerInvariant() + contactId[15..],
                         contactId[..15] + contactId[15..].ToLowerInvariant(),
                         contactId[..15] + "AAA",
                         contactId[..15] + "999",
                     })
            {
                // Compared here, not listed: an Id without capitals (suffix AAA) is the same as some of its variants.
                var matches = value == contactId || value == contactId[..15];
                var count = await CountAsync($"Id = '{value}'");
                output.WriteLine($"Id = '{value}': {count}");
                Assert.Equal(matches ? 1 : 0, count);
                Assert.Equal(matches, SalesforceClientText.AreSameId(contactId, value));
                Assert.Equal(matches ? 1 : 0, await CountAsync($"Id IN ('{value}')"));
            }

            Assert.Equal(0, await CountAsync($"AccountId = '{accountId.ToLowerInvariant()}'"));

            // The Id that equals a value ignoring case is the record's.
            Assert.Equal(contactId, SalesforceClientText.IdIgnoringCase(contactId.ToLowerInvariant(), "Id"));
            Assert.Equal(contactId, SalesforceClientText.IdIgnoringCase(contactId.ToUpperInvariant(), "Id"));
            Assert.Equal(accountId, SalesforceClientText.IdIgnoringCase(accountId.ToLowerInvariant(), "AccountId"));

            // LIKE of an Id or a lookup is rejected, whatever the case or the pattern; so is a value that isn't an Id.
            foreach (var condition in new[]
                     {
                         $"Id LIKE '{contactId[..10]}%'", $"Id LIKE '{contactId[..10].ToLowerInvariant()}%'", "Id LIKE '003%'",
                         $"Id LIKE '%{contactId[15..]}'", $"Id LIKE '{contactId}'", $"AccountId LIKE '{accountId[..12]}%'", "OwnerId LIKE '005%'",
                         "Id = 'abc'",
                     })
            {
                var error = await Assert.ThrowsAsync<SalesforceApiException>(() => CountAsync(condition));
                output.WriteLine($"{condition}: {error.ErrorCode}");
                Assert.Equal("INVALID_QUERY_FILTER_OPERATOR", error.ErrorCode);
            }

            // Through the provider: compared ignoring case, the Id and the lookup match the record, as in LINQ.
            await using var context = new IdContext(new DbContextOptionsBuilder<IdContext>().UseSalesforce(LiveSettings.CreateConfig()).Options);
            var lower = contactId.ToLowerInvariant();
            var account = accountId.ToUpperInvariant();
            Assert.Equal([contactId], await context.Contacts.Where(c => c.Id.Equals(lower, StringComparison.OrdinalIgnoreCase)).Select(c => c.Id).ToListAsync());
            Assert.Equal([contactId], await context.Contacts.Where(c => string.Equals(c.AccountId, account, StringComparison.InvariantCultureIgnoreCase))
                .Select(c => c.Id).ToListAsync());
            Assert.Empty(await context.Contacts.Where(c => c.Id == lower).ToListAsync());
            // Ordinally, only the 18 characters; == matches the 15-character form, as Salesforce does.
            var shortId = contactId[..15];
            Assert.Empty(await context.Contacts.Where(c => c.Id.Equals(shortId, StringComparison.Ordinal)).ToListAsync());
            Assert.Single(await context.Contacts.Where(c => c.Id == shortId).ToListAsync());
            var garbage = "abc";
            Assert.Empty(await context.Contacts.Where(c => c.Id.Equals(garbage, StringComparison.OrdinalIgnoreCase)).ToListAsync());
        }
        finally
        {
            await client.DeleteAsync("Account", accountId);
        }
    }

    private class IdContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<IdContact> Contacts => Set<IdContact>();

        // AccountId is a lookup without the Account entity: marked, so that the Id rules apply to it.
        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<IdContact>(b =>
            {
                b.ToSalesforceObject("Contact");
                b.Property(c => c.AccountId).IsSalesforceReference();
            });
    }

    private class IdContact
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public string? AccountId { get; set; }
    }
}
