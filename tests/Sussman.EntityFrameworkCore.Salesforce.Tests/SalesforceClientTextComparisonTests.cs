using Microsoft.EntityFrameworkCore;
using Sussman.EntityFrameworkCore.Salesforce.Query.Expressions;
using Sussman.EntityFrameworkCore.Salesforce.Query.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Testing;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>
/// <c>CompareTextOnClient()</c>: text and picklists compared on the client where only Salesforce could compare them
/// otherwise (merged reads of a child relationship, children compared with the enclosing row, conditions over a page of
/// distinct values), refused by default.
/// </summary>
public class SalesforceClientTextComparisonTests
{
    private readonly InMemorySalesforceOrg _org = new();
    private readonly string _acme;

    public SalesforceClientTextComparisonTests()
    {
        _acme = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Smith", ["Industry"] = "Tech", ["Rating"] = "Hot" });
        var beta = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = null, ["Industry"] = "TECH", ["Rating"] = "Cold" });
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Gamma", ["Industry"] = "Retail", ["Rating"] = null });
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Delta", ["Industry"] = null, ["Rating"] = null });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Smith", ["AccountId"] = _acme, ["Level"] = "hot" });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "SMITH", ["AccountId"] = _acme, ["Level"] = "Cold" });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Smithers", ["AccountId"] = _acme, ["Level"] = null });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Jones", ["AccountId"] = _acme, ["Level"] = "Hot" });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = null, ["AccountId"] = beta, ["Level"] = null });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Roe", ["AccountId"] = beta, ["Level"] = "Cold" });
    }

    private CrmContext CreateContext(StringComparison? comparison = StringComparison.OrdinalIgnoreCase)
        => new(new DbContextOptionsBuilder<CrmContext>()
            .UseSalesforceInMemory(_org, o =>
            {
                if (comparison is { } c)
                {
                    o.CompareTextOnClient(c);
                }
            })
            .Options);

    [Fact]
    public void Text_isnt_compared_on_the_client_by_default()
    {
        using var context = CreateContext(comparison: null);

        var merged = Assert.Throws<InvalidOperationException>(() => context.Accounts
            .Select(a => new { All = a.Contacts.Count(), Smiths = a.Contacts.Count(c => c.LastName == "Smith") }).ToList());
        Assert.Contains("reads it twice with different filters", merged.Message);
        Assert.Contains("turn on CompareTextOnClient()", merged.Message);

        var correlated = Assert.Throws<InvalidOperationException>(() => context.Accounts.Select(a => a.Contacts.Count(c => c.LastName == a.Name)).ToList());
        Assert.Contains("Salesforce compares text case-insensitively", correlated.Message);
        Assert.Contains("CompareTextOnClient()", correlated.Message);

        var like = Assert.Throws<InvalidOperationException>(() => context.Accounts.Select(a => a.Contacts.Count(c => c.LastName!.StartsWith(a.Name!))).ToList());
        Assert.Contains("for text only with CompareTextOnClient()", like.Message);

        var page = Assert.Throws<InvalidOperationException>(() => context.Accounts.Select(a => a.Industry).Distinct().Take(5).Any(i => i == "tech"));
        Assert.Contains("turn on CompareTextOnClient()", page.Message);

        var picklist = Assert.Throws<InvalidOperationException>(() => context.Accounts
            .Select(a => new { All = a.Contacts.Count(), Hot = a.Contacts.Count(c => c.Level == Level.Hot) }).ToList());
        Assert.Contains("turn on CompareTextOnClient()", picklist.Message);
    }

    [Fact]
    public void A_child_relationship_read_with_text_filters_is_one_subquery_filtered_again_on_the_client()
    {
        using var context = CreateContext();
        var names = new[] { "jones", "roe" };

        var query = context.Accounts.Where(a => a.Id == _acme).Select(a => new
        {
            All = a.Contacts.Count(),
            Smiths = a.Contacts.Count(c => c.LastName == "smith"),
            Others = a.Contacts.Count(c => c.LastName != "SMITH"),
            Prefixed = a.Contacts.Count(c => c.LastName!.StartsWith("smi")),
            Suffixed = a.Contacts.Count(c => c.LastName!.EndsWith("ERS")),
            Listed = a.Contacts.Count(c => names.Contains(c.LastName)),
            Equal = a.Contacts.Count(c => c.LastName!.Equals("JONES")),
        });

        Assert.Equal("SELECT (SELECT LastName FROM Contacts) FROM Account WHERE (Id = :_acme)", query.ToQueryString());
        var row = query.Single();
        Assert.Equal((4, 2, 2, 3, 1, 1, 1), (row.All, row.Smiths, row.Others, row.Prefixed, row.Suffixed, row.Listed, row.Equal));
    }

    [Fact]
    public void Merged_text_filters_have_salesforces_null_semantics()
    {
        using var context = CreateContext();

        // The account with a contact without a last name: != keeps it (two-valued), LIKE doesn't, NOT LIKE does.
        var row = context.Accounts.Where(a => a.Industry == "TECH" && a.Id != _acme).Select(a => new
        {
            All = a.Contacts.Count(),
            NotRoe = a.Contacts.Count(c => c.LastName != "roe"),
            Blank = a.Contacts.Count(c => c.LastName == null),
            Like = a.Contacts.Count(c => c.LastName!.Contains("o")),
            NotLike = a.Contacts.Count(c => !c.LastName!.Contains("o")),
        }).Single();

        Assert.Equal((2, 1, 1, 1, 1), (row.All, row.NotRoe, row.Blank, row.Like, row.NotLike));
    }

    [Fact]
    public void Merged_picklist_and_lookup_filters_are_compared_on_the_client()
    {
        using var context = CreateContext();
        var shortId = _acme[..15];

        var rows = context.Accounts.OrderBy(a => a.Industry).ThenBy(a => a.Name).Select(a => new
        {
            All = a.Contacts.Count(),
            Hot = a.Contacts.Count(c => c.Level == Level.Hot),
            Acme = a.Contacts.Count(c => c.AccountId == shortId),
        }).ToList();

        // Delta (no industry), Gamma (Retail), the TECH account, Smith (Tech).
        Assert.Equal([(0, 0, 0), (0, 0, 0), (2, 0, 0), (4, 2, 4)], rows.Select(r => (r.All, r.Hot, r.Acme)));
    }

    [Fact]
    public void Text_ranges_stay_refused()
    {
        using var context = CreateContext();

        var merged = Assert.Throws<InvalidOperationException>(() => context.Accounts
            .Select(a => new { All = a.Contacts.Count(), Later = a.Contacts.Count(c => string.Compare(c.LastName, "M") > 0) }).ToList());
        Assert.Contains("nor ranges of text or picklists", merged.Message);

        var page = Assert.Throws<InvalidOperationException>(() => context.Accounts.Select(a => a.Industry).Distinct().Take(5).Any(i => string.Compare(i, "M") > 0));
        Assert.Contains("but not their ranges", page.Message);
    }

    [Fact]
    public void Children_compared_with_the_enclosing_rows_text_are_compared_on_the_client()
    {
        using var context = CreateContext();

        var rows = context.Accounts.OrderBy(a => a.Industry).ThenBy(a => a.Name).Select(a => new
        {
            a.Name,
            Named = a.Contacts.Count(c => c.LastName == a.Name),
            Unnamed = a.Contacts.Count(c => c.LastName != a.Name),
            Prefixed = a.Contacts.Count(c => c.LastName!.StartsWith(a.Name!)),
            Rated = a.Contacts.Count(c => c.Level == a.Rating),
        }).ToList();

        Assert.Equal("SELECT Name, Rating, (SELECT LastName, Level FROM Contacts) FROM Account ORDER BY Industry ASC, Name ASC",
            context.Accounts.OrderBy(a => a.Industry).ThenBy(a => a.Name).Select(a => new
            {
                a.Name,
                Named = a.Contacts.Count(c => c.LastName == a.Name),
                Rated = a.Contacts.Count(c => c.Level == a.Rating),
            }).ToQueryString());

        // Smith: Smith and SMITH, not Smithers (which StartsWith has); the TECH account (no name): its contact without one
        // (null == null, as LINQ has it), and no StartsWith of a null.
        Assert.Equal(
            [("Delta", 0, 0, 0, 0), ("Gamma", 0, 0, 0, 0), (null, 1, 1, 0, 1), ("Smith", 2, 2, 3, 2)],
            rows.Select(r => (r.Name, r.Named, r.Unnamed, r.Prefixed, r.Rated)));
    }

    [Fact]
    public void A_condition_over_a_page_of_distinct_text_values_is_evaluated_on_the_client()
    {
        using var context = CreateContext();
        var industries = context.Accounts.Select(a => a.Industry).Distinct().Take(5);

        Assert.True(industries.Any(i => i == "tech"));
        Assert.Equal(2, industries.Count(i => i != "TECH"));
        Assert.Equal(1, industries.Count(i => i!.StartsWith("re")));
        Assert.False(industries.All(i => i == "Tech"));
        Assert.Equal(1, context.Accounts.GroupBy(a => a.Industry).Select(g => g.Key).Take(5).Count(k => k == "RETAIL"));
    }

    [Fact]
    public void Groups_compare_their_keys_with_the_comparison()
    {
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Fish", ["Industry"] = "ﬁsh" });
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Fish", ["Industry"] = "FISH" });

        // The ligature ﬁ is FI only linguistically (and in Salesforce).
        using (var ordinal = CreateContext())
        {
            Assert.Equal(2, ordinal.Accounts.Where(a => a.Name == "Fish").GroupBy(a => a.Industry).ToList().Count);
        }

        using var invariant = CreateContext(StringComparison.InvariantCultureIgnoreCase);
        Assert.Single(invariant.Accounts.Where(a => a.Name == "Fish").GroupBy(a => a.Industry).ToList());
        Assert.Single(invariant.Accounts.Where(a => a.Name == "Fish").GroupBy(a => a.Industry).Where(g => g.Key == "Fish").ToList());
    }

    [Fact]
    public void Contexts_with_and_without_the_option_dont_share_compiled_queries()
    {
        using (var on = CreateContext())
        {
            Assert.True(on.Accounts.Select(a => a.Industry).Distinct().Take(5).Any(i => i == "tech"));
        }

        using var off = CreateContext(comparison: null);
        Assert.Throws<InvalidOperationException>(() => off.Accounts.Select(a => a.Industry).Distinct().Take(5).Any(i => i == "tech"));
    }

    [Theory]
    [InlineData(StringComparison.Ordinal)]
    [InlineData(StringComparison.InvariantCulture)]
    [InlineData(StringComparison.CurrentCulture)]
    public void Only_comparisons_ignoring_case_are_accepted(StringComparison comparison)
    {
        var error = Assert.Throws<ArgumentException>(() => new DbContextOptionsBuilder<CrmContext>().UseSalesforceInMemory(_org, o => o.CompareTextOnClient(comparison)));
        Assert.Contains("Salesforce compares text ignoring case", error.Message);
    }

    [Fact]
    public void Client_text_is_compared_as_soql_compares_it()
    {
        Assert.True(SalesforceClientText.AreEqual(null, null, StringComparison.OrdinalIgnoreCase));
        Assert.False(SalesforceClientText.AreEqual("a", null, StringComparison.OrdinalIgnoreCase));
        Assert.True(SalesforceClientText.AreEqual("René", "RENÉ", StringComparison.OrdinalIgnoreCase));
        Assert.False(SalesforceClientText.AreEqual("René", "Rene", StringComparison.OrdinalIgnoreCase));
        Assert.False(SalesforceClientText.IsLike(null, "a", SoqlLikeKind.StartsWith, StringComparison.OrdinalIgnoreCase));
        Assert.False(SalesforceClientText.IsLike("a", null, SoqlLikeKind.Contains, StringComparison.OrdinalIgnoreCase));
        Assert.True(SalesforceClientText.IsLike("Smithers", "ERS", SoqlLikeKind.EndsWith, StringComparison.OrdinalIgnoreCase));

        // 15- and 18-character Ids: an 18-character one as the 15-character Id its suffix gives the case of (a bit per
        // character, five to each: I is the fourth).
        Assert.True(SalesforceClientText.AreSameId("001Ab00000000XyIAI", "001Ab00000000Xy"));
        Assert.True(SalesforceClientText.AreSameId("001ab00000000xyIAI", "001Ab00000000Xy"));
        Assert.False(SalesforceClientText.AreSameId("001Ab00000000XyIAI", "001ab00000000xy"));
        Assert.False(SalesforceClientText.AreSameId("001Ab00000000XyIAI", "001ab00000000xyiai"));
        Assert.False(SalesforceClientText.AreSameId("001Ab00000000XyIAI", null));
        Assert.True(SalesforceClientText.AreSameId(null, null));
    }

    private enum Level
    {
        Hot,
        Cold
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
        public Level? Rating { get; set; }
        public List<Contact> Contacts { get; set; } = [];
    }

    private class Contact
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public string? AccountId { get; set; }
        public Level? Level { get; set; }
        public Account? Account { get; set; }
    }
}
