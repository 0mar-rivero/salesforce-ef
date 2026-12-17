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
    /// SOQL's <c>a = b</c> of Ids: an 18-character Id is its 15-character form with a suffix encoding the case of its
    /// letters, and Salesforce matches either form, with case (checked in an org: an 18-character Id matches its first 15
    /// characters, not its 18 characters in lowercase), so Ids are compared by their first 15 characters, ordinally.
    /// </summary>
    public static bool AreSameId(string? a, string? b)
        => a == null || b == null
            ? a == null && b == null
            : a.Length is 15 or 18 && b.Length is 15 or 18
                ? string.CompareOrdinal(a, 0, b, 0, 15) == 0
                : string.Equals(a, b, StringComparison.Ordinal);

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
