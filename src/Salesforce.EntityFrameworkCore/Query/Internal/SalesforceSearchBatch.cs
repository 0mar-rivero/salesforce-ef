using Salesforce.Client;

namespace Salesforce.EntityFrameworkCore.Query.Internal;

/// <summary>
/// Runs several <c>Search</c> queries as one SOSL request (<c>context.SearchAsync(...)</c>): each query first runs in
/// capture mode, which records its SOSL instead of sending it, then in replay mode, which hands it its part of the
/// combined result. Scoped to the context.
/// </summary>
public sealed class SalesforceSearchBatch
{
    private static readonly SalesforceQueryResult Empty = new(0, true, null, []);

    private List<(string Text, string Find, string Returning, string ObjectName)>? _captured;
    private Dictionary<string, SalesforceQueryResult>? _results;

    /// <summary>Captures or replays a search batch of a running query; false when no batch search is in progress.</summary>
    internal bool TryIntercept(SoqlBatch batch, IReadOnlyDictionary<string, object?> parameterValues, out SalesforceQueryResult result)
    {
        if (!batch.Query.IsSearch)
        {
            result = null!;
            return false;
        }

        if (_captured != null)
        {
            var (find, returning) = new SalesforceQuerySqlGenerator().GenerateSearchParts(batch.Query, parameterValues);
            _captured.Add((batch.Text, find, returning, batch.Query.ObjectName));
            result = Empty;
            return true;
        }

        if (_results != null)
        {
            result = _results.GetValueOrDefault(batch.Text, Empty);
            return true;
        }

        result = null!;
        return false;
    }

    internal void BeginCapture()
    {
        if (_captured != null || _results != null)
        {
            throw new InvalidOperationException("A search over several objects is already running on this context.");
        }

        _captured = [];
    }

    internal IReadOnlyList<(string Text, string Find, string Returning, string ObjectName)> EndCapture()
    {
        var captured = _captured ?? [];
        _captured = null;
        return captured;
    }

    internal void BeginReplay(Dictionary<string, SalesforceQueryResult> results) => _results = results;

    internal void EndReplay() => _results = null;
}
