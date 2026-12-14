namespace Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

/// <summary>
/// While active (<c>context.Database.ExplainAsync</c>), queries aren't sent: the SOQL they would send (values included)
/// is recorded, and they read no rows.
/// </summary>
internal static class SalesforceExplainScope
{
    private static readonly AsyncLocal<List<Statement>?> Statements = new();

    /// <summary>The statements recorded in the current scope, or null outside one.</summary>
    public static List<Statement>? Current => Statements.Value;

    public static IDisposable Begin(out List<Statement> statements)
    {
        var previous = Statements.Value;
        Statements.Value = statements = [];
        return new Restore(previous);
    }

    /// <summary>
    /// Records a query's SOQL in the current scope, with the context and client it would run through. Salesforce
    /// explains <c>query</c> requests only, not <c>queryAll</c> (deleted records) or searches.
    /// </summary>
    public static void Record(string soql, bool includeDeleted, Microsoft.EntityFrameworkCore.DbContext context, Sussman.Salesforce.Rest.ISalesforceClient client)
    {
        if (includeDeleted)
        {
            throw new NotSupportedException(
                "Salesforce explains only queries without deleted records: queryAll (IncludeDeleted()) has no query plan. Explain the query without IncludeDeleted().");
        }

        Current!.Add(new Statement(soql, context, client));
    }

    internal sealed record Statement(string Soql, Microsoft.EntityFrameworkCore.DbContext Context, Sussman.Salesforce.Rest.ISalesforceClient Client);

    private sealed class Restore(List<Statement>? previous) : IDisposable
    {
        public void Dispose() => Statements.Value = previous;
    }
}
