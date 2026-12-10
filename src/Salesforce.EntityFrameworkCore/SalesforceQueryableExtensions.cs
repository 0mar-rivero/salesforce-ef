using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;

namespace Salesforce.EntityFrameworkCore;

/// <summary>Salesforce-specific query operators.</summary>
public static class SalesforceQueryableExtensions
{
    /// <summary>Query tag that makes the provider execute the query through <c>queryAll</c>.</summary>
    public const string IncludeDeletedTag = "Salesforce:queryAll";

    /// <summary>
    /// Also returns deleted (Recycle Bin) and archived records, by executing the query through the <c>queryAll</c>
    /// resource. Map the <c>IsDeleted</c> field to tell them apart.
    /// </summary>
    public static IQueryable<T> IncludeDeleted<T>(this IQueryable<T> source)
        => source.TagWith(IncludeDeletedTag);
}

/// <summary>
/// SOQL functions for use in LINQ queries through <c>EF.Functions</c>.
/// </summary>
public static partial class SalesforceDbFunctionsExtensions
{
    /// <summary>
    /// A SOQL date literal such as <c>TODAY</c>, <c>THIS_MONTH</c>, <c>LAST_N_DAYS:30</c> or <c>N_YEARS_AGO:2</c>,
    /// for comparison with a date or datetime field. <c>==</c> matches values within the literal's range, <c>&gt;</c>
    /// values after it and <c>&lt;</c> values before it. For example:
    /// <c>Where(o => o.CloseDate == EF.Functions.DateLiteral("THIS_QUARTER"))</c>.
    /// </summary>
    /// <remarks>Only valid inside a query; SOQL evaluates the literal in the org's time zone and fiscal settings.</remarks>
    public static DateTime DateLiteral(this DbFunctions _, string literal)
        => throw new InvalidOperationException(
            $"{nameof(DateLiteral)} can only be used in a LINQ query translated by the Salesforce provider.");

    /// <summary>Whether <paramref name="literal"/> is a valid SOQL date literal.</summary>
    public static bool IsValidDateLiteral(string? literal)
        => literal != null && DateLiteralPattern().IsMatch(literal);

    [GeneratedRegex(
        "^(YESTERDAY|TODAY|TOMORROW|LAST_WEEK|THIS_WEEK|NEXT_WEEK|LAST_MONTH|THIS_MONTH|NEXT_MONTH|LAST_90_DAYS|NEXT_90_DAYS"
        + "|THIS_QUARTER|LAST_QUARTER|NEXT_QUARTER|THIS_YEAR|LAST_YEAR|NEXT_YEAR"
        + "|THIS_FISCAL_QUARTER|LAST_FISCAL_QUARTER|NEXT_FISCAL_QUARTER|THIS_FISCAL_YEAR|LAST_FISCAL_YEAR|NEXT_FISCAL_YEAR"
        + "|(LAST|NEXT)_N_(DAYS|WEEKS|MONTHS|QUARTERS|YEARS|FISCAL_QUARTERS|FISCAL_YEARS):\\d+"
        + "|N_(DAYS|WEEKS|MONTHS|QUARTERS|YEARS|FISCAL_QUARTERS|FISCAL_YEARS)_AGO:\\d+)$")]
    private static partial Regex DateLiteralPattern();
}
