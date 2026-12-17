using System.Buffers;
using System.Text;

namespace Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

/// <summary>
/// Text compared as Salesforce compares it, checked in an org (API v67):
/// <list type="bullet">
/// <item>SOQL's <c>=</c>, <c>IN</c> and <c>LIKE</c> (and <c>HAVING</c>'s) ignore case with Unicode's full uppercase mapping,
/// as Java's <c>toUpperCase(Locale.ROOT)</c> does: both sides uppercased, then compared code point by code point.
/// <c>Straße</c> = <c>STRASSE</c> (ß to SS), <c>ﬁsh</c> = <c>FISH</c>, <c>Kılıç</c> = <c>KILIÇ</c> (ı to I), <c>µ</c> = <c>μ</c>,
/// <c>ᾳ</c> = <c>ᾼ</c>, while <c>istanbul</c> ≠ <c>İstanbul</c> (İ has no uppercase but itself), <c>STRAẞE</c> ≠ <c>Straße</c>,
/// the Kelvin sign ≠ K, <c>ϴ</c> ≠ <c>θ</c>, accents, ligatures like Æ, fullwidth and ASCII letters, and apostrophes
/// apart: lowercasing (or uppercasing and then lowercasing) would match those. <c>LIKE</c> matches the uppercased text
/// (<c>'%ISH'</c> matches <c>ﬁsh</c>, <c>'Straß%'</c> matches <c>STRASSE</c>).</item>
/// <item>SOQL's <c>GROUP BY</c> groups text ignoring the case of ASCII letters only: <c>Smith</c>, <c>smith</c> and
/// <c>SMITH</c> are one group, <c>Åb</c> and <c>åb</c>, <c>Straße</c> and <c>STRASSE</c>, <c>Kılıç</c> and <c>KILIÇ</c> two
/// (<see cref="GroupKeyComparer"/>).</item>
/// </list>
/// The mappings are Unicode 15.0's (<c>SalesforceCaseMapping.Data.cs</c>), the same on every machine (not .NET's, which
/// maps case simply, leaves ı and ſ as they are in <see cref="StringComparison.OrdinalIgnoreCase"/>, and depends on the
/// platform's globalization library).
/// </summary>
public static partial class SalesforceCaseMapping
{
    /// <summary>Text equal as SOQL's <c>=</c> and <c>IN</c> compare it (<see cref="AreEqual"/>), for sets and lookups.</summary>
    public static IEqualityComparer<string?> Comparer { get; } = new UppercaseComparer();

    /// <summary>Text grouped as SOQL's <c>GROUP BY</c> groups it: ignoring the case of ASCII letters only.</summary>
    public static IEqualityComparer<string?> GroupKeyComparer { get; } = new AsciiCaseComparer();

    /// <summary>
    /// <paramref name="text"/> uppercased as Java's <c>toUpperCase(Locale.ROOT)</c> does: each code point by its full
    /// uppercase mapping (ß to SS, ŉ to ʼN), else its simple one (ı to I, ǅ to Ǆ), else itself. A lone surrogate stays.
    /// </summary>
    public static string ToUpper(string text)
    {
        var i = 0;
        while (i < text.Length && text[i] < 0x80 && !char.IsAsciiLetterLower(text[i]))
        {
            i++;
        }

        if (i == text.Length)
        {
            return text;
        }

        if (Ascii.IsValid(text.AsSpan(i)))
        {
            return string.Create(text.Length, text, static (span, source) => Ascii.ToUpper(source, span, out _));
        }

        var upper = new StringBuilder(text.Length + 8).Append(text, 0, i);
        while (i < text.Length)
        {
            if (Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out var consumed) != OperationStatus.Done)
            {
                upper.Append(text[i++]);
                continue;
            }

            i += consumed;
            var value = rune.Value;
            if (value < 0x80)
            {
                upper.Append(char.IsAsciiLetterLower((char)value) ? (char)(value - 0x20) : (char)value);
            }
            else if (SpecialCodePoints.BinarySearch(value) is var special and >= 0)
            {
                upper.Append(SpecialMappings[special]);
            }
            else
            {
                AppendCodePoint(upper, SimpleUpper(value));
            }
        }

        return upper.ToString();
    }

    /// <summary>SOQL's <c>a = b</c> of text: equal when uppercased (<see cref="ToUpper"/>); a null equals only a null.</summary>
    public static bool AreEqual(string? a, string? b)
        => a == null || b == null
            ? a == null && b == null
            : Ascii.IsValid(a) && Ascii.IsValid(b)
                ? string.Equals(a, b, StringComparison.OrdinalIgnoreCase)
                : string.Equals(ToUpper(a), ToUpper(b), StringComparison.Ordinal);

    /// <summary>SOQL's <c>value LIKE 'pattern%'</c> (the pattern's text escaped): the uppercased value starts with the uppercased pattern.</summary>
    public static bool StartsWith(string value, string pattern) => ToUpper(value).StartsWith(ToUpper(pattern), StringComparison.Ordinal);

    /// <summary>SOQL's <c>value LIKE '%pattern'</c>: the uppercased value ends with the uppercased pattern.</summary>
    public static bool EndsWith(string value, string pattern) => ToUpper(value).EndsWith(ToUpper(pattern), StringComparison.Ordinal);

    /// <summary>SOQL's <c>value LIKE '%pattern%'</c>: the uppercased value contains the uppercased pattern.</summary>
    public static bool Contains(string value, string pattern) => ToUpper(value).Contains(ToUpper(pattern), StringComparison.Ordinal);

    private static int SimpleUpper(int codePoint)
    {
        var ranges = SimpleRanges;
        int low = 0, high = ranges.Length / 4 - 1;
        while (low <= high)
        {
            var middle = (low + high) / 2;
            var first = ranges[middle * 4];
            if (codePoint < first)
            {
                high = middle - 1;
            }
            else if (codePoint > ranges[middle * 4 + 1])
            {
                low = middle + 1;
            }
            else
            {
                return (codePoint - first) % ranges[middle * 4 + 2] == 0 ? codePoint + ranges[middle * 4 + 3] : codePoint;
            }
        }

        return codePoint;
    }

    private static void AppendCodePoint(StringBuilder builder, int codePoint)
    {
        if (codePoint <= 0xFFFF)
        {
            builder.Append((char)codePoint);
        }
        else
        {
            Span<char> pair = stackalloc char[2];
            new Rune(codePoint).EncodeToUtf16(pair);
            builder.Append(pair);
        }
    }

    private sealed class UppercaseComparer : IEqualityComparer<string?>
    {
        public bool Equals(string? x, string? y) => AreEqual(x, y);

        public int GetHashCode(string? text)
            => text == null ? 0 : string.GetHashCode(ToUpper(text), StringComparison.Ordinal);
    }

    private sealed class AsciiCaseComparer : IEqualityComparer<string?>
    {
        public bool Equals(string? x, string? y)
            => x == null || y == null ? x == null && y == null : EqualsIgnoringAsciiCase(x, y);

        public int GetHashCode(string? text)
        {
            if (text == null)
            {
                return 0;
            }

            var hash = new HashCode();
            foreach (var c in text)
            {
                hash.Add(char.IsAsciiLetterLower(c) ? (char)(c - 0x20) : c);
            }

            return hash.ToHashCode();
        }

        private static bool EqualsIgnoringAsciiCase(string x, string y)
        {
            if (x.Length != y.Length)
            {
                return false;
            }

            for (var i = 0; i < x.Length; i++)
            {
                var (a, b) = (x[i], y[i]);
                if (a != b && !(char.IsAsciiLetter(a) && (a | 0x20) == (b | 0x20)))
                {
                    return false;
                }
            }

            return true;
        }
    }
}
