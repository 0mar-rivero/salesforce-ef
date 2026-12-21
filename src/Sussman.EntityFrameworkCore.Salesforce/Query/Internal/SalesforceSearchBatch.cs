using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

/// <summary>
/// Runs several queries with one request: <c>Search</c> queries as one SOSL request (<c>context.SearchAsync(...)</c>),
/// or any queries as one Composite request (<c>context.QueryBatchAsync(...)</c>). Each query first runs in capture mode,
/// which records its SOQL/SOSL instead of sending anything, then in replay mode, which hands it its part of the
/// combined result. Scoped to the context.
/// </summary>
public sealed class SalesforceSearchBatch
{
    private static readonly SalesforceQueryResult Empty = new(0, true, null, []);

    /// <summary>The batch running in this flow: a query of another context can't join it.</summary>
    private static readonly AsyncLocal<SalesforceSearchBatch?> Active = new();

    private List<(SoqlBatch Batch, IReadOnlyDictionary<string, object?> Parameters)>? _captured;
    private SalesforceQueryResult? _replay;
    private Queue<SalesforceQueryResult>? _queryReplay;

    /// <summary>Whether queries are being captured (here or by another context's batch): nothing may reach Salesforce.</summary>
    internal bool IsCapturing => _captured != null || Active.Value is { _captured: not null };

    /// <summary>Whether queries are being captured or replayed as part of a batch: their requests mustn't depend on what earlier ones returned.</summary>
    internal bool IsBatching => IsCapturing || _queryReplay != null;

    /// <summary>
    /// Captures or replays a batch of a running query; false when no batch is in progress. While capturing, nothing
    /// reaches Salesforce, whatever the query is. A <paramref name="followUp"/> query (reading a wide object's other
    /// fields by Id) isn't part of the batch: it runs as usual.
    /// </summary>
    internal bool TryIntercept(
        SoqlBatch batch, IReadOnlyDictionary<string, object?> parameters, out SalesforceQueryResult result, bool followUp = false)
    {
        if (Active.Value is { } active && active != this)
        {
            throw new InvalidOperationException(
                "A query of another DbContext was given to QueryBatchAsync or SearchAsync: the queries must come from the context they run on.");
        }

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

        if (_queryReplay != null && !followUp)
        {
            // In capture order: a query's text can differ when it runs again (DateTime.UtcNow, Guid.NewGuid()).
            result = _queryReplay.TryDequeue(out var replayed)
                ? replayed
                : throw new InvalidOperationException(
                    "A query of the batch sent more requests than when it was prepared (its parameters changed between the runs).");
            return true;
        }

        result = null!;
        return false;
    }

    internal void BeginCapture()
    {
        CheckIdle();
        _captured = [];
        Active.Value = this;
    }

    internal IReadOnlyList<(SoqlBatch Batch, IReadOnlyDictionary<string, object?> Parameters)> EndCapture()
    {
        var captured = _captured ?? [];
        _captured = null;
        Active.Value = null;
        return captured;
    }

    /// <summary>The next query's search returns <paramref name="result"/>.</summary>
    internal void BeginReplay(SalesforceQueryResult result)
    {
        CheckIdle();
        _replay = result;
        Active.Value = this;
    }

    internal void EndReplay()
    {
        _replay = null;
        Active.Value = null;
    }

    /// <summary>The next query's batches return these results, in order.</summary>
    internal void BeginQueryReplay(IEnumerable<SalesforceQueryResult> results)
    {
        CheckIdle();
        _queryReplay = new Queue<SalesforceQueryResult>(results);
        Active.Value = this;
    }

    /// <summary>Ends a replay; false if the query didn't use every result (it ran differently than when captured).</summary>
    internal bool EndQueryReplay()
    {
        var complete = _queryReplay is not { Count: > 0 };
        _queryReplay = null;
        Active.Value = null;
        return complete;
    }

    private void CheckIdle()
    {
        if (_captured != null || _replay != null || _queryReplay != null || Active.Value != null)
        {
            throw new InvalidOperationException("A search over several objects or a batch of queries is already running on this context.");
        }
    }
}
