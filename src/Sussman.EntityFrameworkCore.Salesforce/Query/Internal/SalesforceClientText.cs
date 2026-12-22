using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Sussman.EntityFrameworkCore.Salesforce.Infrastructure.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Query.Expressions.Internal;

namespace Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

/// <summary>
/// Text compared on the client as SOQL compares it (<c>CompareTextOnClient</c>): ignoring case with Unicode's full
/// uppercase mapping (<see cref="SalesforceCaseMapping"/>); <c>=</c> is two-valued (a null equals only a null), and
/// <c>LIKE</c> is false for a null.
/// </summary>
public static partial class SalesforceClientText
{
    public static readonly MethodInfo AreEqualMethod = typeof(SalesforceClientText).GetMethod(nameof(AreEqual))!;
    public static readonly MethodInfo AreSameIdMethod = typeof(SalesforceClientText).GetMethod(nameof(AreSameId))!;
    public static readonly MethodInfo IsLikeMethod = typeof(SalesforceClientText).GetMethod(nameof(IsLike))!;
    public static readonly MethodInfo IsLikeOfValueMethod = typeof(SalesforceClientText).GetMethod(nameof(IsLikeOfValue))!;
    public static readonly MethodInfo CheckComparisonMethod = typeof(SalesforceClientText).GetMethod(nameof(CheckComparison))!;

    /// <summary>
    /// Fails a query compiled with a <c>CompareTextOnClient</c> setting other than its context's: a compiled query
    /// (<c>EF.CompileQuery</c>, compiled once per model) run by contexts with and without it.
    /// </summary>
    public static void CheckComparison(QueryContext queryContext, bool compiledWith)
    {
        var current = SalesforceOptionsExtension.ComparesTextOnClientOf(queryContext.Context.GetService<IDbContextOptions>());
        if (current != compiledWith)
        {
            throw new InvalidOperationException(
                $"This query was compiled for a context {(compiledWith ? "with" : "without")} CompareTextOnClient(), and runs on one "
                + $"{(current ? "with" : "without")} it: a compiled query (EF.CompileQuery) is compiled once, for the first "
                + "context that runs it. Compile it once for each setting (a compiled query each).");
        }
    }

    /// <summary><see cref="SalesforceCollation.Compare"/>: text ordered as Salesforce orders it, a null first.</summary>
    public static readonly MethodInfo CollationCompareMethod
        = typeof(SalesforceCollation).GetMethod(nameof(SalesforceCollation.Compare), [typeof(string), typeof(string)])!;

    /// <summary>
    /// The operands of <c>string.Compare(x, y)</c> or <c>x.CompareTo(y)</c> of text (the forms SOQL translates to a
    /// range when compared with 0), or null.
    /// </summary>
    public static (System.Linq.Expressions.Expression First, System.Linq.Expressions.Expression Second)? CompareOperands(
        System.Linq.Expressions.MethodCallExpression call)
        => call.Method.DeclaringType != typeof(string)
            ? null
            : call switch
            {
                { Method.Name: nameof(string.Compare), Object: null, Arguments: [{ Type: var a } first, { Type: var b } second] }
                    when a == typeof(string) && b == typeof(string) => (first, second),
                { Method.Name: nameof(string.CompareTo), Object: { } instance, Arguments: [{ Type: var a } argument] } when a == typeof(string)
                    => (instance, argument),
                _ => null
            };

    /// <summary>SOQL's <c>a = b</c> of text: null-safe.</summary>
    public static bool AreEqual(string? a, string? b) => SalesforceCaseMapping.AreEqual(a, b);

    public static readonly MethodInfo IsLowercaseMethod = typeof(SalesforceClientText).GetMethod(nameof(IsLowercase))!;
    public static readonly MethodInfo IsUppercaseMethod = typeof(SalesforceClientText).GetMethod(nameof(IsUppercase))!;

    /// <summary>
    /// Whether <paramref name="value"/> is as <c>ToLowerInvariant()</c> leaves it (a null too): what a lowered field
    /// (<c>a.Email.ToLower() == value</c>) can equal or contain; with any other value no record matches.
    /// </summary>
    public static bool IsLowercase(string? value) => value == null || string.Equals(value, value.ToLowerInvariant(), StringComparison.Ordinal);

    /// <summary>Whether <paramref name="value"/> is as <c>ToUpperInvariant()</c> leaves it (a null too).</summary>
    public static bool IsUppercase(string? value) => value == null || string.Equals(value, value.ToUpperInvariant(), StringComparison.Ordinal);

    /// <summary>
    /// SOQL's <c>a = b</c> of Ids: an 18-character Id is its 15-character form followed by three characters encoding the
    /// case of its letters, and Salesforce matches either form, exactly (checked in an org: an 18-character Id matches its
    /// first 15 characters, and not its 18 characters in lowercase, nor its first 15 in lowercase with its suffix, nor its
    /// first 15 with another suffix). So two Ids are compared as the 15-character Ids they are, ordinally; values that
    /// aren't Ids (15 letters and digits, or 18 whose suffix encodes the case of the first 15: a text field named like a
    /// reference field) are compared as text, and an Id with a value that isn't one differs from it.
    /// </summary>
    public static bool AreSameId(string? a, string? b)
        => a == null || b == null
            ? a == null && b == null
            : (ShortId(a), ShortId(b)) switch
            {
                ({ } first, { } second) => string.Equals(first, second, StringComparison.Ordinal),
                (null, null) => SalesforceCaseMapping.AreEqual(a, b),
                // An Id and something else (an 18-character Id in lowercase, whose suffix doesn't encode the case).
                _ => false
            };

    private const string SuffixCharacters = "ABCDEFGHIJKLMNOPQRSTUVWXYZ012345";

    // The 15-character Id: the Id itself, or an 18-character one's first 15 characters when its suffix encodes their case;
    // null for anything else (not an Id).
    private static string? ShortId(string id)
        => id.Length is not (15 or 18) || !id.All(char.IsAsciiLetterOrDigit)
            ? null
            : id.Length == 15 || string.Equals(id[15..], Suffix(id.AsSpan(0, 15)), StringComparison.Ordinal)
                ? id[..15]
                : null;

    // The suffix of a 15-character Id: a bit per character, set for an uppercase letter, five to each suffix character.
    private static string Suffix(ReadOnlySpan<char> id)
    {
        Span<char> suffix = stackalloc char[3];
        for (var block = 0; block < 3; block++)
        {
            var bits = 0;
            for (var bit = 0; bit < 5; bit++)
            {
                if (char.IsAsciiLetterUpper(id[block * 5 + bit]))
                {
                    bits |= 1 << bit;
                }
            }

            suffix[block] = SuffixCharacters[bits];
        }

        return new string(suffix);
    }

    public static readonly MethodInfo IdIgnoringCaseMethod = typeof(SalesforceClientText).GetMethod(nameof(IdIgnoringCase))!;
    public static readonly MethodInfo MatchesIdIgnoringCaseMethod = typeof(SalesforceClientText).GetMethod(nameof(MatchesIdIgnoringCase))!;

    /// <summary>
    /// The Id that equals <paramref name="value"/> ignoring case, as <c>a.Id.Equals(value, StringComparison.OrdinalIgnoreCase)</c>
    /// asks, or null when no Id can (or the value is null). Salesforce returns 18-character Ids, and no two of them are
    /// equal ignoring case: their last three characters encode the case of the first 15 (a bit per character, set for an
    /// uppercase letter), so the value's suffix, uppercased, says which case its letters have. A value whose suffix can't
    /// encode them (a character other than A-Z and 0-5, a bit set for a digit), or that isn't 18 letters and digits,
    /// equals no Id. A 15-character value fails: the Ids that equal it ignoring case are of several records (the case of
    /// each letter is part of the Id), and Salesforce matches a 15-character Id with its case.
    /// </summary>
    public static string? IdIgnoringCase(string? value, string field)
    {
        if (value == null)
        {
            return null;
        }

        if (value.Length == 15 && value.All(char.IsAsciiLetterOrDigit))
        {
            throw new InvalidOperationException(
                $"'{field}' is compared ignoring case with the 15-character Id '{value}', which the Ids of several records equal ignoring "
                + "case (the case of an Id's letters is part of it, and Salesforce matches an Id with its case): compare with == (Salesforce "
                + "matches a 15-character Id with its 18-character form, with case), or pass the 18-character Id, whose last three "
                + "characters say which record it is whatever the case.");
        }

        if (value.Length != 18 || !value.All(char.IsAsciiLetterOrDigit))
        {
            return null;
        }

        var characters = value.ToUpperInvariant().ToCharArray();
        for (var block = 0; block < 3; block++)
        {
            var bits = SuffixCharacters.IndexOf(characters[15 + block], StringComparison.Ordinal);
            if (bits < 0)
            {
                return null;
            }

            for (var bit = 0; bit < 5; bit++)
            {
                var i = block * 5 + bit;
                var upper = (bits & (1 << bit)) != 0;
                if (upper && !char.IsAsciiLetter(characters[i]))
                {
                    return null;
                }

                characters[i] = upper ? characters[i] : char.ToLowerInvariant(characters[i]);
            }
        }

        return new string(characters);
    }

    public static readonly MethodInfo ExactIdMethod = typeof(SalesforceClientText).GetMethod(nameof(ExactId))!;
    public static readonly MethodInfo MatchesExactIdMethod = typeof(SalesforceClientText).GetMethod(nameof(MatchesExactId))!;

    /// <summary>
    /// The value, when a record's Id can equal it ordinally (<c>a.Id.Equals(value, StringComparison.Ordinal)</c>): the
    /// records' Ids Salesforce returns have 18 characters, the last three encoding the case of the others, so only such a
    /// value can; null for any other (a 15-character Id, which <c>==</c> matches as Salesforce does, isn't equal to the
    /// 18-character Id ordinally) or a null.
    /// </summary>
    public static string? ExactId(string? value) => value is { Length: 18 } && ShortId(value) != null ? value : null;

    /// <summary>Whether a record's Id can equal <paramref name="value"/> ordinally (<see cref="ExactId"/>); a null too.</summary>
    public static bool MatchesExactId(string? value) => value == null || ExactId(value) != null;

    /// <summary>Whether a record's Id can equal <paramref name="value"/> ignoring case (<see cref="IdIgnoringCase"/>); a null too.</summary>
    public static bool MatchesIdIgnoringCase(string? value, string field) => value == null || IdIgnoringCase(value, field) != null;

    /// <summary>
    /// SOQL's <c>value LIKE pattern</c> for <c>StartsWith</c>, <c>EndsWith</c> and <c>Contains</c> (the pattern's text
    /// escaped): false for a null value or pattern (a field's).
    /// </summary>
    public static bool IsLike(string? value, string? pattern, SoqlLikeKind kind)
        => value != null && pattern != null && kind switch
        {
            SoqlLikeKind.StartsWith => SalesforceCaseMapping.StartsWith(value, pattern),
            SoqlLikeKind.EndsWith => SalesforceCaseMapping.EndsWith(value, pattern),
            SoqlLikeKind.Contains => SalesforceCaseMapping.Contains(value, pattern),
            _ => throw new InvalidOperationException($"The LIKE pattern of {kind} isn't evaluated on the client.")
        };

    /// <summary>
    /// <see cref="IsLike"/> of a variable's or a constant's pattern, which fails for a null pattern, as the query sends
    /// it (<c>SalesforceQuerySqlGenerator</c>).
    /// </summary>
    public static bool IsLikeOfValue(string? value, string? pattern, SoqlLikeKind kind, string field)
        => IsLike(value, pattern ?? throw NullPattern(kind, field), kind);

    /// <summary>
    /// <see cref="IsLike"/> with a pattern already uppercased (<see cref="SalesforceCaseMapping.ToUpper"/>), resolved once
    /// for many values.
    /// </summary>
    public static bool IsLikeOfUppercased(string? value, string uppercasedPattern, SoqlLikeKind kind)
        => value != null && kind switch
        {
            SoqlLikeKind.StartsWith => SalesforceCaseMapping.ToUpper(value).StartsWith(uppercasedPattern, StringComparison.Ordinal),
            SoqlLikeKind.EndsWith => SalesforceCaseMapping.ToUpper(value).EndsWith(uppercasedPattern, StringComparison.Ordinal),
            SoqlLikeKind.Contains => SalesforceCaseMapping.ToUpper(value).Contains(uppercasedPattern, StringComparison.Ordinal),
            _ => throw new InvalidOperationException($"The LIKE pattern of {kind} isn't evaluated on the client.")
        };

    /// <summary>
    /// SOQL's <c>text LIKE 'pattern'</c> of a written pattern (<c>EF.Functions.Like</c>), for the in-memory org: the
    /// uppercased text (<see cref="SalesforceCaseMapping.ToUpper"/>) matches the uppercased pattern, where <c>%</c> is any
    /// characters and <c>_</c> one character of the uppercased text (checked in an org: <c>'STRA__E'</c> matches
    /// <c>Straße</c>), a code point (<see cref="LikeCharacter"/>); <c>\%</c>, <c>\_</c> and <c>\\</c> are the characters
    /// themselves, as the generated SOQL reads them, and any other backslash is a backslash.
    /// </summary>
    public static bool MatchesLikePattern(string text, string pattern)
        => Regex.IsMatch(
            SalesforceCaseMapping.ToUpper(text),
            "^" + string.Concat(LikeTokens().Matches(SalesforceCaseMapping.ToUpper(pattern)).Select(m => m.Value switch
            {
                "%" => LikeCharacter + "*",
                "_" => LikeCharacter,
                @"\%" or @"\_" or @"\\" => Regex.Escape(m.Value[1..]),
                _ => Regex.Escape(m.Value)
            })) + "$",
            RegexOptions.CultureInvariant);

    /// <summary>
    /// A regular expression of one code point, as <c>LIKE</c>'s <c>_</c> matches it (checked in an org: <c>'_'</c> matches
    /// <c>𐐨</c>, two UTF-16 units, and <c>'__'</c> doesn't): a surrogate pair, or one other character (a lone surrogate too).
    /// </summary>
    public const string LikeCharacter =
        @"(?:[\uD800-\uDBFF][\uDC00-\uDFFF]|[^\uD800-\uDFFF]|[\uD800-\uDBFF](?![\uDC00-\uDFFF])|(?<![\uD800-\uDBFF])[\uDC00-\uDFFF])";

    [GeneratedRegex(@"\\[%_\\]|%|_|\\|[^%_\\]+")]
    private static partial Regex LikeTokens();

    /// <summary>The error of a <c>LIKE</c> with a null pattern, as the query's.</summary>
    public static InvalidOperationException NullPattern(SoqlLikeKind kind, string field)
        => new($"The value passed to string.{kind}() for field '{field}' must not be null.");
}
