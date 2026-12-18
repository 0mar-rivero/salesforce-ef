namespace Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

/// <summary>
/// Text ordered as Salesforce orders it, checked in an org (a developer org, <c>en_US</c>, API v67; other locales weren't
/// checked): SOQL's <c>ORDER BY</c>, and its ranges (<c>&lt;</c>, <c>&lt;=</c>, <c>&gt;</c>, <c>&gt;=</c>), compare text
/// code point by code point, where
/// <list type="bullet">
/// <item>ASCII sorts first, in the Unicode Collation Algorithm's order: the space, then punctuation and symbols
/// (<c>_ - , ; : ! ? . ' " ( ) [ ] { } @ * / \ &amp; # % ` ^ + &lt; = &gt; | ~ $</c>), the digits, then the letters, ignoring
/// their case (<c>a</c> and <c>A</c> are the same, so <c>Acme</c> and <c>ACME</c> tie, and the next ordering decides);</item>
/// <item>any other character sorts after ASCII, by its code point, with case (<c>Á</c> before <c>á</c>, far apart:
/// <c>Á</c> U+00C1, <c>Ñ</c> U+00D1, <c>á</c> U+00E1; <c>ẞ</c> U+1E9E after <c>я</c> U+044F; <c>𐐀</c> U+10400 after
/// <c>ｓ</c> U+FF53, as a code point, not as UTF-16);</item>
/// <item>a text that's the start of another sorts first (<c>a</c>, <c>a b</c>, <c>a-b</c>, <c>a0</c>, <c>ab</c>).</item>
/// </list>
/// Neither ordinal comparison nor a culture's does that: <c>OrdinalIgnoreCase</c> sorts <c>_</c> after the letters and
/// <c>ÿ</c> after <c>Ā</c> (comparing <c>Ÿ</c>), lowercasing sorts <c>_</c> before the letters but after the digits, and
/// <c>en-US</c> sorts accented letters with their base letters. Control characters (U+0000 to U+001F, U+007F), which
/// weren't checked, sort before the space. This is how Salesforce orders, not how it compares for equality
/// (<see cref="SalesforceCaseMapping"/>): <c>René</c> = <c>RENÉ</c>, though they don't tie in an ordering.
/// </summary>
public static class SalesforceCollation
{
    private const string AsciiOrder = " _-,;:!?.'\"()[]{}@*/\\&#%`^+<=>|~$0123456789abcdefghijklmnopqrstuvwxyz";

    // Each ASCII character's weight: control characters first (by code), then AsciiOrder's, a letter's case alike.
    private static readonly int[] AsciiWeights = CreateAsciiWeights();

    /// <summary>Text ordered as Salesforce orders it (<see cref="Compare"/>), a null first.</summary>
    public static IComparer<string?> Comparer { get; } = new CollationComparer();

    /// <summary>
    /// The order of <paramref name="left"/> and <paramref name="right"/> as Salesforce sorts them (see
    /// <see cref="SalesforceCollation"/>): negative when <paramref name="left"/> sorts first, 0 when they tie (they differ
    /// in the case of ASCII letters at most). A null sorts first.
    /// </summary>
    public static int Compare(string? left, string? right)
    {
        if (left == null || right == null)
        {
            return left == null ? right == null ? 0 : -1 : 1;
        }

        int i = 0, j = 0;
        while (i < left.Length && j < right.Length)
        {
            var difference = Weight(left, ref i) - Weight(right, ref j);
            if (difference != 0)
            {
                return difference;
            }
        }

        return (i < left.Length ? 1 : 0) - (j < right.Length ? 1 : 0);
    }

    // The weight of the code point at index (a surrogate pair is one; a lone surrogate its code unit), moving past it.
    private static int Weight(string text, ref int index)
    {
        var c = text[index++];
        if (c < 0x80)
        {
            return AsciiWeights[c];
        }

        if (char.IsHighSurrogate(c) && index < text.Length && char.IsLowSurrogate(text[index]))
        {
            return char.ConvertToUtf32(c, text[index++]);
        }

        return c;
    }

    private static int[] CreateAsciiWeights()
    {
        var weights = new int[0x80];
        var control = 0;
        for (var c = 0; c < 0x80; c++)
        {
            if (c < 0x20 || c == 0x7F)
            {
                weights[c] = control++;
            }
        }

        for (var c = 0x20; c < 0x7F; c++)
        {
            weights[c] = control + AsciiOrder.IndexOf(char.ToLowerInvariant((char)c));
        }

        return weights;
    }

    private sealed class CollationComparer : IComparer<string?>
    {
        public int Compare(string? x, string? y) => SalesforceCollation.Compare(x, y);
    }
}
