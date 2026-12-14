using System.Text.RegularExpressions;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Salesforce.EntityFrameworkCore.Query.Expressions;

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

    /// <summary>Query tag that makes <c>ExecuteUpdate</c>/<c>ExecuteDelete</c> use the Bulk API.</summary>
    public const string BulkApiTag = "Salesforce:BulkApi";

    /// <summary>
    /// Runs the <c>ExecuteUpdate</c>/<c>ExecuteDelete</c> that follows as a Bulk API 2.0 job, whatever the number of
    /// records (see <c>UseBulkApi</c> to do it above a number of records): e.g.
    /// <c>context.Contacts.Where(c =&gt; c.Status == "Old").WithBulkApi().ExecuteDeleteAsync()</c>.
    /// </summary>
    public static IQueryable<T> WithBulkApi<T>(this IQueryable<T> source)
        => source.TagWith(BulkApiTag);

    /// <summary>Query tag that makes the provider add <c>WITH USER_MODE</c> to the query.</summary>
    public const string UserModeTag = "Salesforce:USER_MODE";

    /// <summary>
    /// Adds <c>WITH USER_MODE</c>: Salesforce explicitly checks the running user's object and field permissions and sharing
    /// for the query, and fails it (reporting every inaccessible field) if it reads something the user can't access.
    /// REST API queries already run with the API user's access; this makes the check explicit and strict, as in Apex
    /// user mode.
    /// </summary>
    /// <remarks>
    /// The "running user" is the one the access token belongs to: with the client credentials flow, the connected app's
    /// run-as user; with the JWT bearer flow, the user named in the assertion. (<c>WITH SECURITY_ENFORCED</c>, the older
    /// form, is rejected by recent API versions.)
    /// </remarks>
    public static IQueryable<T> WithUserMode<T>(this IQueryable<T> source)
        => source.TagWith(UserModeTag);

    /// <summary>
    /// Runs a hand-written SOQL query and materializes its rows as <typeparamref name="TEntity"/>, e.g.
    /// <c>context.Accounts.FromSoql($"SELECT Id, Name FROM Account WHERE Name = {name} FOR VIEW")</c>.
    /// Interpolated values are sent as escaped SOQL literals, so user input can't change the query.
    /// </summary>
    /// <remarks>
    /// The query must select every field the entity maps (or the query fails with the missing field's name), and can't
    /// be composed with further LINQ operators other than <c>First</c>/<c>Single</c>, <c>AsNoTracking</c> or
    /// <c>AsEnumerable</c>. Results are tracked like any other query.
    /// </remarks>
    public static IQueryable<TEntity> FromSoql<TEntity>(this DbSet<TEntity> source, FormattableString soql)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(soql);
        return CreateFromSoql(source, soql.Format, soql.GetArguments());
    }

    /// <summary>
    /// Runs SOQL text as-is. Prefer <see cref="FromSoql{TEntity}"/> with interpolated values: never build
    /// <paramref name="soql"/> from user input.
    /// </summary>
    public static IQueryable<TEntity> FromSoqlRaw<TEntity>(this DbSet<TEntity> source, string soql)
        where TEntity : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(soql);
        return CreateFromSoql(source, soql, []);
    }

    /// <summary>
    /// Searches the object's records with SOSL, e.g. <c>context.Accounts.Search("acme*")</c> runs
    /// <c>FIND {acme*} IN ALL FIELDS RETURNING Account(...)</c>. Compose <c>Where</c>, <c>OrderBy</c>, <c>Take</c>,
    /// <c>Skip</c> and <c>Select</c> onto it; they go into the <c>RETURNING</c> clause.
    /// </summary>
    /// <param name="terms">
    /// A SOSL search expression: words, <c>*</c> and <c>?</c> wildcards, <c>"quoted phrases"</c>, and <c>AND</c>,
    /// <c>OR</c>, <c>AND NOT</c>. To search for user input as plain text, pass <see cref="SalesforceSearch.Escape"/>(input).
    /// </param>
    /// <param name="scope">The fields searched.</param>
    /// <remarks>
    /// Salesforce's search index updates shortly after records change, so a record just saved may not be found yet. A
    /// search returns at most 2,000 records, can't be counted or grouped, and can't read child relationships.
    /// </remarks>
    public static IQueryable<TEntity> Search<TEntity>(
        this DbSet<TEntity> source, string terms, SalesforceSearchScope scope = SalesforceSearchScope.AllFields)
        where TEntity : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(terms);

        var queryable = (IQueryable)source;
        var root = (EntityQueryRootExpression)queryable.Expression;

        // A member of a constant holder, like a captured variable, so EF Core extracts it as a parameter.
        var termsExpression = Expression.Field(Expression.Constant(new FromSoqlArgument(terms)), nameof(FromSoqlArgument.Value));

        return queryable.Provider.CreateQuery<TEntity>(
            new SoslQueryRootExpression(root.QueryProvider!, root.EntityType, termsExpression, scope));
    }

    private static IQueryable<TEntity> CreateFromSoql<TEntity>(DbSet<TEntity> source, string format, object?[] arguments)
        where TEntity : class
    {
        if (!format.TrimStart().StartsWith("SELECT ", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("FromSoql expects a SOQL query starting with SELECT.", nameof(format));
        }

        var queryable = (IQueryable)source;
        var root = (EntityQueryRootExpression)queryable.Expression;

        // Each argument is a member of a constant holder, like a captured variable, so EF Core extracts it as a parameter.
        var argumentExpressions = arguments
            .Select(value => (Expression)Expression.Field(Expression.Constant(new FromSoqlArgument(value)), nameof(FromSoqlArgument.Value)))
            .ToList();

        return queryable.Provider.CreateQuery<TEntity>(
            new FromSoqlQueryRootExpression(root.QueryProvider!, root.EntityType, format, argumentExpressions));
    }
}

/// <summary>The fields a SOSL search (<c>Search</c>) looks in: its <c>IN ... FIELDS</c> clause.</summary>
public enum SalesforceSearchScope
{
    /// <summary>All searchable fields (<c>IN ALL FIELDS</c>).</summary>
    AllFields,

    /// <summary>Name fields (<c>IN NAME FIELDS</c>).</summary>
    NameFields,

    /// <summary>Email fields (<c>IN EMAIL FIELDS</c>).</summary>
    EmailFields,

    /// <summary>Phone fields (<c>IN PHONE FIELDS</c>).</summary>
    PhoneFields,

    /// <summary>The fields Salesforce's global search uses (<c>IN SIDEBAR FIELDS</c>).</summary>
    SidebarFields
}

/// <summary>Helpers for SOSL searches.</summary>
public static class SalesforceSearch
{
    private const string ReservedCharacters = "?&|!{}[]()^~*:\\\"'+-";

    /// <summary>
    /// Escapes SOSL's reserved characters (<c>? &amp; | ! { } [ ] ( ) ^ ~ * : \ " ' + -</c>), so that text, such as
    /// user input, is searched for as written instead of as wildcards and operators.
    /// </summary>
    public static string Escape(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var builder = new System.Text.StringBuilder(text.Length + 8);
        foreach (var c in text)
        {
            if (ReservedCharacters.Contains(c))
            {
                builder.Append('\\');
            }

            builder.Append(c);
        }

        return builder.ToString();
    }
}

/// <summary>
/// SOQL functions for use in LINQ queries through <c>EF.Functions</c>.
/// </summary>
public static partial class SalesforceDbFunctionsExtensions
{
    /// <summary>
    /// In a <c>Search()</c> query's <c>Select</c>, a field's value as HTML with the search terms marked:
    /// <c>Select(a =&gt; EF.Functions.Highlight(a.Name))</c> reads <c>"&lt;mark&gt;Acme&lt;/mark&gt; R&amp;amp;D"</c>
    /// (SOSL's <c>WITH HIGHLIGHT</c>). The text is HTML-encoded, as Salesforce returns it, also for values without a
    /// highlight; Salesforce highlights name fields (<c>Name</c>). Filter and order by the field itself.
    /// </summary>
    public static string? Highlight(this DbFunctions _, string? value)
        => throw new InvalidOperationException(
            $"{nameof(Highlight)} can only be used in a Search() query translated by the Salesforce provider.");

    /// <summary>
    /// The distance from a geolocation (a <see cref="SalesforceGeolocation"/> property, or an address) to a point:
    /// <c>DISTANCE(Location__c, GEOLOCATION(latitude, longitude), 'km')</c>. Use it in <c>Select</c>, in <c>OrderBy</c>,
    /// and in <c>Where</c> with <c>&lt;</c> or <c>&gt;</c> (the only comparisons SOQL allows), e.g.
    /// <c>Where(s =&gt; EF.Functions.Distance(s.Location, lat, lon, SalesforceDistanceUnit.Kilometers) &lt; 20)</c>.
    /// Null for a blank location.
    /// </summary>
    public static double? Distance<TLocation>(this DbFunctions _, TLocation location, double latitude, double longitude, SalesforceDistanceUnit unit)
        => throw new InvalidOperationException(
            $"{nameof(Distance)} can only be used in a LINQ query translated by the Salesforce provider.");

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

    /// <summary>
    /// In a projection, converts a currency field to the user's currency: <c>convertCurrency(Amount)</c>. In
    /// multi-currency orgs, currency fields are otherwise in each record's <c>CurrencyIsoCode</c>.
    /// </summary>
    /// <remarks>Only valid in <c>Select</c>; SOQL doesn't allow <c>convertCurrency()</c> in filters.</remarks>
    public static decimal? ConvertCurrency(this DbFunctions _, decimal? value)
        => throw new InvalidOperationException(
            $"{nameof(ConvertCurrency)} can only be used in a LINQ query translated by the Salesforce provider.");

    /// <inheritdoc cref="ConvertCurrency(DbFunctions, decimal?)" />
    public static decimal ConvertCurrency(this DbFunctions _, decimal value)
        => throw new InvalidOperationException(
            $"{nameof(ConvertCurrency)} can only be used in a LINQ query translated by the Salesforce provider.");

    /// <summary>
    /// A picklist field's label in the running user's language instead of its API value: <c>toLabel(Industry)</c>, e.g.
    /// <c>Select(a =&gt; EF.Functions.ToLabel(a.Industry))</c>, or in a filter,
    /// <c>Where(a =&gt; EF.Functions.ToLabel(a.Industry) == "Énergie")</c>. Also for a record type's or a parent's field.
    /// </summary>
    /// <remarks>Only valid in <c>Select</c> and <c>Where</c>; SOQL doesn't sort by labels.</remarks>
    public static string? ToLabel<TValue>(this DbFunctions _, TValue value)
        => throw new InvalidOperationException(
            $"{nameof(ToLabel)} can only be used in a LINQ query translated by the Salesforce provider.");

    /// <summary>
    /// Groups with subtotals: <c>GROUP BY ROLLUP(Industry, Type)</c> returns a row per industry and type, a subtotal per
    /// industry, and a grand total, e.g. <c>GroupBy(a =&gt; EF.Functions.Rollup(new { a.Industry, a.Type }))</c>. In the
    /// subtotal rows, the fields rolled up read as null; tell them from null values with <see cref="Grouping{TValue}"/>.
    /// </summary>
    /// <remarks>Only as the whole key of <c>GroupBy</c>, of at most 3 fields (a SOQL limit).</remarks>
    public static TKey Rollup<TKey>(this DbFunctions _, TKey key)
        => throw new InvalidOperationException($"{nameof(Rollup)} can only be used in a LINQ query translated by the Salesforce provider.");

    /// <summary>
    /// Groups with subtotals for every combination of the key's fields: <c>GROUP BY CUBE(Industry, Type)</c> adds to
    /// <see cref="Rollup{TKey}"/>'s rows a subtotal per type, e.g.
    /// <c>GroupBy(a =&gt; EF.Functions.Cube(new { a.Industry, a.Type }))</c>.
    /// </summary>
    /// <remarks>Only as the whole key of <c>GroupBy</c>, of at most 3 fields (a SOQL limit).</remarks>
    public static TKey Cube<TKey>(this DbFunctions _, TKey key)
        => throw new InvalidOperationException($"{nameof(Cube)} can only be used in a LINQ query translated by the Salesforce provider.");

    /// <summary>
    /// In a grouped <c>Select</c>, whether a row is a subtotal over the key field (<c>GROUPING(Industry)</c>), rather than
    /// a group whose value is null, e.g. <c>Select(g =&gt; new { g.Key.Industry, IsSubtotal = EF.Functions.Grouping(g.Key.Industry), Count = g.Count() })</c>.
    /// </summary>
    /// <remarks>Only valid in <c>Select</c>, of a field (or parent's field) of the key, not of a date function.</remarks>
    public static bool Grouping<TValue>(this DbFunctions _, TValue keyField)
        => throw new InvalidOperationException($"{nameof(Grouping)} can only be used in a LINQ query translated by the Salesforce provider.");

    /// <summary>
    /// A number, currency, date or time field formatted for the running user's locale, as text: <c>FORMAT(AnnualRevenue)</c>
    /// reads as <c>"$1,234,568"</c>, <c>FORMAT(CreatedDate)</c> as <c>"12/13/2026, 6:51 PM"</c> (in the user's time zone).
    /// </summary>
    /// <remarks>Only valid in <c>Select</c>.</remarks>
    public static string? Format<TValue>(this DbFunctions _, TValue value)
        => throw new InvalidOperationException(
            $"{nameof(Format)} can only be used in a LINQ query translated by the Salesforce provider.");

    /// <summary>
    /// Inside a date part (<c>.Year</c>, <c>.Hour</c>, <c>.Date</c>, ...), evaluates a datetime field in the user's time
    /// zone instead of UTC: <c>EF.Functions.ConvertTimezone(o.CreatedDate).Hour</c> is
    /// <c>HOUR_IN_DAY(convertTimezone(CreatedDate))</c>.
    /// </summary>
    public static DateTime ConvertTimezone(this DbFunctions _, DateTime value)
        => throw new InvalidOperationException(
            $"{nameof(ConvertTimezone)} can only be used in a LINQ query translated by the Salesforce provider.");

    /// <inheritdoc cref="ConvertTimezone(DbFunctions, DateTime)" />
    public static DateTimeOffset ConvertTimezone(this DbFunctions _, DateTimeOffset value)
        => throw new InvalidOperationException(
            $"{nameof(ConvertTimezone)} can only be used in a LINQ query translated by the Salesforce provider.");

    /// <summary>
    /// An amount in a given currency for filters on currency fields in multi-currency orgs: SOQL's <c>USD5000</c>.
    /// Salesforce converts it to each record's currency before comparing, so
    /// <c>Where(o =&gt; o.Amount &gt; EF.Functions.Currency("USD", 5000))</c> finds opportunities worth more than 5,000
    /// US dollars whatever their own currency.
    /// </summary>
    /// <param name="isoCode">A three-letter ISO currency code enabled in the org, e.g. <c>USD</c> or <c>EUR</c>.</param>
    /// <param name="amount">The amount in that currency.</param>
    /// <remarks>Only valid in filters inside a query.</remarks>
    public static decimal Currency(this DbFunctions _, string isoCode, decimal amount)
        => throw new InvalidOperationException(
            $"{nameof(Currency)} can only be used in a LINQ query translated by the Salesforce provider.");

    /// <summary>Whether <paramref name="isoCode"/> has the form of an ISO 4217 currency code (three capital letters).</summary>
    public static bool IsValidCurrencyCode(string? isoCode)
        => isoCode is { Length: 3 } && isoCode.All(char.IsAsciiLetterUpper);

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
