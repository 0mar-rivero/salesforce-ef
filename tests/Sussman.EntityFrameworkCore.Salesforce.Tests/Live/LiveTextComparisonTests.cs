using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Sussman.EntityFrameworkCore.Salesforce.Query.Internal;
using Sussman.Salesforce;
using Sussman.Salesforce.Rest;
#if !NET11_0_OR_GREATER
using Xunit.Abstractions; // xunit v3 (EF Core 11) has ITestOutputHelper in Xunit
#endif

namespace Sussman.EntityFrameworkCore.Salesforce.Tests.Live;

/// <summary>
/// How SOQL compares text, on contacts of an account created for the run (deleted after), and how close
/// <c>CompareTextOnClient(StringComparison.OrdinalIgnoreCase)</c>, which approximates it on the client, comes.
/// </summary>
[Trait("Category", "Live")]
public class LiveTextComparisonTests(ITestOutputHelper output)
{
    // Each pair: a last name stored, a literal compared with = and whether Salesforce matches them (checked in an org).
    private static readonly (string Stored, string Literal, bool Equal)[] Pairs =
    [
        ("Smith", "smith", true),
        ("Smith", "SMITH", true),
        ("René", "RENÉ", true),
        ("René", "Rene", false),
        ("Æsir", "æsir", true),
        ("Æsir", "Aesir", false),
        ("O'Brien", "O’Brien", false),
        ("Σίσυφος", "ΣΊΣΥΦΟΣ", true),
        ("Σίσυφος", "σίσυφοσ", true),
        ("Ǆemal", "ǅemal", true),
        ("Ｓmith", "ｓmith", true),
        ("Ｓmith", "Smith", false),
        ("İstanbul", "İSTANBUL", true),
        ("İstanbul", "istanbul", false),
        ("Straße", "STRAẞE", false),
        // Full case mapping, which OrdinalIgnoreCase doesn't do.
        ("Straße", "STRASSE", true),
        ("Kılıç", "KILIÇ", true),
        ("ﬁsh", "FISH", true),
    ];

    [LiveFact]
    public async Task Text_is_compared_ignoring_case_with_full_case_mapping_and_accents_apart()
    {
        using var services = LiveSettings.CreateServices();
        var client = services.GetRequiredService<ISalesforceClient>();
        var accountId = await client.CreateAsync("Account", new Dictionary<string, object?> { ["Name"] = LiveSettings.RecordPrefix + Guid.NewGuid().ToString("N")[..12] });
        try
        {
            var stored = Pairs.Select(p => p.Stored).Distinct().ToList();
            var contacts = new Dictionary<string, string>();
            foreach (var name in stored)
            {
                contacts[name] = await client.CreateAsync("Contact", new Dictionary<string, object?> { ["LastName"] = name, ["AccountId"] = accountId });
            }

            async Task<List<string?>> NamesAsync(string condition)
                => (await client.ExecuteSoqlAsync($"SELECT LastName FROM Contact WHERE AccountId = '{accountId}' AND ({condition})"))
                    .Records.Select(r => r.GetProperty("LastName").GetString()).ToList();

            var disagreements = new List<string>();
            foreach (var (name, literal, equal) in Pairs)
            {
                var matched = (await NamesAsync($"LastName = '{literal.Replace("'", "\\'")}'")).Contains(name);
                var client1 = SalesforceClientText.AreEqual(name, literal, StringComparison.OrdinalIgnoreCase);
                output.WriteLine($"'{name}' = '{literal}': Salesforce {matched}, OrdinalIgnoreCase {client1}");
                Assert.Equal(equal, matched);
                if (client1 != matched)
                {
                    disagreements.Add(name);
                }
            }

            // OrdinalIgnoreCase only misses matches of full case mapping; it never matches what Salesforce tells apart.
            Assert.Equal(["Straße", "Kılıç", "ﬁsh"], disagreements);

            // LIKE: the same comparison (ß as SS too), false for a null field (NOT LIKE true, checked by the provider's tests).
            Assert.Equal(["René"], await NamesAsync("LastName LIKE 'RENÉ%'"));
            Assert.Empty(await NamesAsync("LastName LIKE 'Rene%'"));
            Assert.Equal(["Straße"], await NamesAsync("LastName LIKE '%ASSE'"));
            Assert.Empty(await NamesAsync("Title LIKE '%'"));
            Assert.Equal(stored.Count, (await NamesAsync("NOT (Title LIKE '%')")).Count);

            // Ids: an 18-character Id matches its 15-character form, with case, and not its 18 characters in lowercase (whose
            // suffix doesn't encode the case).
            var id = contacts["Smith"];
            Assert.Single(await NamesAsync($"Id = '{id[..15]}'"));
            Assert.Empty(await NamesAsync($"Id = '{id.ToLowerInvariant()}'"));
            Assert.True(SalesforceClientText.AreSameId(id, id[..15], StringComparison.OrdinalIgnoreCase));
            Assert.False(SalesforceClientText.AreSameId(id, id.ToLowerInvariant(), StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            await client.DeleteAsync("Account", accountId);
        }
    }

    [LiveFact]
    public async Task Text_compared_on_the_client_matches_salesforce_for_ordinary_text()
    {
        await using var context = new CrmContext(new DbContextOptionsBuilder<CrmContext>()
            .UseSalesforce(LiveSettings.CreateConfig(), o => o.CompareTextOnClient()).Options);
        var client = context.GetService<ISalesforceClient>();
        var name = LiveSettings.RecordPrefix + Guid.NewGuid().ToString("N")[..12];
        var account = new Account { Name = name, Industry = "Technology" };
        context.Add(account);
        await context.SaveChangesAsync();
        try
        {
            foreach (var lastName in new[] { name.ToUpperInvariant(), name, name + "-jr", "Jones" })
            {
                context.Add(new Contact { LastName = lastName, AccountId = account.Id });
            }

            await context.SaveChangesAsync();
            context.ChangeTracker.Clear();

            async Task<int> CountAsync(string condition)
                => (await client.ExecuteSoqlAsync($"SELECT COUNT() FROM Contact WHERE AccountId = '{account.Id}' AND ({condition})")).TotalSize;

            var lower = name.ToLowerInvariant();
            var row = await context.Accounts.Where(a => a.Id == account.Id).Select(a => new
            {
                All = a.Contacts.Count(),
                Named = a.Contacts.Count(c => c.LastName == lower),
                Prefixed = a.Contacts.Count(c => c.LastName!.StartsWith(lower)),
                AsTheAccount = a.Contacts.Count(c => c.LastName == a.Name),
                Short = a.Contacts.Count(c => c.AccountId == account.Id.Substring(0, 15)),
            }).SingleAsync();

            Assert.Equal(await CountAsync($"LastName = '{lower}'"), row.Named);
            Assert.Equal(await CountAsync($"LastName LIKE '{lower.Replace("_", "\\_")}%'"), row.Prefixed);
            Assert.Equal(await CountAsync($"LastName = '{name}'"), row.AsTheAccount);
            Assert.Equal(await CountAsync($"AccountId = '{account.Id[..15]}'"), row.Short);
            Assert.Equal((4, 2, 3, 2, 4), (row.All, row.Named, row.Prefixed, row.AsTheAccount, row.Short));

            // A page of distinct values: the run's industry, compared ignoring case.
            Assert.True(await context.Contacts.Where(c => c.AccountId == account.Id).Select(c => c.LastName).Distinct().Take(10).AnyAsync(n => n == lower));
        }
        finally
        {
            await client.DeleteAsync("Account", account.Id);
        }
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
        public DbSet<Contact> Contacts => Set<Contact>();
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? Industry { get; set; }
        public List<Contact> Contacts { get; set; } = [];
    }

    private class Contact
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public string? AccountId { get; set; }
    }
}
