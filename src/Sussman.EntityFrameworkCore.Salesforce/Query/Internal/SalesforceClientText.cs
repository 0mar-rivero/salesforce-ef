using System.Reflection;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Sussman.EntityFrameworkCore.Salesforce.Infrastructure.Internal;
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
    public static readonly MethodInfo IsLikeOfValueMethod = typeof(SalesforceClientText).GetMethod(nameof(IsLikeOfValue))!;
    public static readonly MethodInfo CheckComparisonMethod = typeof(SalesforceClientText).GetMethod(nameof(CheckComparison))!;

    /// <summary>
    /// Fails a query compiled with a <c>CompareTextOnClient</c> setting other than its context's: a compiled query
    /// (<c>EF.CompileQuery</c>, compiled once per model) run by contexts with and without it.
    /// </summary>
    public static void CheckComparison(QueryContext queryContext, StringComparison? compiledWith)
    {
        var current = SalesforceOptionsExtension.ClientTextComparisonOf(queryContext.Context.GetService<IDbContextOptions>());
        if (current != compiledWith)
        {
            throw new InvalidOperationException(
                $"This query was compiled for a context {(compiledWith == null ? "without" : "with")} CompareTextOnClient(), and runs on one "
                + $"{(current == null ? "without" : "with")} it: a compiled query (EF.CompileQuery) is compiled once, for the first "
                + "context that runs it. Compile it once for each setting (a compiled query each).");
        }
    }

    /// <summary>SOQL's <c>a = b</c> of text: null-safe.</summary>
    public static bool AreEqual(string? a, string? b, StringComparison comparison)
        => a == null || b == null ? a == null && b == null : string.Equals(a, b, comparison);

    /// <summary>
    /// SOQL's <c>a = b</c> of Ids: an 18-character Id is its 15-character form followed by three characters encoding the
    /// case of its letters, and Salesforce matches either form (checked in an org: an 18-character Id matches its first 15
    /// characters, and not its 18 characters in lowercase, whose suffix doesn't encode them). So two Ids are compared as
    /// the 15-character Ids they are, ordinally; values that aren't Ids (15 letters and digits, or 18 with a valid suffix:
    /// a text field named like a reference field) are compared as text, and an Id
    /// with a value that isn't one differs from it.
    /// </summary>
    public static bool AreSameId(string? a, string? b, StringComparison comparison)
        => a == null || b == null
            ? a == null && b == null
            : (ShortId(a), ShortId(b)) switch
            {
                ({ } first, { } second) => string.Equals(first, second, StringComparison.Ordinal),
                (null, null) => string.Equals(a, b, comparison),
                // An Id and something else (an 18-character Id in lowercase, whose suffix doesn't encode the case).
                _ => false
            };

    private const string SuffixCharacters = "ABCDEFGHIJKLMNOPQRSTUVWXYZ012345";

    // The 15-character Id: the Id itself, or an 18-character one's first 15 characters with the case its suffix encodes
    // (a bit per character, five to each suffix character); null for anything else (not an Id).
    private static string? ShortId(string id)
    {
        if (id.Length is not (15 or 18) || !id.All(char.IsAsciiLetterOrDigit))
        {
            return null;
        }

        if (id.Length == 15)
        {
            return id;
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
    /// escaped): false for a null value or pattern (a field's).
    /// </summary>
    public static bool IsLike(string? value, string? pattern, SoqlLikeKind kind, StringComparison comparison)
        => value != null && pattern != null && kind switch
        {
            SoqlLikeKind.StartsWith => value.StartsWith(pattern, comparison),
            SoqlLikeKind.EndsWith => value.EndsWith(pattern, comparison),
            SoqlLikeKind.Contains => value.Contains(pattern, comparison),
            _ => throw new InvalidOperationException($"The LIKE pattern of {kind} isn't evaluated on the client.")
        };

    /// <summary>
    /// <see cref="IsLike"/> of a variable's or a constant's pattern, which fails for a null pattern, as the query sends
    /// it (<c>SalesforceQuerySqlGenerator</c>).
    /// </summary>
    public static bool IsLikeOfValue(string? value, string? pattern, SoqlLikeKind kind, StringComparison comparison, string field)
        => IsLike(value, pattern ?? throw NullPattern(kind, field), kind, comparison);

    /// <summary>The error of a <c>LIKE</c> with a null pattern, as the query's.</summary>
    public static InvalidOperationException NullPattern(SoqlLikeKind kind, string field)
        => new($"The value passed to string.{kind}() for field '{field}' must not be null.");
}
