using Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>
/// <see cref="SalesforceCaseMapping"/> against what an org did (LiveTextComparisonTests checks the same pairs in one).
/// </summary>
public class SalesforceCaseMappingTests
{
    // Each pair: text stored, a literal compared with =, and whether Salesforce matched them (checked in an org).
    public static TheoryData<string, string, bool> Pairs => new()
    {
        { "Smith", "SMITH", true },
        { "René", "RENÉ", true },
        { "René", "Rene", false },
        { "Æsir", "Aesir", false },
        { "O'Brien", "O’Brien", false },
        { "Σίσυφος", "σίσυφοσ", true },
        { "σοφος", "σοφοσ", true },
        { "Ǆemal", "ǅemal", true },
        { "Ｓmith", "ｓmith", true },
        { "Ｓmith", "Smith", false },
        { "İstanbul", "İSTANBUL", true },
        { "İstanbul", "istanbul", false },
        { "i̇stanbul", "İstanbul", false },
        { "İx", "ix", false },
        { "ıx", "ix", true },
        { "Kılıç", "KILIÇ", true },
        { "Kılıç", "kiliç", true },
        { "Straße", "STRASSE", true },
        { "Straße", "strasse", true },
        { "Straße", "STRAẞE", false },
        { "ẞ", "SS", false },
        { "ẞ", "ß", false },
        { "ﬁsh", "FISH", true },
        { "ﬀ", "FF", true },
        { "ﬆ", "ST", true },
        { "ﬅ", "ST", true },
        { "ŉ", "ʼN", true },
        { "ǰ", "J̌", true },
        { "և", "ԵՒ", true },
        { "ᾳ", "ΑΙ", true },
        { "ᾳ", "ᾼ", true },
        { "ꭰ", "Ꭰ", true },
        { "ſ", "S", true },
        { "ϐ", "β", true },
        { "µ", "μ", true },
        { "\U00010428", "\U00010400", true },
        // Uppercase letters whose lowercase is another's: lowercasing would match them, Salesforce doesn't.
        { "Kelvin", "kelvin", false },
        { "Kelvin", "KELVIN", false },
        { "Ωhm", "ωhm", false },
        { "Ångstrom", "ångstrom", false },
        { "ϴ", "θ", false },
    };

    [Theory]
    [MemberData(nameof(Pairs))]
    public void Text_is_equal_as_salesforce_compares_it(string stored, string literal, bool equal)
    {
        Assert.Equal(equal, SalesforceCaseMapping.AreEqual(stored, literal));
        Assert.Equal(equal, SalesforceCaseMapping.AreEqual(literal, stored));
        Assert.Equal(equal, SalesforceCaseMapping.Comparer.Equals(stored, literal));
        if (equal)
        {
            Assert.Equal(SalesforceCaseMapping.Comparer.GetHashCode(stored), SalesforceCaseMapping.Comparer.GetHashCode(literal));
        }
    }

    [Fact]
    public void Text_is_uppercased_with_full_case_mapping()
    {
        Assert.Equal("STRASSE", SalesforceCaseMapping.ToUpper("Straße"));
        Assert.Equal("KILIÇ", SalesforceCaseMapping.ToUpper("Kılıç"));
        Assert.Equal("ΐ".Length + 2, SalesforceCaseMapping.ToUpper("ΐ").Length);
        Assert.Equal("İSTANBUL", SalesforceCaseMapping.ToUpper("İstanbul"));
        Assert.Equal("\U00010400", SalesforceCaseMapping.ToUpper("\U00010428"));

        // ASCII without lowercase letters is returned as it is; a lone surrogate stays.
        const string upper = "ACME-42 & CO.";
        Assert.Same(upper, SalesforceCaseMapping.ToUpper(upper));
        Assert.Equal("ACME", SalesforceCaseMapping.ToUpper("Acme"));
        Assert.Equal("A\uD800B", SalesforceCaseMapping.ToUpper("a\uD800b"));
        Assert.Equal("", SalesforceCaseMapping.ToUpper(""));

        Assert.True(SalesforceCaseMapping.AreEqual(null, null));
        Assert.False(SalesforceCaseMapping.AreEqual("a", null));
    }

    [Fact]
    public void Like_matches_the_uppercased_text()
    {
        // Checked in an org: LIKE 'STRAS%', 'Straß%' and '%ßE' match Straße, '%ẞE' doesn't; 'F%' matches ﬀ and ﬁsh,
        // 'FI%' and '%ISH' ﬁsh; 'kil%' Kılıç; '%İ%' İx but not ix or ıx.
        Assert.True(SalesforceCaseMapping.StartsWith("Straße", "STRAS"));
        Assert.True(SalesforceCaseMapping.StartsWith("STRASSE", "Straß"));
        Assert.True(SalesforceCaseMapping.EndsWith("Straße", "ßE"));
        Assert.False(SalesforceCaseMapping.EndsWith("Straße", "ẞE"));
        Assert.True(SalesforceCaseMapping.StartsWith("ﬀ", "F"));
        Assert.True(SalesforceCaseMapping.StartsWith("ﬁsh", "FI"));
        Assert.False(SalesforceCaseMapping.StartsWith("ﬀ", "FI"));
        Assert.True(SalesforceCaseMapping.EndsWith("ﬁsh", "ISH"));
        Assert.True(SalesforceCaseMapping.StartsWith("Kılıç", "kil"));
        Assert.True(SalesforceCaseMapping.Contains("İx", "İ"));
        Assert.False(SalesforceCaseMapping.Contains("ix", "İ"));
        Assert.False(SalesforceCaseMapping.Contains("ıx", "İ"));
        Assert.True(SalesforceCaseMapping.Contains("Kelvin", "I"));
        Assert.False(SalesforceCaseMapping.StartsWith("Rene", "RENÉ"));
    }

    [Fact]
    public void Like_patterns_match_code_points_of_the_uppercased_text()
    {
        // Checked in an org: '_' matches a supplementary character, '__' doesn't; 'STRA__E' matches Straße.
        Assert.True(SalesforceClientText.MatchesLikePattern("\U00010428", "_"));
        Assert.False(SalesforceClientText.MatchesLikePattern("\U00010428", "__"));
        Assert.True(SalesforceClientText.MatchesLikePattern("a\U00010428b", "A_B"));
        Assert.True(SalesforceClientText.MatchesLikePattern("a\U00010428b", "%B"));
        Assert.True(SalesforceClientText.MatchesLikePattern("Straße", "STRA__E"));
        Assert.False(SalesforceClientText.MatchesLikePattern("Straße", "stra_e"));
        Assert.True(SalesforceClientText.MatchesLikePattern("50%\noff", @"50\%_OFF"));
        Assert.False(SalesforceClientText.MatchesLikePattern("50x off", @"50\%%"));
        // A lone surrogate is one character.
        Assert.True(SalesforceClientText.MatchesLikePattern("x\uD800", "X_"));
        Assert.True(SalesforceClientText.MatchesLikePattern("\uDC00x", "_X"));
    }

    [Fact]
    public void Group_keys_ignore_the_case_of_ascii_letters_only()
    {
        // Checked in an org: GROUP BY LastName puts Smith, smith and SMITH in one group, and each of these pairs in two.
        var comparer = SalesforceCaseMapping.GroupKeyComparer;
        Assert.True(comparer.Equals("Smith", "SMITH"));
        Assert.Equal(comparer.GetHashCode("Smith"), comparer.GetHashCode("sMITH"));
        Assert.True(comparer.Equals(null, null));
        Assert.False(comparer.Equals("a", null));
        foreach (var (first, second) in new[] { ("Åb", "åb"), ("Straße", "STRASSE"), ("Kılıç", "KILIÇ"), ("µ", "μ"), ("σοφος", "ΣΟΦΟΣ"), ("ǅemal", "Ǆemal"), ("Ix", "ıx"), ("a", "ab"), ("@", "`") })
        {
            Assert.False(comparer.Equals(first, second), $"{first} {second}");
        }
    }
}
