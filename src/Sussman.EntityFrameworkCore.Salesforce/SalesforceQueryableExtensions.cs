using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore;
using Sussman.EntityFrameworkCore.Salesforce.Query.Expressions.Internal;
using Sussman.EntityFrameworkCore.Salesforce;
using System.Linq.Expressions;
using System.Text.RegularExpressions;

namespace Microsoft.EntityFrameworkCore;

/// <summary>Salesforce-specific query operators.</summary>
public static class SalesforceQueryableExtensions
{
    /// <summary>Query tag that makes the provider execute the query through <c>queryAll</c>.</summary>
    internal const string IncludeDeletedTag = "Salesforce:queryAll";

    /// <summary>
    /// Also returns deleted (Recycle Bin) and archived records, by executing the query through the <c>queryAll</c>
    /// resource. Map the <c>IsDeleted</c> field to tell them apart.
    /// </summary>
    public static IQueryable<T> IncludeDeleted<T>(this IQueryable<T> source)
        => source.TagWith(IncludeDeletedTag);

    /// <summary>Query tag that makes <c>ExecuteUpdate</c>/<c>ExecuteDelete</c> use the Bulk API.</summary>
    internal const string BulkApiTag = "Salesforce:BulkApi";

    /// <summary>
    /// Runs the <c>ExecuteUpdate</c>/<c>ExecuteDelete</c> that follows as a Bulk API 2.0 job, whatever the number of
    /// records (see <c>UseBulkApi</c> to do it above a number of records): e.g.
    /// <c>context.Contacts.Where(c =&gt; c.Status == "Old").WithBulkApi().ExecuteDeleteAsync()</c>.
    /// </summary>
    public static IQueryable<T> WithBulkApi<T>(this IQueryable<T> source)
        => source.TagWith(BulkApiTag);

    /// <summary>Query tag that makes the provider add <c>WITH USER_MODE</c> to the query.</summary>
    internal const string UserModeTag = "Salesforce:USER_MODE";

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
