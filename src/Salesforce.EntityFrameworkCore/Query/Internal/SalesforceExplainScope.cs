namespace Salesforce.EntityFrameworkCore.Query.Internal;

/// <summary>
/// While active (<c>context.Database.ExplainAsync</c>), queries aren't sent: the SOQL they would send (values included)
/// is recorded, and they read no rows.
/// </summary>
internal static class SalesforceExplainScope
{
    private static readonly AsyncLocal<List<string>?> Statements = new();

    /// <summary>The statements recorded in the current scope, or null outside one.</summary>
    public static List<string>? Current => Statements.Value;

    public static IDisposable Begin(out List<string> statements)
    {
        var previous = Statements.Value;
        Statements.Value = statements = [];
        return new Restore(previous);
    }

    private sealed class Restore(List<string>? previous) : IDisposable
    {
        public void Dispose() => Statements.Value = previous;
    }
}
