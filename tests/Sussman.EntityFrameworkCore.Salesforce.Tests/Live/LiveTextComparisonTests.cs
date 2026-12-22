using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Sussman.EntityFrameworkCore.Salesforce.Query.Expressions.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Query.Internal;
using Sussman.Salesforce;
using Sussman.Salesforce.Rest;
#if !NET11_0_OR_GREATER
using Xunit.Abstractions; // xunit v3 (EF Core 11) has ITestOutputHelper in Xunit
#endif

namespace Sussman.EntityFrameworkCore.Salesforce.Tests.Live;

/// <summary>
/// How SOQL compares and groups text, on contacts of an account created for the run (deleted after), and whether
/// <see cref="SalesforceCaseMapping"/>, which <c>CompareTextOnClient()</c>, the client's groups and the in-memory org
/// compare with, agrees.
/// </summary>
[Trait("Category", "Live")]
public class LiveTextComparisonTests(ITestOutputHelper output)
{
    // Each pair: a last name stored, a literal compared with = and whether Salesforce matches them (checked in an org):
    // both uppercased with full case mapping (Java's toUpperCase(Locale.ROOT)), not lowercased, nor uppercased then
    // lowercased (which would match the Kelvin sign, Ohm sign, Ångström sign and ϴ with their letters).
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
        ("σοφος", "σοφοσ", true),
        ("Ǆemal", "ǅemal", true),
        ("Ｓmith", "ｓmith", true),
        ("Ｓmith", "Smith", false),
        ("İstanbul", "İSTANBUL", true),
        ("İstanbul", "istanbul", false),
        ("i̇stanbul", "İstanbul", false),
        ("İx", "ix", false),
        ("ıx", "ix", true),
        ("Straße", "STRAẞE", false),
        ("ẞ", "SS", false),
        ("ẞ", "ß", false),
        ("Kelvin", "kelvin", false),
        ("Kelvin", "KELVIN", false),
        ("Ωhm", "ωhm", false),
        ("Ångstrom", "ångstrom", false),
        ("ϴ", "θ", false),
        // Full case mapping, which OrdinalIgnoreCase doesn't do.
        ("Straße", "STRASSE", true),
        ("Straße", "strasse", true),
        ("Kılıç", "KILIÇ", true),
        ("Kılıç", "kiliç", true),
        ("ﬁsh", "FISH", true),
        ("ﬀ", "FF", true),
        ("ﬆ", "ST", true),
        ("ﬅ", "ST", true),
        ("ŉ", "ʼN", true),
        ("ǰ", "J̌", true),
        ("և", "ԵՒ", true),
        ("ᾳ", "ΑΙ", true),
        ("ᾳ", "ᾼ", true),
        ("ꭰ", "Ꭰ", true),
        ("ſ", "S", true),
        ("ϐ", "β", true),
        ("µ", "μ", true),
        ("\U00010428", "\U00010400", true),
    ];

    // LIKE patterns and the last names (of Pairs' stored ones, and those added for them) they match: the uppercased text
    // matches the uppercased pattern, _ one of its characters.
    private static readonly (string Pattern, string[] Matches)[] Likes =
    [
        ("RENÉ%", ["René"]),
        ("Rene%", []),
        ("STRAS%", ["Straße", "STRASSE"]),
        ("Straß%", ["Straße", "STRASSE"]),
        ("%ßE", ["Straße", "STRASSE"]),
        ("%ẞE", []),
        ("STRA__E", ["Straße", "STRASSE"]),
        ("stra_e", []),
        ("F%", ["ﬀ", "ﬁsh"]),
        ("FI%", ["ﬁsh"]),
        ("%ISH", ["ﬁsh"]),
        ("_ish", ["ﬁsh"]),
        ("kil%", ["Kılıç"]),
        ("%İ%", ["İstanbul", "İx"]),
    ];

    [LiveFact]
    public async Task Text_is_compared_ignoring_case_with_full_case_mapping_and_accents_apart()
    {
        using var services = LiveSettings.CreateServices();
        var client = services.GetRequiredService<ISalesforceClient>();
        var accountId = await client.CreateAsync("Account", new Dictionary<string, object?> { ["Name"] = LiveSettings.RecordPrefix + Guid.NewGuid().ToString("N")[..12] });
        try
        {
            var stored = Pairs.Select(p => p.Stored).Append("STRASSE").Distinct().ToList();
            var contacts = new Dictionary<string, string>();
            foreach (var name in stored)
            {
                contacts[name] = await client.CreateAsync("Contact", new Dictionary<string, object?> { ["LastName"] = name, ["AccountId"] = accountId });
            }

            static string Literal(string text) => text.Replace("\\", "\\\\").Replace("'", "\\'");
            async Task<List<string?>> NamesAsync(string condition)
                => (await client.ExecuteSoqlAsync($"SELECT LastName FROM Contact WHERE AccountId = '{accountId}' AND ({condition})"))
                    .Records.Select(r => r.GetProperty("LastName").GetString()).ToList();

            foreach (var (name, literal, equal) in Pairs)
            {
                var matched = await NamesAsync($"LastName = '{Literal(literal)}'");
                output.WriteLine($"'{name}' = '{literal}': Salesforce {matched.Contains(name)}");
                Assert.Equal(equal, matched.Contains(name));

                // The client matches what Salesforce matched among all the stored names (IN as =).
                Assert.Equal(matched.Order(StringComparer.Ordinal), stored.Where(s => SalesforceClientText.AreEqual(s, literal)).Order(StringComparer.Ordinal));
            }

            // LIKE: the uppercased text, false for a null field (NOT LIKE true, checked by the provider's tests).
            foreach (var (pattern, expected) in Likes)
            {
                var matched = await NamesAsync($"LastName LIKE '{Literal(pattern)}'");
                output.WriteLine($"LIKE '{pattern}': {string.Join(", ", matched)}");
                Assert.Equal(expected.Order(StringComparer.Ordinal), matched.Order(StringComparer.Ordinal));
                Assert.Equal(expected.Order(StringComparer.Ordinal), stored.Where(s => SalesforceClientText.MatchesLikePattern(s, pattern)).Order(StringComparer.Ordinal));
            }

            // _ is one character of the uppercased text, a supplementary one too (𐐨, two UTF-16 units), and the in-memory org's
            // patterns match what Salesforce matched.
            foreach (var pattern in new[] { "_", "__" })
            {
                var matched = await NamesAsync($"LastName LIKE '{pattern}'");
                output.WriteLine($"LIKE '{pattern}': {string.Join(", ", matched)}");
                Assert.Equal(matched.Order(StringComparer.Ordinal), stored.Where(s => SalesforceClientText.MatchesLikePattern(s, pattern)).Order(StringComparer.Ordinal));
            }

            Assert.Contains("\U00010428", await NamesAsync("LastName LIKE '_'"));

            Assert.True(SalesforceClientText.IsLike("Straße", "STRAS", SoqlLikeKind.StartsWith));
            Assert.True(SalesforceClientText.IsLike("ﬁsh", "ISH", SoqlLikeKind.EndsWith));
            Assert.False(SalesforceClientText.IsLike("Straße", "ẞE", SoqlLikeKind.EndsWith));
            Assert.Equal(["STRASSE", "Straße"], (await NamesAsync("LastName IN ('strasse', 'x')")).Order(StringComparer.Ordinal));
            Assert.Empty(await NamesAsync("Title LIKE '%'"));
            Assert.Equal(stored.Count, (await NamesAsync("NOT (Title LIKE '%')")).Count);

            // Ids: an 18-character Id matches its 15-character form, with case, and not its 18 characters in lowercase (whose
            // suffix doesn't encode the case).
            var id = contacts["Smith"];
            Assert.Single(await NamesAsync($"Id = '{id[..15]}'"));
            Assert.Empty(await NamesAsync($"Id = '{id.ToLowerInvariant()}'"));
            Assert.True(SalesforceClientText.AreSameId(id, id[..15]));
            Assert.False(SalesforceClientText.AreSameId(id, id.ToLowerInvariant()));
        }
        finally
        {
            await client.DeleteAsync("Account", accountId);
        }
    }

    [LiveFact]
    public async Task Text_is_grouped_ignoring_the_case_of_ascii_letters_only()
    {
        using var services = LiveSettings.CreateServices();
        var client = services.GetRequiredService<ISalesforceClient>();
        var accountId = await client.CreateAsync("Account", new Dictionary<string, object?> { ["Name"] = LiveSettings.RecordPrefix + Guid.NewGuid().ToString("N")[..12] });
        try
        {
            string[] stored =
            [
                "Smith", "smith", "SMITH", "Kelvin", "kelvin", "KELVIN", "Kılıç", "KILIÇ", "kiliç", "STRAẞE", "straße", "STRASSE",
                "σοφος", "ΣΟΦΟΣ", "σοφοσ", "ǅemal", "Ǆemal", "ǆemal", "ſun", "Sun", "µ", "μ", "Μ", "İx", "ix", "Ix", "ıx",
                "Åb", "åb", "Åb", "ﬁsh", "FISH",
            ];
            foreach (var name in stored)
            {
                await client.CreateAsync("Contact", new Dictionary<string, object?> { ["LastName"] = name, ["AccountId"] = accountId });
            }

            async Task<List<int>> CountsAsync(string having)
                => (await client.ExecuteSoqlAsync($"SELECT COUNT(Id) n FROM Contact WHERE AccountId = '{accountId}' GROUP BY LastName {having}"))
                    .Records.Select(r => r.GetProperty("n").GetInt32()).Order().ToList();

            // GROUP BY: one group per ASCII case variant (Smith, kelvin, ix), every other name its own.
            var groups = await CountsAsync("");
            var clientGroups = stored.GroupBy(s => s, SalesforceCaseMapping.GroupKeyComparer!).Select(g => g.Count()).Order().ToList();
            output.WriteLine($"GROUP BY: {string.Join(", ", groups)}");
            Assert.Equal(clientGroups, groups);
            Assert.Equal(stored.Length - 4, groups.Count);

            // HAVING compares the groups' text as =: 'strasse' has the groups of straße and STRASSE (not STRAẞE).
            Assert.Equal([1, 1], await CountsAsync("HAVING LastName = 'strasse'"));
            Assert.Equal([1, 1, 1], await CountsAsync("HAVING LastName = 'KILIÇ'"));

            // COUNT_DISTINCT counts text with case: every name.
            var distinct = await client.ExecuteSoqlAsync($"SELECT COUNT_DISTINCT(LastName) n FROM Contact WHERE AccountId = '{accountId}'");
            Assert.Equal(stored.Length, distinct.Records[0].GetProperty("n").GetInt32());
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
