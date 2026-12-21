using Microsoft.EntityFrameworkCore;
using Sussman.EntityFrameworkCore.Salesforce.Query.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Testing;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>
/// Ids and lookups compared ignoring case (<c>a.OwnerId.Equals(id, StringComparison.OrdinalIgnoreCase)</c>): Salesforce
/// matches Ids with their case, so the value is sent as the one 18-character Id that equals it ignoring case; and their
/// <c>StartsWith</c>, <c>EndsWith</c> and <c>Contains</c>, which Salesforce rejects (LIKE of an Id), are refused.
/// </summary>
public class SalesforceIdCaseTests
{
    // An Id seen in an org: its suffix (AAC) encodes the case of its letters (the F at position 11, the g and m lowercase).
    private const string ContactId = "003g8000012F0m1AAC";

    private readonly InMemorySalesforceOrg _org = new();
    private readonly string _acme;

    public SalesforceIdCaseTests()
    {
        _acme = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Acme", ["OwnerId"] = "005000000000001AAA" });
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Beta", ["OwnerId"] = null });
        _org.Add("Contact", new Dictionary<string, object?> { ["Id"] = ContactId, ["LastName"] = "Doe", ["AccountId"] = _acme, ["OwnerId"] = "005000000000001AAA" });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Roe", ["AccountId"] = _acme });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Poe", ["AccountId"] = null });
    }

    private CrmContext CreateContext(bool textOnClient = false)
        => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforceInMemory(_org, o => o.CompareTextOnClient(textOnClient)).Options);

    [Fact]
    public async Task An_Id_compared_ignoring_case_is_compared_with_the_Id_that_equals_the_value_ignoring_case()
    {
        await using var context = CreateContext();
        Assert.Equal(ContactId, (await context.Contacts.SingleAsync(c => c.LastName == "Doe")).Id);

        // A constant: decided as the query is translated.
        Assert.EndsWith($"WHERE (Id = '{ContactId}')",
            context.Contacts.Where(c => c.Id.Equals("003G8000012F0M1AAC", StringComparison.OrdinalIgnoreCase)).ToQueryString());
        Assert.EndsWith($"WHERE (Id = '{ContactId}')",
            context.Contacts.Where(c => string.Equals(c.Id, "003g8000012f0m1aac", StringComparison.InvariantCultureIgnoreCase)).ToQueryString());
        Assert.EndsWith($"WHERE (Id = '{ContactId}')",
            context.Contacts.Where(c => string.Equals("003G8000012F0M1aac", c.Id, StringComparison.CurrentCultureIgnoreCase)).ToQueryString());
        Assert.Equal(["Doe"], await context.Contacts.Where(c => c.Id.Equals("003G8000012F0M1AAC", StringComparison.OrdinalIgnoreCase)).Select(c => c.LastName).ToListAsync());

        // A variable: when the query runs; a lookup too.
        var id = ContactId.ToUpperInvariant();
        Assert.Equal(["Doe"], await context.Contacts.Where(c => c.Id.Equals(id, StringComparison.OrdinalIgnoreCase)).Select(c => c.LastName).ToListAsync());
        var account = _acme.ToLowerInvariant();
        Assert.Equal(2, await context.Contacts.CountAsync(c => c.AccountId!.Equals(account, StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(1, await context.Contacts.CountAsync(c => !c.AccountId!.Equals(account, StringComparison.OrdinalIgnoreCase)));
        Assert.EndsWith("WHERE (:account AND (AccountId = :account))", context.Contacts.Where(c => c.AccountId!.Equals(account, StringComparison.OrdinalIgnoreCase)).ToQueryString());

        // A null equals a null.
        string? none = null;
        Assert.Equal(["Poe"], await context.Contacts.Where(c => c.AccountId!.Equals(none, StringComparison.OrdinalIgnoreCase)).Select(c => c.LastName).ToListAsync());
        Assert.EndsWith("WHERE (AccountId = null)", context.Contacts.Where(c => string.Equals(c.AccountId, null, StringComparison.OrdinalIgnoreCase)).ToQueryString());

        // The plain comparison is Salesforce's: with case (the in-memory org matches Ids as Salesforce does).
        Assert.Equal(0, await context.Contacts.CountAsync(c => c.Id == id));
        var shortId = ContactId[..15];
        Assert.Equal(1, await context.Contacts.CountAsync(c => c.Id == shortId));
    }

    [Fact]
    public async Task A_value_no_Id_equals_ignoring_case_matches_no_record()
    {
        await using var context = CreateContext();

        // Not 18 letters and digits, a suffix with a character other than A-Z and 0-5, a bit set for a digit: never sent
        // (Salesforce rejects a value that isn't an Id).
        foreach (var value in new[] { "acme", "003g8000012F0m1AA9", "003g8000012F0m1BAC", "003g8000012F0m1-AC" })
        {
            Assert.Equal(0, await context.Contacts.CountAsync(c => c.Id.Equals(value, StringComparison.OrdinalIgnoreCase)));
            Assert.Equal(3, await context.Contacts.CountAsync(c => !c.Id.Equals(value, StringComparison.OrdinalIgnoreCase)));
            Assert.DoesNotContain(value, context.Contacts.Where(c => c.Id.Equals(value, StringComparison.OrdinalIgnoreCase)).ToQueryString()
                .Split('\n').Last());
        }

        Assert.EndsWith("WHERE (Id = null)", context.Contacts.Where(c => c.Id.Equals("acme", StringComparison.OrdinalIgnoreCase)).ToQueryString());
        Assert.Equal(0, await context.Accounts.CountAsync(a => a.OwnerId!.Equals("garbage", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(2, await context.Accounts.CountAsync(a => !a.OwnerId!.Equals("garbage", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public async Task A_15_character_Id_compared_ignoring_case_fails_saying_why()
    {
        await using var context = CreateContext();

        // The Ids of several records equal it ignoring case.
        var constant = Assert.Throws<InvalidOperationException>(() =>
            context.Contacts.Where(c => c.Id.Equals("003g8000012f0m1", StringComparison.OrdinalIgnoreCase)).ToList()).Message;
        Assert.Contains("15-character Id '003g8000012f0m1'", constant);
        Assert.Contains("pass the 18-character Id", constant);

        var id = ContactId[..15];
        var variable = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            context.Contacts.Where(c => c.Id.Equals(id, StringComparison.OrdinalIgnoreCase)).ToListAsync());
        Assert.Contains("compare with ==", variable.Message);

        // With ==, Salesforce matches it with its case.
        Assert.Equal(1, await context.Contacts.CountAsync(c => c.Id == id));
    }

    [Fact]
    public async Task An_Id_compared_with_its_case_is_the_comparison()
    {
        await using var context = CreateContext();

        Assert.EndsWith($"WHERE (Id = '{ContactId}')", context.Contacts.Where(c => c.Id.Equals(ContactId, StringComparison.Ordinal)).ToQueryString());
        Assert.Equal(1, await context.Contacts.CountAsync(c => string.Equals(c.Id, ContactId, StringComparison.InvariantCulture)));
        Assert.Equal(0, await context.Contacts.CountAsync(c => c.Id.Equals(ContactId.ToUpperInvariant(), StringComparison.Ordinal)));

        // Text stays refused case-sensitively (SOQL ignores case).
        Assert.Contains("a case-sensitive string.Equals() can't be translated",
            Assert.Throws<InvalidOperationException>(() => context.Contacts.Where(c => c.LastName!.Equals("Doe", StringComparison.Ordinal)).ToList()).Message);
    }

    [Fact]
    public void StartsWith_EndsWith_and_Contains_of_an_Id_are_refused()
    {
        using var context = CreateContext();

        string Error(System.Linq.Expressions.Expression<Func<Contact, bool>> filter)
            => Assert.Throws<InvalidOperationException>(() => context.Contacts.Where(filter).ToList()).Message;

        // Salesforce rejects LIKE of an Id or a lookup (INVALID_QUERY_FILTER_OPERATOR, checked in an org), whatever the case.
        Assert.Contains("can't filter an Id or a lookup with LIKE ('Id' is an Id", Error(c => c.Id.StartsWith("003")));
        Assert.Contains("StartsWith() of it", Error(c => c.Id.StartsWith("003", StringComparison.OrdinalIgnoreCase)));
        Assert.Contains("'AccountId' is an Id", Error(c => c.AccountId!.EndsWith("AAA")));
        Assert.Contains("Contains() of it", Error(c => c.AccountId!.Contains("000", StringComparison.InvariantCultureIgnoreCase)));
        Assert.Contains("EF.Functions.Like of it", Error(c => EF.Functions.Like(c.AccountId!, "001%")));
        Assert.Contains("'Account.Id' is an Id", Error(c => c.Account!.Id.StartsWith("001")));

        // A text field named like a lookup, marked as text, is text.
        Assert.EndsWith("WHERE JigsawContactId LIKE 'x%'", context.Contacts.Where(c => c.JigsawContactId!.StartsWith("x")).ToQueryString());
    }

    [Fact]
    public async Task Merged_reads_compare_an_Id_ignoring_case_on_the_client()
    {
        await using var context = CreateContext(textOnClient: true);

        var id = ContactId.ToLowerInvariant();
        var garbage = "garbage";
        var query = context.Accounts.Where(a => a.Id == _acme).Select(a => new
        {
            All = a.Contacts.Count(),
            Doe = a.Contacts.Count(c => c.Id.Equals(id, StringComparison.OrdinalIgnoreCase)),
            NotDoe = a.Contacts.Count(c => !c.Id.Equals(id, StringComparison.OrdinalIgnoreCase)),
            None = a.Contacts.Count(c => c.Id.Equals(garbage, StringComparison.OrdinalIgnoreCase)),
        });

        var row = await query.SingleAsync();
        Assert.Equal((2, 1, 1, 0), (row.All, row.Doe, row.NotDoe, row.None));

        // Compared with the row's fields on the client, also with a comparison ignoring case (as SOQL translates it).
        var owners = await context.Accounts.OrderBy(a => a.Name).Select(a => new
        {
            SameOwner = a.Contacts.Count(c => c.OwnerId!.Equals(a.OwnerId, StringComparison.OrdinalIgnoreCase)),
            SameOwnerStatic = a.Contacts.Count(c => string.Equals(c.OwnerId, a.OwnerId, StringComparison.InvariantCultureIgnoreCase)),
            NamedAfter = a.Contacts.Count(c => c.LastName!.Equals(a.Name, StringComparison.OrdinalIgnoreCase)),
        }).ToListAsync();
        Assert.Equal([(1, 1, 0), (0, 0, 0)], owners.Select(o => (o.SameOwner, o.SameOwnerStatic, o.NamedAfter)));

        // Compared with the row's Id on the client: StartsWith of an Id is refused there too.
        Assert.Contains("which Salesforce can't filter with LIKE", Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.Select(a => a.Contacts.Count(c => c.OwnerId!.StartsWith(a.OwnerId!))).ToList()).Message);
    }

    [Fact]
    public async Task An_Id_compared_ordinally_equals_only_its_18_characters()
    {
        await using var context = CreateContext();

        // LINQ's ordinal comparison of the 18-character Id with its 15-character form is false; == keeps Salesforce's
        // matching of either form.
        var shortId = ContactId[..15];
        Assert.Equal(0, await context.Contacts.CountAsync(c => c.Id.Equals(shortId, StringComparison.Ordinal)));
        Assert.Equal(3, await context.Contacts.CountAsync(c => !c.Id.Equals(shortId, StringComparison.Ordinal)));
        Assert.Equal(0, await context.Contacts.CountAsync(c => string.Equals(c.Id, "003g8000012F0m1", StringComparison.Ordinal)));
        Assert.EndsWith("WHERE (Id = null)", context.Contacts.Where(c => c.Id.Equals("003g8000012F0m1", StringComparison.Ordinal)).ToQueryString());
        Assert.Equal(1, await context.Contacts.CountAsync(c => c.Id == shortId));
        // An 18-character value whose suffix doesn't encode its case isn't an Id either; the Id itself is.
        var mixed = ContactId[..15].ToLowerInvariant() + ContactId[15..];
        Assert.Equal(0, await context.Contacts.CountAsync(c => c.Id.Equals(mixed, StringComparison.Ordinal)));
        var id = ContactId;
        Assert.Equal(1, await context.Contacts.CountAsync(c => c.Id.Equals(id, StringComparison.Ordinal)));
        string? none = null;
        Assert.Equal(1, await context.Contacts.CountAsync(c => c.AccountId!.Equals(none, StringComparison.Ordinal)));
    }

    [Fact]
    public void A_field_taken_for_a_lookup_only_by_its_name_is_refused_where_lookups_and_text_differ()
    {
        using var context = CreateContext();

        string Error(System.Linq.Expressions.Expression<Func<Contact, bool>> filter)
            => Assert.Throws<InvalidOperationException>(() => context.Contacts.Where(filter).ToList()).Message;

        Assert.Contains("'LegacyId' is taken for a lookup only because its name ends in Id", Error(c => c.LegacyId!.Equals("x", StringComparison.OrdinalIgnoreCase)));
        Assert.Contains("IsSalesforceReference(false)", Error(c => c.LegacyId!.Equals("x", StringComparison.Ordinal)));
        Assert.Contains("Mark the property with IsSalesforceReference()", Error(c => c.LegacyId!.StartsWith("x")));
        Assert.Contains("only because its name ends in Id", Error(c => EF.Functions.Like(c.LegacyId!, "x%")));

        // == stays as it was (the same SOQL for a lookup and text); marked lookups follow the Id rules.
        Assert.EndsWith("WHERE (LegacyId = 'x')", context.Contacts.Where(c => c.LegacyId == "x").ToQueryString());
        Assert.EndsWith("WHERE (OwnerId = '005000000000001AAA')",
            context.Contacts.Where(c => c.OwnerId!.Equals("005000000000001aaa", StringComparison.OrdinalIgnoreCase)).ToQueryString());
    }

    [Fact]
    public void LIKE_of_an_Id_is_refused_whatever_the_comparison_and_the_pattern()
    {
        using var context = CreateContext();

        string Error(System.Linq.Expressions.Expression<Func<Contact, bool>> filter)
            => Assert.Throws<InvalidOperationException>(() => context.Contacts.Where(filter).ToList()).Message;

        // A case-sensitive comparison doesn't say to ignore case; a field as the pattern doesn't hide the Id.
        var ordinal = Error(c => c.OwnerId!.StartsWith("005", StringComparison.Ordinal));
        Assert.Contains("can't filter an Id or a lookup with LIKE", ordinal);
        Assert.DoesNotContain("OrdinalIgnoreCase", ordinal);
        Assert.Contains("can't filter an Id or a lookup with LIKE", Error(c => c.OwnerId!.StartsWith(c.LastName!)));
    }

    [Fact]
    public async Task The_in_memory_org_matches_Ids_in_split_IN_lists_and_semi_joins_with_their_case()
    {
        var org = new InMemorySalesforceOrg();
        var acme = org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Acme" });
        org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Beta" });
        // A lookup holding another case of the Id (Salesforce would have saved the Id): not the account's child.
        org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Doe", ["AccountId"] = acme.ToLowerInvariant() });
        await using var context = new CrmContext(new DbContextOptionsBuilder<CrmContext>().UseSalesforceInMemory(org).Options);

        Assert.Equal(0, await context.Accounts.CountAsync(a => a.Contacts.Any()));

        // A list long enough to be split into several queries (SoqlInLiterals).
        var many = Enumerable.Range(100, 2000).Select(i => $"001{i:D12}AAA").ToList();
        var lowered = many.Append(acme.ToLowerInvariant()).ToList();
        var exact = many.Append(acme).ToList();
        Assert.Equal(0, await context.Accounts.CountAsync(a => lowered.Contains(a.Id)));
        Assert.Equal(["Acme"], await context.Accounts.Where(a => exact.Contains(a.Id)).Select(a => a.Name).ToListAsync());
    }

    [Fact]
    public void Ids_are_matched_as_Salesforce_matches_them()
    {
        // With case, by the 15- or the 18-character form; an 18-character value whose suffix doesn't encode the case of
        // its first 15 characters isn't the Id (checked in an org: neither the Id's first 15 characters in lowercase with
        // its suffix, nor its suffix lowercased, match it).
        Assert.True(SalesforceClientText.AreSameId(ContactId, ContactId[..15]));
        Assert.False(SalesforceClientText.AreSameId(ContactId, ContactId.ToLowerInvariant()));
        Assert.False(SalesforceClientText.AreSameId(ContactId, ContactId[..15].ToLowerInvariant() + ContactId[15..]));
        Assert.False(SalesforceClientText.AreSameId(ContactId, ContactId[..15] + "AAA"));
        Assert.False(SalesforceClientText.AreSameId(ContactId, ContactId[..15] + "aac"));

        Assert.Equal(ContactId, SalesforceClientText.IdIgnoringCase(ContactId.ToLowerInvariant(), "Id"));
        Assert.Equal(ContactId, SalesforceClientText.IdIgnoringCase(ContactId.ToUpperInvariant(), "Id"));
        Assert.Equal("001000000000001AAA", SalesforceClientText.IdIgnoringCase("001000000000001aaa", "Id"));
        Assert.Null(SalesforceClientText.IdIgnoringCase(null, "Id"));
        Assert.Null(SalesforceClientText.IdIgnoringCase("003g8000012F0m1AAB", "Id")); // B sets the bit of the 11th character, the digit 2
        Assert.Null(SalesforceClientText.IdIgnoringCase("003g8000012F0m1AA6", "Id"));
        Assert.True(SalesforceClientText.MatchesIdIgnoringCase(null, "Id"));
        Assert.Equal(ContactId, SalesforceClientText.ExactId(ContactId));
        Assert.Null(SalesforceClientText.ExactId(ContactId[..15]));
        Assert.Null(SalesforceClientText.ExactId(ContactId.ToLowerInvariant()));
        Assert.True(SalesforceClientText.MatchesExactId(null));
        Assert.False(SalesforceClientText.MatchesIdIgnoringCase("x", "Id"));
        Assert.Throws<InvalidOperationException>(() => SalesforceClientText.IdIgnoringCase(ContactId[..15], "Id"));
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
        public DbSet<Contact> Contacts => Set<Contact>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Contact>().Property(c => c.JigsawContactId).IsSalesforceReference(false);
            modelBuilder.Entity<Contact>().Property(c => c.OwnerId).IsSalesforceReference();
            modelBuilder.Entity<Account>().Property(a => a.OwnerId).IsSalesforceReference();
        }
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? OwnerId { get; set; }
        public List<Contact> Contacts { get; set; } = [];
    }

    private class Contact
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public string? AccountId { get; set; }
        public Account? Account { get; set; }
        public string? JigsawContactId { get; set; }
        public string? OwnerId { get; set; }

        // Unmarked: taken for a lookup only by its name.
        public string? LegacyId { get; set; }
    }
}
