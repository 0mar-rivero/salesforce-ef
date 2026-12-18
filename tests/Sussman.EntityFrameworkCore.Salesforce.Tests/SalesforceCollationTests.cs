using Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>
/// <see cref="SalesforceCollation"/> against how an org ordered text (LiveTextOrderingTests orders the same texts in one).
/// </summary>
public class SalesforceCollationTests
{
    /// <summary>
    /// Texts in the order a developer org (en_US, API v67) sorted them with <c>ORDER BY LastName</c>: each item a text, or
    /// texts that tie (the next ordering decided, both ways).
    /// </summary>
    public static readonly object[] OrgOrder =
    [
        "_", "-", ",", ";", ":", "!", "?", ".", "'", "\"", "(", ")", "[", "]", "{", "}", "@", "*", "/", "\\", "&", "#", "%", "`", "^", "+", "<", "=",
        ">", "|", "~", "$", "0", "1", "10", "2", "3", "4", "5", "6", "7", "8", "9", new[] { "a", "A" }, "a b", "a_b", "a-b", "a.b", "a[b", "a{b",
        "a^b", "a~", "a0", new[] { "ab", "aB", "Ab", "AB" }, new[] { "aZ", "az" }, "aé", "a\u0301", "a€", new[] { "b", "B" }, "e", "ez", "e\u0301",
        "f", "fi", "fj", new[] { "i", "I" }, "ia", "iz", "k", new[] { "s", "S" }, new[] { "ss", "SS" }, "st", "t", new[] { "X", "x" }, "x x", "x_x",
        "x-x", "x,x", "x;x", "x:x", "x!x", "x?x", "x.x", "x'x", "x\"x", "x(x", "x)x", "x[x", "x]x", "x{x", "x}x", "x@x", "x*x", "x/x", "x\\x", "x&x",
        "x#x", "x%x", "x`x", "x^x", "x+x", "x<x", "x=x", "x>x", "x|x", "x~x", "x$x", "x0x", "x1x", "x2x", "x3x", "x4x", "x5x", "x6x", "x7x", "x8x",
        "x9x", new[] { "xAx", "xax" }, new[] { "xBx", "xbx" }, "xx", new[] { "xXx", "xxx" }, new[] { "xYx", "xyx" }, new[] { "xZx", "xzx" },
        "x\u00A0x", "x\u2013x", "x\u3000x", new[] { "Y", "y" }, new[] { "z", "Z" }, "µ", "Á", "Å", "Æ", "É", new[] { "Éa", "ÉA" }, "Ñ", "Ö", "ß",
        "à", "á", "å", "æ", "é", "éa", "ñ", "ö", "ø", "ÿ", "Ā", "ā", "İ", "ı", "Ÿ", "ſ", "Ǆ", "ǅ", new[] { "ǅa", "ǅA" }, "ǆ", "Α", "ΑΣ", "Μ", "α",
        "ας", "ασ", "β", "μ", "ω", "ϐ", "Я", "а", "я", "ẞ", "€", "\u212A", "中", new[] { "中a", "中A" }, "ﬁ", "Ｓ", "ｓ", "\U00010400", "\U00010428"
    ];

    public static IEnumerable<string[]> Groups => OrgOrder.Select(o => o as string[] ?? [(string)o]);

    [Fact]
    public void Text_is_ordered_as_the_org_ordered_it()
    {
        var groups = Groups.ToList();
        for (var i = 0; i < groups.Count; i++)
        {
            foreach (var text in groups[i])
            {
                Assert.All(groups[i], other => Assert.Equal(0, SalesforceCollation.Compare(text, other)));
                if (i + 1 < groups.Count)
                {
                    Assert.All(groups[i + 1], next => Assert.True(SalesforceCollation.Compare(text, next) < 0, $"'{text}' sorts before '{next}'"));
                    Assert.All(groups[i + 1], next => Assert.True(SalesforceCollation.Compare(next, text) > 0, $"'{next}' sorts after '{text}'"));
                }
            }
        }

        var all = groups.SelectMany(g => g).ToList();
        Assert.Equal(all, all.AsEnumerable().Reverse().OrderBy(t => t, SalesforceCollation.Comparer).ThenBy(t => all.IndexOf(t)));
    }

    [Fact]
    public void Neither_ordinal_nor_culture_comparisons_order_text_as_Salesforce()
    {
        // _ before the digits and letters, ÿ before Ā, Á before á with à between, 𐐀 (U+10400) after ｓ (U+FF53).
        Assert.True(SalesforceCollation.Compare("_", "0") < 0);
        Assert.True(string.Compare("_", "a", StringComparison.OrdinalIgnoreCase) > 0);
        Assert.True(SalesforceCollation.Compare("ÿ", "Ā") < 0);
        Assert.True(string.Compare("ÿ", "Ā", StringComparison.OrdinalIgnoreCase) > 0);
        Assert.True(SalesforceCollation.Compare("Á", "à") < 0 && SalesforceCollation.Compare("à", "á") < 0);
        Assert.True(SalesforceCollation.Compare("\U00010400", "ｓ") > 0);
        Assert.True(string.CompareOrdinal("\U00010400", "ｓ") < 0);
    }

    [Fact]
    public void Nulls_sort_first_and_ascii_case_ties()
    {
        Assert.True(SalesforceCollation.Compare(null, "") < 0);
        Assert.True(SalesforceCollation.Compare("", null) > 0);
        Assert.Equal(0, SalesforceCollation.Compare(null, null));
        Assert.Equal(0, SalesforceCollation.Compare("Acme", "ACME"));
        Assert.NotEqual(0, SalesforceCollation.Compare("René", "RENÉ"));
        Assert.True(SalesforceCollation.Compare("a", "a b") < 0);
        Assert.True(SalesforceCollation.Compare("Acme", "acme-2") < 0);
        // A lone surrogate is its code unit.
        Assert.True(SalesforceCollation.Compare("\uD800", "") < 0);
    }
}
