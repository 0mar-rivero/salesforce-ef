using Microsoft.EntityFrameworkCore;
using Sussman.EntityFrameworkCore.Salesforce.Query.Expressions.Internal;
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

    private CrmContext CreateContext(bool textOnClient = true)
        => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforceInMemory(_org, o => o.CompareTextOnClient(textOnClient)).Options);

    [Fact]
    public void Text_isnt_compared_on_the_client_by_default()
    {
        using var context = CreateContext(textOnClient: false);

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
    public void Merged_text_ranges_are_compared_on_the_client_as_Salesforce_orders_text()
    {
        var omega = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Omega" });
        foreach (var name in new[] { "zed", "Émile", "_x", "Ab" })
        {
            _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = name, ["AccountId"] = omega });
        }

        using var context = CreateContext();

        var query = context.Accounts.Where(a => a.Id == _acme).Select(a => new
        {
            All = a.Contacts.Count(),
            Later = a.Contacts.Count(c => string.Compare(c.LastName, "M") > 0),
            // SMITH ties with smith (ASCII letters' case is ignored), so <= has it.
            UpTo = a.Contacts.Count(c => c.LastName!.CompareTo("smith") <= 0),
            Before = a.Contacts.Count(c => 0 < string.Compare("smith", c.LastName)),
        });
        Assert.Equal("SELECT (SELECT LastName FROM Contacts) FROM Account WHERE (Id = :_acme)", query.ToQueryString());
        var row = query.Single();
        Assert.Equal((4, 3, 3, 1), (row.All, row.Later, row.UpTo, row.Before));

        // A null sorts first: < has it, > doesn't (checked in an org).
        var beta = context.Accounts.Where(a => a.Industry == "TECH" && a.Id != _acme).Select(a => new
        {
            All = a.Contacts.Count(),
            Before = a.Contacts.Count(c => string.Compare(c.LastName, "M") < 0),
            After = a.Contacts.Count(c => string.Compare(c.LastName, "M") > 0),
        }).Single();
        Assert.Equal((2, 1, 1), (beta.All, beta.Before, beta.After));

        // ASCII (punctuation, then letters ignoring case) before other characters, by code point: É after z, as Salesforce
        // orders it (not as a culture does).
        var ordered = context.Accounts.Where(a => a.Id == omega).Select(a => new
        {
            All = a.Contacts.Count(),
            AfterZ = a.Contacts.Count(c => string.Compare(c.LastName, "z") > 0),
            BeforeA = a.Contacts.Count(c => string.Compare(c.LastName, "a") < 0),
        }).Single();
        Assert.Equal((4, 2, 1), (ordered.All, ordered.AfterZ, ordered.BeforeA));
    }

    [Fact]
    public void Ranges_of_Ids_stay_refused()
    {
        using var context = CreateContext();

        var merged = Assert.Throws<InvalidOperationException>(() => context.Accounts
            .Select(a => new { All = a.Contacts.Count(), Later = a.Contacts.Count(c => string.Compare(c.OwnerId, "005") > 0) }).ToList());
        Assert.Contains("nor ranges of picklists or Ids", merged.Message);

        var correlated = Assert.Throws<InvalidOperationException>(() => context.Accounts
            .Select(a => a.Contacts.Count(c => string.Compare(c.OwnerId, a.OwnerId) < 0)).ToList());
        Assert.Contains("a range of Ids isn't compared on the client", correlated.Message);
    }

    [Fact]
    public void A_text_range_over_a_page_of_distinct_values_is_evaluated_on_the_client()
    {
        using var context = CreateContext();
        var industries = context.Accounts.Select(a => a.Industry).Distinct().Take(5);

        // Tech (TECH, one value ignoring case), Retail and null (first).
        Assert.Equal(1, industries.Count(i => string.Compare(i, "S") > 0));
        Assert.Equal(2, industries.Count(i => string.Compare(i, "S") < 0));
        Assert.True(industries.Any(i => i!.CompareTo("tech") >= 0));
        Assert.False(industries.All(i => string.Compare(i, "A") > 0));
    }

    [Fact]
    public void Text_ranges_need_the_option()
    {
        using var context = CreateContext(textOnClient: false);

        var merged = Assert.Throws<InvalidOperationException>(() => context.Accounts
            .Select(a => new { All = a.Contacts.Count(), Later = a.Contacts.Count(c => string.Compare(c.LastName, "M") > 0) }).ToList());
        Assert.Contains("IN, LIKE and text ranges on the client as Salesforce does, turn on CompareTextOnClient()", merged.Message);

        var correlated = Assert.Throws<InvalidOperationException>(() => context.Accounts
            .Select(a => a.Contacts.Count(c => string.Compare(c.LastName, a.Name) < 0)).ToList());
        Assert.Contains("Salesforce orders text by the org's collation", correlated.Message);
        Assert.Contains("CompareTextOnClient()", correlated.Message);

        var page = Assert.Throws<InvalidOperationException>(() => context.Accounts.Select(a => a.Industry).Distinct().Take(5).Any(i => string.Compare(i, "M") > 0));
        Assert.Contains("turn on CompareTextOnClient()", page.Message);

        var ordered = Assert.Throws<InvalidOperationException>(() => context.Accounts.Select(a => new
        {
            First = a.Contacts.OrderBy(c => c.LastName).Select(c => c.LastName).FirstOrDefault(),
            Other = a.Contacts.OrderBy(c => c.LegacyId).Select(c => c.LastName).FirstOrDefault(),
        }).ToList());
        Assert.Contains("to sort text (and string picklists whose values the model lists) on the client", ordered.Message);
        Assert.Contains("Here the ordering by LegacyId isn't", ordered.Message);
    }

    [Fact]
    public void Children_compared_with_the_enclosing_rows_text_by_ranges_are_compared_on_the_client()
    {
        using var context = CreateContext();

        var rows = context.Accounts.OrderBy(a => a.Industry).ThenBy(a => a.Name).Select(a => new
        {
            a.Name,
            Before = a.Contacts.Count(c => string.Compare(c.LastName, a.Name) < 0),
            UpTo = a.Contacts.Count(c => c.LastName!.CompareTo(a.Name) <= 0),
            After = a.Contacts.Count(c => 0 > string.Compare(a.Name, c.LastName)),
        }).ToList();

        // Smith: Jones before it, SMITH tying with it, Smithers after. The account without a name (TECH): compared with a
        // null, a null ties and Roe is after (a null sorts first).
        Assert.Equal(
            [("Delta", 0, 0, 0), ("Gamma", 0, 0, 0), (null, 0, 1, 1), ("Smith", 1, 3, 1)],
            rows.Select(r => (r.Name, r.Before, r.UpTo, r.After)));
    }

    [Fact]
    public void Merged_child_reads_in_other_orders_of_text_are_sorted_on_the_client()
    {
        var omega = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Omega" });
        foreach (var (name, legacy) in new[] { ("b", "x2"), ("Á", "x1"), ("a", "x3"), ("_z", null) })
        {
            _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = name, ["LegacyId"] = legacy, ["AccountId"] = omega });
        }

        using var context = CreateContext();
        var query = context.Accounts.Where(a => a.Id == omega).Select(a => new
        {
            ByName = a.Contacts.OrderBy(c => c.LastName).Select(c => c.LastName).ToList(),
            // Descending: nulls last (sent with NULLS LAST).
            ByLegacy = a.Contacts.OrderByDescending(c => c.LegacyId).Select(c => c.LastName).ToList(),
            FirstTwo = a.Contacts.OrderBy(c => c.LegacyId).Select(c => c.LastName).Take(2).ToList(),
            Last = a.Contacts.OrderBy(c => c.LegacyId).Select(c => c.LastName).LastOrDefault(),
            Filtered = a.Contacts.Where(c => c.LegacyId != null).OrderBy(c => c.LastName).Select(c => c.LastName).FirstOrDefault(),
        });

        Assert.Equal("SELECT (SELECT LastName, LegacyId FROM Contacts ORDER BY LastName ASC) FROM Account WHERE (Id = :omega)", query.ToQueryString());
        var row = query.Single();
        Assert.Equal(["_z", "a", "b", "Á"], row.ByName);
        Assert.Equal(["a", "b", "Á", "_z"], row.ByLegacy);
        Assert.Equal(["_z", "Á"], row.FirstTwo);
        Assert.Equal("a", row.Last);
        Assert.Equal("a", row.Filtered);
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
    public void Contexts_with_and_without_the_option_dont_share_compiled_queries()
    {
        using (var on = CreateContext())
        {
            Assert.True(on.Accounts.Select(a => a.Industry).Distinct().Take(5).Any(i => i == "tech"));
        }

        using var off = CreateContext(textOnClient: false);
        Assert.Throws<InvalidOperationException>(() => off.Accounts.Select(a => a.Industry).Distinct().Take(5).Any(i => i == "tech"));
    }

    [Fact]
    public void A_compiled_query_fails_on_a_context_with_the_other_setting()
    {
        // One model for the contexts: EF Core's cache of models has a size limit, which the whole suite's models exceed, and
        // a context whose model was evicted has a new one, on which a compiled query fails before it's run.
        using var first = CreateContext();
        var model = first.Model;
        CrmContext Context(bool textOnClient)
            => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforceInMemory(_org, o => o.CompareTextOnClient(textOnClient)).UseModel(model).Options);

        var count = EF.CompileQuery((CrmContext context) => context.Accounts.Select(a => a.Industry).Distinct().Take(5).Count(i => i == "tech"));
        using (var on = Context(textOnClient: true))
        {
            Assert.Equal(1, count(on));
        }

        using (var off = Context(textOnClient: false))
        {
            Assert.Contains("compiled for a context with CompareTextOnClient(), and runs on one without it",
                Assert.Throws<InvalidOperationException>(() => count(off)).Message);
        }

        // Also a query that doesn't compare text, and the other way around.
        var named = EF.CompileQuery((CrmContext context) => context.Accounts.Count(a => a.Name == "Smith"));
        using (var off = Context(textOnClient: false))
        {
            Assert.Equal(1, named(off));
        }

        using var again = Context(textOnClient: true);
        Assert.Contains("compiled for a context without CompareTextOnClient(), and runs on one with it",
            Assert.Throws<InvalidOperationException>(() => named(again)).Message);
        Assert.Equal(1, count(again));
    }

    [Fact]
    public void Object_equals_of_text_is_compared_as_text()
    {
        using var context = CreateContext();

        var rows = context.Accounts.Where(a => a.Id == _acme).Select(a => new
        {
            Static = a.Contacts.Count(c => Equals(c.LastName, a.Name)),
            Instance = a.Contacts.Count(c => c.LastName!.Equals((object?)a.Name)),
            String = a.Contacts.Count(c => string.Equals(c.LastName, a.Name)),
        }).Single();

        // Smith and SMITH.
        Assert.Equal((2, 2, 2), (rows.Static, rows.Instance, rows.String));
    }

    [Fact]
    public void Fields_named_as_reference_fields_are_compared_as_ids()
    {
        var owner = Id18("005Ab000000XyZq");
        var account = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Owned", ["OwnerId"] = owner });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "A", ["AccountId"] = account, ["OwnerId"] = owner[..15] });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "B", ["AccountId"] = account, ["OwnerId"] = owner.ToLowerInvariant() });
        using var context = CreateContext();
        var shortOwner = owner[..15];

        var row = context.Accounts.Where(a => a.Id == account).Select(a => new
        {
            All = a.Contacts.Count(),
            ByVariable = a.Contacts.Count(c => c.OwnerId == shortOwner),
            ByRow = a.Contacts.Count(c => c.OwnerId == a.OwnerId),
        }).Single();

        // The 15-character form matches; the lowercase 18 characters don't (their suffix doesn't encode them).
        Assert.Equal((2, 1, 1), (row.All, row.ByVariable, row.ByRow));

        using var off = CreateContext(textOnClient: false);
        Assert.Throws<InvalidOperationException>(() => off.Accounts.Select(a => a.Contacts.Count(c => c.OwnerId == a.OwnerId)).ToList());
    }

    [Fact]
    public void Lookups_and_text_are_told_apart_by_their_markers_before_their_names()
    {
        var owner = Id18("005Ab000000XyZq");
        var account = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Owned", ["OwnerId"] = owner });
        // Partner__c, a lookup its name doesn't tell ([SalesforceReference]); LegacyId, text named as a lookup (IsSalesforceReference(false)).
        foreach (var (name, value) in new[] { ("A", owner[..15]), ("B", owner.ToLowerInvariant()), ("C", owner[..15]) })
        {
            _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = name, ["AccountId"] = account, ["Partner__c"] = value, ["LegacyId"] = value });
        }

        using var context = CreateContext();

        var row = context.Accounts.Where(a => a.Id == account).Select(a => new
        {
            All = a.Contacts.Count(),
            Partner = a.Contacts.Count(c => c.Partner == owner),
            Legacy = a.Contacts.Count(c => c.LegacyId == owner),
            PartnerByRow = a.Contacts.Count(c => c.Partner == a.OwnerId),
        }).Single();

        // As Ids, the 15 characters match and the lowercase 18 don't; as text, only the 18 match, ignoring case.
        Assert.Equal((3, 2, 1, 2), (row.All, row.Partner, row.Legacy, row.PartnerByRow));
    }

    [Fact]
    public void Starts_with_on_the_client_compares_as_salesforce_whichever_comparison_ignoring_case_is_written()
    {
        using var context = CreateContext();

        var ordered = context.Accounts.OrderBy(a => a.Industry).ThenBy(a => a.Name);
        Assert.Equal([0, 0, 0, 3], ordered.Select(a => a.Contacts.Count(c => c.LastName!.StartsWith(a.Name!, StringComparison.OrdinalIgnoreCase))).ToList());
        Assert.Equal([0, 0, 0, 3], ordered.Select(a => a.Contacts.Count(c => c.LastName!.StartsWith(a.Name!, StringComparison.InvariantCultureIgnoreCase))).ToList());
        Assert.Equal([0, 0, 0, 3], ordered.Select(a => a.Contacts.Count(c => c.LastName!.StartsWith(a.Name!, StringComparison.CurrentCultureIgnoreCase))).ToList());

        // A case-sensitive comparison isn't Salesforce's: refused.
        Assert.Throws<InvalidOperationException>(() => context.Accounts
            .Select(a => a.Contacts.Count(c => c.LastName!.StartsWith(a.Name!, StringComparison.Ordinal))).ToList());
    }

    [Fact]
    public void A_null_pattern_fails_as_the_query_does()
    {
        using var context = CreateContext();
        string? prefix = null;

        Assert.Contains("must not be null", Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.Select(a => a.Industry).Distinct().Take(5).Any(i => i!.StartsWith(prefix!))).Message);
        Assert.Contains("must not be null", Assert.Throws<InvalidOperationException>(() => context.Accounts
            .Select(a => new { All = a.Contacts.Count(), Prefixed = a.Contacts.Count(c => c.LastName!.StartsWith(prefix!)) }).ToList()).Message);
        Assert.Contains("must not be null", Assert.Throws<InvalidOperationException>(() => context.Accounts
            .Select(a => a.Contacts.Count(c => c.LastName!.StartsWith(prefix!) || c.LastName == a.Name)).ToList()).Message);
    }

    // The 18-character form of a 15-character Id: a suffix character per five, encoding which are uppercase.
    private static string Id18(string id)
    {
        var suffix = "";
        for (var block = 0; block < 3; block++)
        {
            var bits = 0;
            for (var bit = 0; bit < 5; bit++)
            {
                bits |= char.IsAsciiLetterUpper(id[block * 5 + bit]) ? 1 << bit : 0;
            }

            suffix += "ABCDEFGHIJKLMNOPQRSTUVWXYZ012345"[bits];
        }

        return id + suffix;
    }

    [Fact]
    public void Client_text_is_compared_as_soql_compares_it()
    {
        Assert.True(SalesforceClientText.AreEqual(null, null));
        Assert.False(SalesforceClientText.AreEqual("a", null));
        Assert.True(SalesforceClientText.AreEqual("René", "RENÉ"));
        Assert.False(SalesforceClientText.AreEqual("René", "Rene"));
        Assert.False(SalesforceClientText.IsLike(null, "a", SoqlLikeKind.StartsWith));
        Assert.False(SalesforceClientText.IsLike("a", null, SoqlLikeKind.Contains));
        Assert.True(SalesforceClientText.IsLike("Smithers", "ERS", SoqlLikeKind.EndsWith));
        // Full case mapping, as Salesforce's (checked in an org: LiveTextComparisonTests).
        Assert.True(SalesforceClientText.AreEqual("Straße", "STRASSE"));
        Assert.True(SalesforceClientText.IsLike("ﬁsh", "ISH", SoqlLikeKind.EndsWith));
        Assert.True(SalesforceClientText.IsLike("STRASSE", "Straß", SoqlLikeKind.StartsWith));

        // 15- and 18-character Ids: an 18-character one as its first 15 characters, when its suffix encodes their case (a
        // bit per character, five to each: I is the fourth); with another case it isn't the Id (checked in an org:
        // LiveIdCaseTests).
        Assert.True(SalesforceClientText.AreSameId("001Ab00000000XyIAI", "001Ab00000000Xy"));
        Assert.False(SalesforceClientText.AreSameId("001ab00000000xyIAI", "001Ab00000000Xy"));
        Assert.Equal("001Ab00000000XyIAI", Id18("001Ab00000000Xy"));
        Assert.False(SalesforceClientText.AreSameId("001Ab00000000XyIAI", "001ab00000000xy"));
        Assert.False(SalesforceClientText.AreSameId("001Ab00000000XyIAI", "001ab00000000xyiai"));
        Assert.False(SalesforceClientText.AreSameId("001Ab00000000XyIAI", null));
        Assert.True(SalesforceClientText.AreSameId(null, null));
        // Not Ids (a text field named like a reference field): text.
        Assert.True(SalesforceClientText.AreSameId("sku-42", "SKU-42"));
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

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Contact>().Property(c => c.LegacyId).IsSalesforceReference(false);
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? Industry { get; set; }
        public Level? Rating { get; set; }
        public string? OwnerId { get; set; }
        public List<Contact> Contacts { get; set; } = [];
    }

    private class Contact
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public string? AccountId { get; set; }
        public Level? Level { get; set; }
        public string? OwnerId { get; set; }
        [SalesforceField("Partner__c"), SalesforceReference]
        public string? Partner { get; set; }
        public string? LegacyId { get; set; }
        public Account? Account { get; set; }
    }
}
