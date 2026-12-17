using System.Reflection;
using Sussman.EntityFrameworkCore.Salesforce.Query.Expressions;

namespace Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

/// <summary>
/// Text compared on the client as SOQL compares it, with the comparison <c>CompareTextOnClient</c> configures (Salesforce's
/// own, case-insensitive and by the org's collation, is approximated): <c>=</c> is two-valued (a null equals only a null),
/// and <c>LIKE</c> is false for a null.
/// </summary>
public static class SalesforceClientText
{
    public static readonly MethodInfo AreEqualMethod = typeof(SalesforceClientText).GetMethod(nameof(AreEqual))!;
    public static readonly MethodInfo AreSameIdMethod = typeof(SalesforceClientText).GetMethod(nameof(AreSameId))!;
    public static readonly MethodInfo IsLikeMethod = typeof(SalesforceClientText).GetMethod(nameof(IsLike))!;

    /// <summary>SOQL's <c>a = b</c> of text: null-safe.</summary>
    public static bool AreEqual(string? a, string? b, StringComparison comparison)
        => a == null || b == null ? a == null && b == null : string.Equals(a, b, comparison);

    /// <summary>
    /// SOQL's <c>a = b</c> of Ids: an 18-character Id is its 15-character form followed by three characters encoding the
    /// case of its letters, and Salesforce matches either form (checked in an org: an 18-character Id matches its first 15
    /// characters, and not its 18 characters in lowercase, whose suffix doesn't encode them). So an 18-character Id is
    /// compared as the 15-character Id its suffix gives, ordinally.
    /// </summary>
    public static bool AreSameId(string? a, string? b)
        => a == null || b == null
            ? a == null && b == null
            : ShortId(a) is { } first && ShortId(b) is { } second
                ? string.Equals(first, second, StringComparison.Ordinal)
                : string.Equals(a, b, StringComparison.Ordinal);

    private const string SuffixCharacters = "ABCDEFGHIJKLMNOPQRSTUVWXYZ012345";

    // The 15-character Id: the Id itself, or an 18-character one's first 15 characters with the case its suffix encodes
    // (a bit per character, five to each suffix character); null for anything else.
    private static string? ShortId(string id)
    {
        if (id.Length == 15)
        {
            return id;
        }

        if (id.Length != 18)
        {
            return null;
        }

        var characters = id[..15].ToCharArray();
        for (var block = 0; block < 3; block++)
        {
            var bits = SuffixCharacters.IndexOf(id[15 + block], StringComparison.Ordinal);
            if (bits < 0)
            {
                return null;
            }

            for (var bit = 0; bit < 5; bit++)
            {
                var i = block * 5 + bit;
                characters[i] = (bits & (1 << bit)) != 0 ? char.ToUpperInvariant(characters[i]) : char.ToLowerInvariant(characters[i]);
            }
        }

        return new string(characters);
    }

    /// <summary>
    /// SOQL's <c>value LIKE pattern</c> for <c>StartsWith</c>, <c>EndsWith</c> and <c>Contains</c> (the pattern's text
    /// escaped): false for a null value or pattern.
    /// </summary>
    public static bool IsLike(string? value, string? pattern, SoqlLikeKind kind, StringComparison comparison)
        => value != null && pattern != null && kind switch
        {
            SoqlLikeKind.StartsWith => value.StartsWith(pattern, comparison),
            SoqlLikeKind.EndsWith => value.EndsWith(pattern, comparison),
            SoqlLikeKind.Contains => value.Contains(pattern, comparison),
            _ => throw new InvalidOperationException($"The LIKE pattern of {kind} isn't evaluated on the client.")
        };
}
