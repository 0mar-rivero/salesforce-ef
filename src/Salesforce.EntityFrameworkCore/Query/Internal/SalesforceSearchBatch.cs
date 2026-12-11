using Salesforce.Bulk;
using Salesforce.Rest;

namespace Salesforce.EntityFrameworkCore.Query.Internal;

/// <summary>
/// Runs several <c>Search</c> queries as one SOSL request (<c>context.SearchAsync(...)</c>): each query first runs in
/// capture mode, which records its SOSL instead of sending anything, then in replay mode, which hands it its part of
/// the combined result. Scoped to the context.
/// </summary>
public sealed class SalesforceSearchBatch
{
    private static readonly SalesforceQueryResult Empty = new(0, true, null, []);

    private List<(SoqlBatch Batch, IReadOnlyDictionary<string, object?> Parameters)>? _captured;
    private SalesforceQueryResult? _replay;

    /// <summary>
    /// Captures or replays a batch of a running query; false when no search over several objects is in progress.
    /// While capturing, nothing reaches Salesforce, whatever the query is.
    /// </summary>
    internal bool TryIntercept(SoqlBatch batch, IReadOnlyDictionary<string, object?> parameters, out SalesforceQueryResult result)
    {
        if (_captured != null)
        {
            _captured.Add((batch, parameters));
            result = Empty;
            return true;
        }

        if (_replay != null && batch.Query.IsSearch)
        {
            result = _replay;
            return true;
        }

        result = null!;
        return false;
    }

    internal void BeginCapture()
    {
        if (_captured != null || _replay != null)
        {
            throw new InvalidOperationException("A search over several objects is already running on this context.");
        }

        _captured = [];
    }

    internal IReadOnlyList<(SoqlBatch Batch, IReadOnlyDictionary<string, object?> Parameters)> EndCapture()
    {
        var captured = _captured ?? [];
        _captured = null;
        return captured;
    }

    /// <summary>The next query's search returns <paramref name="result"/>.</summary>
    internal void BeginReplay(SalesforceQueryResult result) => _replay = result;

    internal void EndReplay() => _replay = null;
}
