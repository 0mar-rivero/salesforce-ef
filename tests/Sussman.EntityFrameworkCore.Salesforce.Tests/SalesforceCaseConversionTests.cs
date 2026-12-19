using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.EntityFrameworkCore.Salesforce.Query.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Testing;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>
/// <c>ToLower()</c>/<c>ToUpper()</c> of a text field compared with a value (the usual case-insensitive search,
/// <c>c.Email.ToLower().Contains(term.ToLower())</c>): SOQL's <c>=</c> and <c>LIKE</c>, which ignore case, when the value
/// is lowercase (uppercase) too, and no match when it isn't, as in LINQ.
/// </summary>
public class SalesforceCaseConversionTests
{
    private readonly InMemorySalesforceOrg _org = new();
    private readonly string _acme;

    public SalesforceCaseConversionTests()
    {
        _acme = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Acme", ["Industry"] = "Tech" });
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Beta_Co", ["Industry"] = "ACME" });
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = null, ["Industry"] = "Retail" });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Doe", ["Email"] = "Jane.Doe@Example.com", ["AccountId"] = _acme });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Roe", ["Email"] = "rick@roe.org", ["AccountId"] = _acme });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "DOE", ["Email"] = null, ["AccountId"] = _acme });
    }

    private CrmContext CreateContext(bool textOnClient = false)
        => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforceInMemory(_org, o => o.CompareTextOnClient(textOnClient)).Options);

    [Fact]
    public async Task A_lowered_field_compared_with_a_lowercase_constant_is_the_field_compared()
    {
        await using var context = CreateContext();

        Assert.EndsWith("WHERE (Name = 'acme')", context.Accounts.Where(a => a.Name!.ToLower() == "acme").ToQueryString());
        Assert.EndsWith("WHERE (Name = 'ACME')", context.Accounts.Where(a => a.Name!.ToUpper() == "ACME").ToQueryString());
        Assert.EndsWith("WHERE (Name = 'acme')", context.Accounts.Where(a => "acme" == a.Name!.ToLowerInvariant()).ToQueryString());
        Assert.EndsWith("WHERE (Name != 'ACME')", context.Accounts.Where(a => a.Name!.ToUpperInvariant() != "ACME").ToQueryString());
        Assert.EndsWith("WHERE Name LIKE '%cm%'", context.Accounts.Where(a => a.Name!.ToLower().Contains("cm")).ToQueryString());
        Assert.EndsWith("WHERE Name LIKE 'AC%'", context.Accounts.Where(a => a.Name!.ToUpper().StartsWith("AC")).ToQueryString());
        Assert.EndsWith("WHERE Name LIKE '%co'", context.Accounts.Where(a => a.Name!.ToLower().EndsWith("co")).ToQueryString());

        Assert.Equal(["Acme"], await context.Accounts.Where(a => a.Name!.ToLower() == "acme").Select(a => a.Name).ToListAsync());
        Assert.Equal(["Acme"], await context.Accounts.Where(a => a.Name!.ToUpper() == "ACME").Select(a => a.Name).ToListAsync());
        Assert.Equal(["Acme"], await context.Accounts.Where(a => a.Name!.ToLower().StartsWith("ac")).Select(a => a.Name).ToListAsync());
        Assert.Equal(["Beta_Co"], await context.Accounts.Where(a => a.Name!.ToLower().EndsWith("_co")).Select(a => a.Name).ToListAsync());
        // != keeps the nulls, as SOQL's != (and the relational providers' LOWER(Name) <> 'acme', lifted) do.
        Assert.Equal(2, await context.Accounts.CountAsync(a => a.Name!.ToLower() != "acme"));
        // Equals, string.Equals, nested conversions (the outermost decides).
        Assert.Equal(1, await context.Accounts.CountAsync(a => a.Name!.ToLower().Equals("acme")));
        Assert.Equal(1, await context.Accounts.CountAsync(a => string.Equals(a.Name!.ToLower(), "acme")));
        Assert.EndsWith("WHERE (Name = 'ACME')", context.Accounts.Where(a => string.Equals(a.Name, "ACME")).ToQueryString());
        Assert.Equal(1, await context.Accounts.CountAsync(a => a.Name!.ToUpper().ToLower() == "acme"));
        Assert.Equal(1, await context.Accounts.CountAsync(a => !a.Name!.ToLower().StartsWith("ac") && a.Name != null));
    }

    [Fact]
    public async Task A_constant_the_conversion_never_makes_matches_nothing()
    {
        await using var context = CreateContext();

        // In LINQ, a.Name.ToLower() is never "Acme": no record, rather than SOQL's case-insensitive Name = 'Acme'.
        Assert.Equal(0, await context.Accounts.CountAsync(a => a.Name!.ToLower() == "Acme"));
        Assert.Equal(0, await context.Accounts.CountAsync(a => a.Name!.ToUpper() == "Acme"));
        Assert.Equal(0, await context.Accounts.CountAsync(a => a.Name!.ToLower().Contains("CM")));
        Assert.Equal(0, await context.Accounts.CountAsync(a => a.Name!.ToUpperInvariant().StartsWith("Ac")));
        // And its negation every record, also those without a name.
        Assert.Equal(3, await context.Accounts.CountAsync(a => a.Name!.ToLower() != "Acme"));
        Assert.Equal(3, await context.Accounts.CountAsync(a => !a.Name!.ToLower().Contains("CM")));
        Assert.DoesNotContain("WHERE", context.Accounts.Where(a => a.Name!.ToLower() != "Acme").ToQueryString());

        // Text without letters is in both cases; a null equals a null.
        Assert.Equal(1, await context.Accounts.CountAsync(a => a.Name!.ToUpper().Contains("_")));
        Assert.Equal(1, await context.Accounts.CountAsync(a => a.Name!.ToLower() == null));
        Assert.EndsWith("WHERE (Name = null)", context.Accounts.Where(a => a.Name!.ToLower() == null).ToQueryString());
    }

    [Fact]
    public async Task A_variable_is_checked_when_the_query_runs()
    {
        await using var context = CreateContext();

        // term.ToLower() is a parameter EF Core computes on the client: lowercase, so the field's LIKE.
        var term = "DOE@EXAMPLE";
        var search = context.Contacts.Where(c => c.Email!.ToLower().Contains(term.ToLower()));
        Assert.Equal(["Doe"], await search.Select(c => c.LastName).ToListAsync());

        var email = "Rick@Roe.org";
        Assert.Equal(["Roe"], await context.Contacts.Where(c => c.Email!.ToLower() == email.ToLower()).Select(c => c.LastName).ToListAsync());
        Assert.Equal(["Roe"], await context.Contacts.Where(c => email.ToUpper() == c.Email!.ToUpper()).Select(c => c.LastName).ToListAsync());

        // A variable that isn't lowercase matches nothing (and != everything), decided as each execution runs.
        Assert.Empty(await context.Contacts.Where(c => c.Email!.ToLower() == email).ToListAsync());
        Assert.Equal(3, await context.Contacts.CountAsync(c => c.Email!.ToLower() != email));
        Assert.Empty(await context.Contacts.Where(c => c.Email!.ToLower().StartsWith(term)).ToListAsync());
        email = "rick@roe.org";
        Assert.Equal(["Roe"], await context.Contacts.Where(c => c.Email!.ToLower() == email).Select(c => c.LastName).ToListAsync());
        term = "rick";
        Assert.Equal(["Roe"], await context.Contacts.Where(c => c.Email!.ToLower().StartsWith(term)).Select(c => c.LastName).ToListAsync());
    }

    [Fact]
    public async Task The_SOQL_sent_has_the_check_of_a_variable_decided()
    {
        var executed = new List<string>();
        var client = Substitute.For<ISalesforceClient>();
        client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            executed.Add(call.Arg<string>());
            return new SalesforceQueryResult(0, true, null, []);
        });
        await using var context = new CrmContext(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(client).Options);

        var term = "Doe";
        await context.Contacts.Where(c => c.Email!.ToLower().Contains(term.ToLower())).Select(c => c.LastName).ToListAsync();
        await context.Contacts.Where(c => c.Email!.ToLower().Contains(term)).Select(c => c.LastName).ToListAsync();
        await context.Contacts.Where(c => c.Email!.ToLower() != term).Select(c => c.LastName).ToListAsync();
        Assert.Equal(
        [
            "SELECT LastName FROM Contact WHERE ((Id != null) AND Email LIKE '%doe%')",
            "SELECT LastName FROM Contact WHERE ((Id = null) AND Email LIKE '%Doe%')",
            "SELECT LastName FROM Contact WHERE ((Id != null) OR (Email != 'Doe'))"
        ], executed);
    }

    [Fact]
    public async Task Compared_with_0_a_comparison_is_equality_and_an_object_its_text()
    {
        await using var context = CreateContext();

        Assert.EndsWith("WHERE (Name = 'acme')", context.Accounts.Where(a => a.Name!.ToLower().CompareTo("acme") == 0).ToQueryString());
        Assert.Equal(1, await context.Accounts.CountAsync(a => string.Compare(a.Name!.ToUpper(), "ACME") == 0));
        Assert.Equal(3, await context.Accounts.CountAsync(a => string.Compare(a.Name!.ToLower(), "Acme") != 0));

        object text = "acme";
        Assert.Equal(1, await context.Accounts.CountAsync(a => a.Name!.ToLower().Equals(text)));
        object mixed = "Acme";
        Assert.Equal(0, await context.Accounts.CountAsync(a => a.Name!.ToLower().Equals(mixed)));
        object number = 5;
        Assert.Equal(0, await context.Accounts.CountAsync(a => a.Name!.ToLower().Equals(number)));
    }

    [Fact]
    public async Task Conditions_of_groups_on_the_client_compare_as_SOQL_would()
    {
        await using var context = CreateContext();

        // A final GroupBy's groups, filtered on the client over their rows: as the same condition in SOQL, a value the
        // conversion doesn't leave as it is matches no row, and a null name's conversion is null (it threw).
        async Task<List<string?>> Keys(System.Linq.Expressions.Expression<Func<IGrouping<string?, Account>, bool>> condition)
            => (await context.Accounts.GroupBy(a => a.Industry).Where(condition).ToListAsync()).Select(g => g.Key).OrderBy(k => k).ToList();

        Assert.Equal(["Tech"], await Keys(g => g.Count(a => a.Name!.ToLower() == "acme") > 0));
        Assert.Empty(await Keys(g => g.Count(a => a.Name!.ToLower() == "Acme") > 0));
        Assert.Equal(["ACME", "Retail", "Tech"], await Keys(g => g.All(a => a.Name!.ToLower() != "Acme")));
        Assert.Equal(["Retail"], await Keys(g => g.Any(a => a.Name!.ToLower() == null)));
        Assert.Equal(["ACME"], await Keys(g => g.Any(a => a.Name!.ToUpper().StartsWith("BETA"))));
        Assert.Empty(await Keys(g => g.Any(a => a.Name!.ToUpper().StartsWith("Beta"))));
        Assert.Equal(["ACME"], await Keys(g => g.Any(a => a.Name!.ToUpper().StartsWith("Beta", StringComparison.OrdinalIgnoreCase))));
        Assert.Equal(["Tech"], await Keys(g => g.Any(a => a.Name!.ToLower().Equals("acme"))));
        Assert.Empty(await Keys(g => g.Any(a => string.Equals(a.Name!.ToLower(), "Acme"))));
    }

    [Fact]
    public async Task A_conversion_under_a_comparison_ignoring_case_changes_nothing()
    {
        await using var context = CreateContext();

        Assert.EndsWith("WHERE Name LIKE '%CM%'",
            context.Accounts.Where(a => a.Name!.ToLower().Contains("CM", StringComparison.OrdinalIgnoreCase)).ToQueryString());
        Assert.Equal(1, await context.Accounts.CountAsync(a => a.Name!.ToLower().Contains("CM", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(1, await context.Accounts.CountAsync(a => a.Name!.ToUpper().Equals("acme", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(1, await context.Accounts.CountAsync(a => string.Equals(a.Name!.ToLower(), "ACME", StringComparison.InvariantCultureIgnoreCase)));
    }

    [Fact]
    public async Task Salesforce_compares_the_text_as_it_compares_any_text()
    {
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "STRASSE" });
        await using var context = CreateContext();

        // Salesforce's = uppercases both sides with the full case mapping (ß is SS), where .NET's ToLower() maps case one
        // character to one: the field compared as Salesforce compares text, as for StringComparison.OrdinalIgnoreCase.
        Assert.Equal(["STRASSE"], await context.Accounts.Where(a => a.Name!.ToLower() == "straße").Select(a => a.Name).ToListAsync());
        Assert.False(SalesforceClientText.IsLowercase("Straße"));
        Assert.True(SalesforceClientText.IsLowercase("straße"));
        Assert.True(SalesforceClientText.IsUppercase("STRAßE"));
        Assert.True(SalesforceClientText.IsLowercase(null));
    }

    [Fact]
    public void What_stays_refused_says_why()
    {
        using var context = CreateContext();

        string Error(System.Linq.Expressions.Expression<Func<Account, bool>> filter)
            => Assert.Throws<InvalidOperationException>(() => context.Accounts.Where(filter).ToList()).Message;

        // Ids are matched with their case, also under a comparison ignoring case.
        Assert.Contains("'Id' is an Id", Error(a => a.Id.ToUpper().StartsWith("001", StringComparison.OrdinalIgnoreCase)));
        Assert.Contains("'OwnerId' is an Id", Error(a => string.Equals(a.OwnerId!.ToLower(), "005xx", StringComparison.OrdinalIgnoreCase)));
        Assert.Contains("'OwnerId' is an Id", Error(a => a.Name!.Equals(a.OwnerId!.ToLower(), StringComparison.OrdinalIgnoreCase)));
        Assert.Contains("Salesforce matches Ids with their case", Error(a => a.Id.ToLower() == "001xx0000000001"));
        Assert.Contains("'Id' is an Id", Error(a => a.Id.ToUpper().StartsWith("001")));
        Assert.Contains("'OwnerId' is an Id", Error(a => a.OwnerId!.ToLower() == "005xx"));
        // Two fields, lowered or not.
        Assert.Contains("not with another field (Name = Industry)", Error(a => a.Name!.ToLower() == a.Industry!.ToLower()));
        Assert.Contains("not with another field (Name = Industry)", Error(a => a.Name!.ToLower() == a.Industry));
        // Ranges, in Salesforce's order of text.
        Assert.Contains("can't be translated in a range", Error(a => string.Compare(a.Name!.ToLower(), "m") < 0));
        Assert.Contains("can't be translated in a range", Error(a => a.Name!.ToUpper().CompareTo("M") >= 0));
        // Compared with what isn't a value.
        Assert.Contains("ToLower() of a field translates only compared with a value", Error(a => a.Name!.ToLower().Contains(a.Industry!)));
        // Orderings: Salesforce's ignores the case of ASCII letters only.
        var ordering = Assert.Throws<InvalidOperationException>(() => context.Accounts.OrderBy(a => a.Name!.ToLower()).ToList()).Message;
        Assert.Contains("SOQL can't order by ToLower() of a field", ordering);
        Assert.Contains("ORDER BY Name", ordering);
        Assert.Contains("SOQL can't order by ToUpperInvariant()", Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.OrderBy(a => a.Industry).ThenByDescending(a => a.Name!.ToUpperInvariant()).ToList()).Message);
    }

    [Fact]
    public void Merged_reads_compare_the_conversions_on_the_client()
    {
        using var context = CreateContext(textOnClient: true);

        var query = context.Accounts.Where(a => a.Id == _acme).Select(a => new
        {
            All = a.Contacts.Count(),
            Does = a.Contacts.Count(c => c.LastName!.ToLower() == "doe"),
            Mixed = a.Contacts.Count(c => c.LastName!.ToLower() == "Doe"),
            NotMixed = a.Contacts.Count(c => c.LastName!.ToLower() != "Doe"),
            Example = a.Contacts.Count(c => c.Email!.ToUpper().Contains("EXAMPLE")),
        });

        Assert.Equal("SELECT (SELECT LastName, Email FROM Contacts) FROM Account WHERE (Id = :_acme)", query.ToQueryString());
        var row = query.Single();
        Assert.Equal((3, 2, 0, 3, 1), (row.All, row.Does, row.Mixed, row.NotMixed, row.Example));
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
        public string? OwnerId { get; set; }
        public List<Contact> Contacts { get; set; } = [];
    }

    private class Contact
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public string? Email { get; set; }
        public string? AccountId { get; set; }
        public Account? Account { get; set; }
    }
}
