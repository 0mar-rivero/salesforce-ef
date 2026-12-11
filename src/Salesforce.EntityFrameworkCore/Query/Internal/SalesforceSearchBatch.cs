using Salesforce.Bulk;
using Salesforce.Rest;

namespace Salesforce.EntityFrameworkCore.Query.Internal;

/// <summary>
/// Runs several queries with one request: <c>Search</c> queries as one SOSL request (<c>context.SearchAsync(...)</c>),
/// or any queries as one Composite request (<c>context.QueryBatchAsync(...)</c>). Each query first runs in capture mode,
/// which records its SOQL/SOSL instead of sending anything, then in replay mode, which hands it its part of the
/// combined result. Scoped to the context.
/// </summary>
public sealed class SalesforceSearchBatch
{
    private static readonly SalesforceQueryResult Empty = new(0, true, null, []);

    private List<(SoqlBatch Batch, IReadOnlyDictionary<string, object?> Parameters)>? _captured;
    private SalesforceQueryResult? _replay;
    private Dictionary<string, Queue<SalesforceQueryResult>>? _queryReplay;

    /// <summary>Whether queries are being captured: nothing may reach Salesforce.</summary>
    internal bool IsCapturing => _captured != null;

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

        // A captured batch gets its result; others (e.g. a query split by fields reading the rest by Id) run as usual.
        if (_queryReplay != null && _queryReplay.TryGetValue(batch.Text, out var results) && results.TryDequeue(out var replayed))
        {
            result = replayed;
            return true;
        }

        result = null!;
        return false;
    }

    internal void BeginCapture()
    {
        if (_captured != null || _replay != null || _queryReplay != null)
        {
            throw new InvalidOperationException("A search over several objects or a batch of queries is already running on this context.");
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

    /// <summary>The next query's batches return these results, by their text.</summary>
    internal void BeginQueryReplay(Dictionary<string, Queue<SalesforceQueryResult>> results) => _queryReplay = results;

    internal void EndQueryReplay() => _queryReplay = null;
}
