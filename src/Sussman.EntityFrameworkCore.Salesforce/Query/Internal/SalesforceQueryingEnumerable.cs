using Microsoft.EntityFrameworkCore.Infrastructure;
using System.Collections;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Storage;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;
using Sussman.EntityFrameworkCore.Salesforce.Diagnostics.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Query.Expressions.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;

namespace Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

/// <summary>
/// Executes a SOQL query (split into batches for long IN lists), follows <c>nextRecordsUrl</c> pagination for the
/// query and its child relationship subqueries, and shapes each record.
/// </summary>
public class SalesforceQueryingEnumerable<T>(
    SalesforceQueryContext queryContext,
    SoqlExpression soqlExpression,
    Func<QueryContext, ValueBuffer, T> shaper,
    bool standAloneStateManager,
    bool threadSafetyChecksEnabled)
    : IEnumerable<T>, IAsyncEnumerable<T>, IQueryingEnumerable
{
    private readonly SalesforceQueryContext _queryContext = queryContext;
    private readonly SoqlExpression _soqlExpression = soqlExpression;
    private readonly Func<QueryContext, ValueBuffer, T> _shaper = shaper;
    private readonly bool _standAloneStateManager = standAloneStateManager;
    private readonly bool _threadSafetyChecksEnabled = threadSafetyChecksEnabled;

    /// <summary>
    /// For a count that only tests whether a row matches (<c>Any</c>, and <c>All</c> as a count of the rows that don't): of the
    /// queries a long <c>IN</c> list is split into, those after the first with a match aren't sent.
    /// </summary>
    internal bool StopsAtFirstMatch { get; init; }

    public IEnumerator<T> GetEnumerator() => new Enumerator(this, CancellationToken.None);

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        => new Enumerator(this, cancellationToken);

    /// <summary>The query, and the queries of its conditional aggregates (see <see cref="SoqlConditionalAggregates"/>).</summary>
    public string ToQueryString()
        => SoqlConditionalAggregates.Has(_soqlExpression)
            ? string.Join(Environment.NewLine,
                SoqlConditionalAggregates.Queries(_soqlExpression).Select(q => q.Query).Prepend(_soqlExpression).Select(q => new SalesforceQuerySqlGenerator().Generate(q)))
            : new SalesforceQuerySqlGenerator().Generate(_soqlExpression);

    private sealed class Enumerator(SalesforceQueryingEnumerable<T> enumerable, CancellationToken cancellationToken)
        : IEnumerator<T>, IAsyncEnumerator<T>
    {
        private readonly SalesforceQueryContext _queryContext = enumerable._queryContext;
        private readonly SoqlExpression _soql = enumerable._soqlExpression;

        private IEnumerator<SoqlBatch>? _batches;
        private SalesforceQuerySqlGenerator.SoqlWidePlan? _wide;
        private SalesforceQueryResult? _page;
        private IEnumerator<ValueBuffer>? _rows;
        private int _rowCount;
        private IAsyncEnumerator<IReadOnlyDictionary<string, string?>>? _bulkRows;
        private string? _bulkText;
        private Stopwatch? _bulkStopwatch;

        /// <summary>Rows read from a bulk query's results at a time.</summary>
        private const int BulkChunkSize = 2_000;

        public T Current { get; private set; } = default!;

        object IEnumerator.Current => Current!;

        public bool MoveNext() => MoveNextAsync(async: false).GetAwaiter().GetResult();

        public ValueTask<bool> MoveNextAsync() => MoveNextAsync(async: true);

        private async ValueTask<bool> MoveNextAsync(bool async)
        {
            try
            {
                // A second operation started on the context while this one runs fails, as with EF Core's other providers.
                using var _ = enumerable._threadSafetyChecksEnabled ? _queryContext.ConcurrencyDetector.EnterCriticalSection() : default(ConcurrencyDetectorCriticalSectionDisposer?);

                return await MoveNextCoreAsync(async).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                if (_queryContext.ExceptionDetector.IsCancellation(exception, cancellationToken))
                {
                    _queryContext.QueryLogger.QueryCanceled(_queryContext.Context.GetType());
                }
                else
                {
                    _queryContext.QueryLogger.QueryIterationFailed(_queryContext.Context.GetType(), exception);
                }

                throw;
            }
        }

        private async ValueTask<bool> MoveNextCoreAsync(bool async)
        {
            if (_batches == null && _soql.UsesBulkApi)
            {
                _queryContext.InitializeStateManager(enumerable._standAloneStateManager);
                StartBulkQuery();
                _batches = Enumerable.Empty<SoqlBatch>().GetEnumerator();
            }

            // Groups with conditional aggregates: every group read, joined with the queries of the conditions' rows.
            if (_batches == null && SoqlConditionalAggregates.Has(_soql))
            {
                _queryContext.InitializeStateManager(enumerable._standAloneStateManager);
                _rows = (await ReadConditionalGroupsAsync(async).ConfigureAwait(false)).GetEnumerator();
                _batches = Enumerable.Empty<SoqlBatch>().GetEnumerator();
            }

            if (_batches == null)
            {
                _queryContext.InitializeStateManager(enumerable._standAloneStateManager);

                var batches = new SalesforceQuerySqlGenerator().GenerateBatches(_soql, _queryContext.Parameters, out _wide);

                // COUNT() queries, and grouped queries whose groups are being counted: totalSize is the answer.
                if (_soql.IsCount || _soql.CountsRows)
                {
                    // Counts of the batches add up, since each row matches at most one batch.
                    var total = 0;
                    foreach (var batch in batches)
                    {
                        total += (await ExecuteAsync(batch, async).ConfigureAwait(false)).TotalSize;
                        if (total > 0 && enumerable.StopsAtFirstMatch)
                        {
                            break;
                        }
                    }

                    _rows = Enumerable.Repeat(new ValueBuffer([total]), 1).GetEnumerator();
                    _batches = Enumerable.Empty<SoqlBatch>().GetEnumerator();
                }
                else
                {
                    _batches = batches.GetEnumerator();
                }
            }

            while (true)
            {
                if (_soql.ClientRowLimit is { } limit && _rowCount >= limit)
                {
                    return false;
                }

                if (_rows != null && _rows.MoveNext())
                {
                    _rowCount++;
                    Current = enumerable._shaper(_queryContext, _rows.Current);
                    return true;
                }

                if (_bulkRows != null)
                {
                    var chunk = await ReadBulkChunkAsync(async).ConfigureAwait(false);
                    if (chunk.Count == 0)
                    {
                        return false;
                    }

                    _rows = (await ReadRowsAsync(chunk, _soql, async).ConfigureAwait(false)).GetEnumerator();
                    continue;
                }

                if (_page is { Done: false, NextRecordsUrl: { Length: > 0 } nextRecordsUrl })
                {
                    var stopwatch = Stopwatch.StartNew();
                    _page = await RunAsync(ct => _queryContext.SalesforceClient.GetNextRecordsAsync(nextRecordsUrl, ct), (s, ct) => s.GetNextRecords(nextRecordsUrl, ct), async).ConfigureAwait(false);
                    _queryContext.CommandLogger.ExecutedNextRecords(_page.Records.Count, stopwatch.Elapsed);
                }
                else if (_batches.MoveNext())
                {
                    _page = await ExecuteAsync(_batches.Current, async).ConfigureAwait(false);
                }
                else
                {
                    return false;
                }

                var records = _wide == null ? _page.Records : await AddWideFieldsAsync(_page.Records, _wide, async).ConfigureAwait(false);
                _rows = (await ReadRowsAsync(records, _soql, async).ConfigureAwait(false)).GetEnumerator();
            }
        }

        /// <summary>
        /// The groups of a query with conditional aggregates (see <see cref="SoqlConditionalAggregates"/>): the groups' query,
        /// then the conditions' (together, in Composite requests, when there are several), joined by the key, and filtered,
        /// sorted and paged on the client when they're by those.
        /// </summary>
        private async Task<IEnumerable<ValueBuffer>> ReadConditionalGroupsAsync(bool async)
        {
            var groups = await ReadAllAsync(_soql, async).ConfigureAwait(false);
            var queries = SoqlConditionalAggregates.Queries(_soql);

            // The groups filtered or paged in SOQL: their conditions' queries restricted to those groups' keys. In a batch of
            // queries (or a query plan) the requests can't depend on the groups read: every group's.
            var independent = _queryContext.SearchBatch.IsBatching || SalesforceExplainScope.Current != null;
            var results = queries.Select(_ => new List<ValueBuffer>()).ToList();
            var parts = new List<(int Query, SoqlExpression Soql)>();
            for (var i = 0; i < queries.Count; i++)
            {
                IEnumerable<SoqlExpression> restricted = independent || !SoqlConditionalAggregates.IsRestricted(_soql)
                    ? [queries[i].Query]
                    : groups.Count == 0 ? [] : SoqlConditionalAggregates.Restricted(_soql, queries[i], groups);
                parts.AddRange(restricted.Select(soql => (i, soql)));
            }

            try
            {
                if (independent || parts.Count == 1)
                {
                    foreach (var (query, soql) in parts)
                    {
                        results[query].AddRange(await ReadAllAsync(soql, async).ConfigureAwait(false));
                    }
                }
                else if (parts.Count > 1)
                {
                    var rows = await ReadTogetherAsync(parts.Select(p => p.Soql).ToList(), async).ConfigureAwait(false);
                    for (var i = 0; i < parts.Count; i++)
                    {
                        results[parts[i].Query].AddRange(rows[i]);
                    }
                }
            }
            catch (Sussman.Salesforce.SalesforceApiException exception) when (exception.ErrorCode == "EXCEEDED_ID_LIMIT")
            {
                var conditions = string.Join("; ", queries.Select(q => new SalesforceQuerySqlGenerator().Generate(q.Query)));
                throw new InvalidOperationException(
                    $"A query of the groups' rows that match a conditional aggregate's condition ({(queries.Count > 1 ? "one of: " : "")}{conditions}) "
                    + "returned more groups than an aggregate query can (over 2,000: Salesforce doesn't page aggregate queries), so the conditional "
                    + "aggregates can't be read. Filter the rows before GroupBy, group by fewer values, or page the groups (Take) after an ordering by "
                    + "the key or another aggregate, which restricts the conditions' queries to the page's groups.",
                    exception);
            }

            var filled = SoqlConditionalAggregates.Fill(_soql, queries, results, groups);
            return _soql.ClientOperation is { Kind: SoqlClientOperationKind.ConditionalGroups } operation
                ? SoqlConditionalAggregates.Apply(_soql, operation, filled, _queryContext.Parameters).ToList()
                : filled;
        }

        /// <summary>Every row of each query, sent together (<see cref="ISalesforceQueryExecutor.ExecuteBatchAsync"/>: up to 5 per Composite request).</summary>
        private async Task<IReadOnlyList<List<ValueBuffer>>> ReadTogetherAsync(IReadOnlyList<SoqlExpression> queries, bool async)
        {
            var batches = queries
                .SelectMany((q, i) => new SalesforceQuerySqlGenerator().GenerateBatches(q, _queryContext.Parameters).Select(b => (Query: i, Batch: b)))
                .ToList();
            var requests = batches.Select(b => (b.Batch, (IReadOnlyDictionary<string, object?>)_queryContext.Parameters)).ToList();

            var stopwatch = Stopwatch.StartNew();
            var pages = async
                ? await _queryContext.QueryExecutor.ExecuteBatchAsync(requests, cancellationToken).ConfigureAwait(false)
                : _queryContext.QueryExecutor.ExecuteBatch(requests, cancellationToken);
            var logger = _queryContext.CommandLogger;
            foreach (var (_, batch) in batches)
            {
                logger.ExecutedQuery(
                    $"(batch of {batches.Count}) " + (logger.ShouldLogSensitiveData() ? batch.Text : new SalesforceQuerySqlGenerator().Generate(batch.Query)),
                    stopwatch.Elapsed);
            }

            var rows = queries.Select(_ => new List<ValueBuffer>()).ToList();
            for (var i = 0; i < batches.Count; i++)
            {
                await ReadPagesAsync(pages[i], queries[batches[i].Query], rows[batches[i].Query], async).ConfigureAwait(false);
            }

            return rows;
        }

        /// <summary>Every row of a query: its batches, and their further pages.</summary>
        private async Task<List<ValueBuffer>> ReadAllAsync(SoqlExpression soql, bool async)
        {
            var rows = new List<ValueBuffer>();
            foreach (var batch in new SalesforceQuerySqlGenerator().GenerateBatches(soql, _queryContext.Parameters))
            {
                await ReadPagesAsync(await ExecuteAsync(batch, async).ConfigureAwait(false), soql, rows, async).ConfigureAwait(false);
            }

            return rows;
        }

        /// <summary>Adds a page's rows, and those of the pages after it.</summary>
        private async Task ReadPagesAsync(SalesforceQueryResult page, SoqlExpression soql, List<ValueBuffer> rows, bool async)
        {
            rows.AddRange(await ReadRowsAsync(page.Records, soql, async).ConfigureAwait(false));
            while (page is { Done: false, NextRecordsUrl: { Length: > 0 } next })
            {
                var stopwatch = Stopwatch.StartNew();
                page = await RunAsync(ct => _queryContext.SalesforceClient.GetNextRecordsAsync(next, ct), (s, ct) => s.GetNextRecords(next, ct), async)
                    .ConfigureAwait(false);
                _queryContext.CommandLogger.ExecutedNextRecords(page.Records.Count, stopwatch.Elapsed);
                rows.AddRange(await ReadRowsAsync(page.Records, soql, async).ConfigureAwait(false));
            }
        }

        /// <summary>
        /// For a query split by fields: reads the other fields of this page's records by Id, and merges them into the
        /// records (relationship paths such as <c>Account.Name</c> into the nested objects).
        /// </summary>
        private async Task<IReadOnlyList<JsonElement>> AddWideFieldsAsync(
            IReadOnlyList<JsonElement> records, SalesforceQuerySqlGenerator.SoqlWidePlan wide, bool async)
        {
            // Nothing to complete (e.g. while a batch of queries is being captured).
            if (records.Count == 0)
            {
                return records;
            }

            var merged = records.Select(r => System.Text.Json.Nodes.JsonNode.Parse(r.GetRawText())!.AsObject()).ToList();
            var byId = new Dictionary<string, System.Text.Json.Nodes.JsonObject>();
            foreach (var record in merged)
            {
                if (ReadId(record) is { } id)
                {
                    byId[id] = record;
                }
            }

            if (byId.Count != merged.Count)
            {
                throw new InvalidOperationException(
                    $"A query of {_soql.ObjectName} too long for one request was split by fields, but some records came back "
                    + $"without their '{wide.IdField.Name}', so their other fields can't be read. Select fewer fields.");
            }

            var generator = new SalesforceQuerySqlGenerator();
            foreach (var rest in wide.Rest)
            {
                var missing = new HashSet<string>(byId.Keys, StringComparer.Ordinal);
                var query = SalesforceQuerySqlGenerator.SoqlWidePlan.ForIds(rest, wide.IdField, byId.Keys.ToList());
                foreach (var batch in generator.GenerateBatches(query, _queryContext.Parameters))
                {
                    var result = await ExecuteAsync(batch, async, followUp: true).ConfigureAwait(false);
                    while (true)
                    {
                        foreach (var extra in result.Records)
                        {
                            var extraRecord = System.Text.Json.Nodes.JsonNode.Parse(extra.GetRawText())!.AsObject();
                            if (ReadId(extraRecord) is { } key && byId.TryGetValue(key, out var target))
                            {
                                missing.Remove(key);
                                Merge(target, extraRecord);
                            }
                        }

                        if (result is not { Done: false, NextRecordsUrl: { Length: > 0 } next })
                        {
                            break;
                        }

                        var stopwatch = Stopwatch.StartNew();
                        result = await RunAsync(ct => _queryContext.SalesforceClient.GetNextRecordsAsync(next, ct), (s, ct) => s.GetNextRecords(next, ct), async)
                            .ConfigureAwait(false);
                        _queryContext.CommandLogger.ExecutedNextRecords(result.Records.Count, stopwatch.Elapsed);
                    }
                }

                // Deleted, or no longer visible to the user, between the queries: its fields would silently read as null.
                if (missing.Count > 0)
                {
                    throw new InvalidOperationException(
                        $"A query of {_soql.ObjectName} too long for one request was split by fields, and {missing.Count} record(s) "
                        + $"(e.g. '{missing.First()}') changed between the parts: deleted, or no longer visible. Run the query again, "
                        + "or select fewer fields so it fits one request.");
                }
            }

            return merged.Select(r => JsonSerializer.SerializeToElement(r)).ToList();

            // Salesforce returns "Id" whatever the case it was mapped with.
            string? ReadId(System.Text.Json.Nodes.JsonObject record)
                => record.FirstOrDefault(p => string.Equals(p.Key, wide.IdField.Name, StringComparison.OrdinalIgnoreCase)).Value?.GetValue<string>();

            static void Merge(System.Text.Json.Nodes.JsonObject target, System.Text.Json.Nodes.JsonObject source)
            {
                foreach (var (name, value) in source.ToList())
                {
                    if (name == "attributes")
                    {
                        continue;
                    }

                    if (value is System.Text.Json.Nodes.JsonObject nested && target[name] is System.Text.Json.Nodes.JsonObject existing)
                    {
                        Merge(existing, nested);
                    }
                    else if (!target.ContainsKey(name))
                    {
                        source.Remove(name);
                        target[name] = value;
                    }
                }
            }
        }

        private async Task<SalesforceQueryResult> ExecuteAsync(SoqlBatch batch, bool async, bool followUp = false)
        {
            // context.Database.ExplainAsync(query): the SOQL is recorded, not sent.
            if (SalesforceExplainScope.Current is { } explained)
            {
                if (batch.Query.IsSearch)
                {
                    throw new NotSupportedException("A SOSL search has no query plan: only SOQL queries can be explained.");
                }

                SalesforceExplainScope.Record(batch.Text, batch.Query.IncludeDeleted, _queryContext.Context, _queryContext.SalesforceClient);
                return new SalesforceQueryResult(0, true, null, []);
            }

            // context.SearchAsync(...)/QueryBatchAsync(...): this query is part of one request.
            if (_queryContext.SearchBatch.TryIntercept(batch, _queryContext.Parameters, out var batched, followUp))
            {
                return batched;
            }

            var stopwatch = Stopwatch.StartNew();

            var result = async
                ? await _queryContext.QueryExecutor.ExecuteAsync(batch, _queryContext.Parameters, cancellationToken).ConfigureAwait(false)
                : _queryContext.QueryExecutor.Execute(batch, _queryContext.Parameters, cancellationToken);

            // Parameter values are inlined into the SOQL, so they are only logged with sensitive data logging.
            var logger = _queryContext.CommandLogger;
            logger.ExecutedQuery(logger.ShouldLogSensitiveData() ? batch.Text : new SalesforceQuerySqlGenerator().Generate(batch.Query), stopwatch.Elapsed);

            return result;
        }

        /// <summary>Runs a client call: synchronously when enumerated synchronously (see <see cref="SalesforceCalls"/>).</summary>
        private Task<TResult> RunAsync<TResult>(
            Func<CancellationToken, Task<TResult>> call, Func<ISalesforceSyncClient, CancellationToken, TResult> syncCall, bool async)
            => SalesforceCalls.RunAsync(_queryContext.SalesforceClient, async, call, syncCall, cancellationToken);

        private async Task<List<ValueBuffer>> ReadRowsAsync(IReadOnlyList<JsonElement> records, SoqlExpression soql, bool async)
        {
            var rows = new List<ValueBuffer>(records.Count);
            foreach (var record in records)
            {
                rows.Add(await ToValueBufferAsync(record, soql, async).ConfigureAwait(false));
            }

            return rows;
        }

        private async Task<ValueBuffer> ToValueBufferAsync(JsonElement record, SoqlExpression soql, bool async)
        {
            var projection = soql.Projection;
            var values = new object?[projection.Count];

            for (var i = 0; i < values.Length; i++)
            {
                var field = projection[i];

                if (field.Subquery != null)
                {
                    values[i] = await ReadChildRowsAsync(record, field, async).ConfigureAwait(false);
                    continue;
                }

                // A hand-written query may not select every mapped field; a missing field isn't the same as a null one.
                if (soql.IsRaw && field.IsPlainField && !field.Name.Contains('.')
                    && !SalesforceValueReader.TryGetPath(record, field.ResultName, out _))
                {
                    throw new InvalidOperationException(
                        $"The FromSoql query didn't select field '{field.Name}', which property "
                        + $"'{field.Property?.DeclaringType.DisplayName()}.{field.Property?.Name}' is mapped to. "
                        + "Select every field the entity maps.");
                }

                // A record type hierarchy's records are told apart by RecordType.DeveloperName ("RecordType": null without one).
                if (soql.IsRaw && field.Property != null && Metadata.Internal.SalesforceRecordTypes.IsDiscriminator(field.Property)
                    && !SalesforceValueReader.TryGetPath(record, "RecordType", out _))
                {
                    throw new InvalidOperationException(
                        $"The FromSoql query didn't select RecordType.DeveloperName, which tells the types of the "
                        + $"'{field.Property.DeclaringType.DisplayName()}' hierarchy apart. Select it, along with every field the hierarchy's types map.");
                }

                // Queries return binary fields as a URL to the content: one more request per value.
                if (field.ProviderClrType == typeof(byte[])
                    && SalesforceValueReader.TryGetPath(record, field.ResultName, out var blob)
                    && blob.ValueKind == JsonValueKind.String && blob.GetString() is { } blobUrl && blobUrl.StartsWith('/'))
                {
                    values[i] = await RunAsync(
                        ct => _queryContext.SalesforceClient.DownloadBlobAsync(blobUrl, ct), (s, ct) => s.DownloadBlob(blobUrl, ct), async).ConfigureAwait(false);
                    continue;
                }

                var value = SalesforceValueReader.ReadField(record, field);

                // Fields of an optional parent are null when there is no parent; the entity is then null. A converter that
                // converts nulls reads the null itself.
                if (value == null && !field.IsOptional && field.Property is { IsNullable: false } property && property.ClrType.IsValueType
                    && property.GetTypeMapping().Converter is not { ConvertsNulls: true })
                {
                    throw new InvalidOperationException(
                        $"Salesforce returned null for field '{soql.ObjectName}.{field.Name}', but property "
                        + $"'{property.DeclaringType.DisplayName()}.{property.Name}' is of non-nullable type '{property.ClrType.Name}'. "
                        + "Make the property nullable to read records where this field is blank.");
                }

                values[i] = value;
            }

            return new ValueBuffer(values);
        }

        /// <summary>Reads a child relationship subquery's records, fetching further pages when there are many.</summary>
        private async Task<IReadOnlyList<ValueBuffer>> ReadChildRowsAsync(JsonElement record, SoqlField field, bool async)
        {
            if (!SalesforceValueReader.TryGetPath(record, field.ResultName, out var element)
                || element.ValueKind != JsonValueKind.Object
                || element.Deserialize<SalesforceQueryResult>() is not { } result)
            {
                return [];
            }

            var rows = await ReadRowsAsync(result.Records, field.Subquery!, async).ConfigureAwait(false);

            while (result is { Done: false, NextRecordsUrl: { Length: > 0 } nextRecordsUrl })
            {
                result = await RunAsync(
                    ct => _queryContext.SalesforceClient.GetNextRecordsAsync(nextRecordsUrl, ct), (s, ct) => s.GetNextRecords(nextRecordsUrl, ct), async).ConfigureAwait(false);
                rows.AddRange(await ReadRowsAsync(result.Records, field.Subquery!, async).ConfigureAwait(false));
            }

            return rows;
        }

        public void Reset() => throw new NotSupportedException();

        public void Dispose()
        {
            _rows?.Dispose();
            if (_bulkRows != null)
            {
                Task.Run(() => _bulkRows.DisposeAsync().AsTask()).GetAwaiter().GetResult();
                _bulkRows = null;
            }
        }

        public async ValueTask DisposeAsync()
        {
            _rows?.Dispose();
            if (_bulkRows != null)
            {
                await _bulkRows.DisposeAsync().ConfigureAwait(false);
                _bulkRows = null;
            }
        }

        /// <summary>
        /// <c>WithBulkApi()</c>: one query job, whose CSV rows are read as the records a REST query returns (relationship
        /// fields as nested objects, a parent with no values as null).
        /// </summary>
        private void StartBulkQuery()
        {
            string? unsupported = _soql switch
            {
                { IsCount: true } or { CountsRows: true } => "counted (Count, Any)",
                _ when _soql.IsAggregate => "grouped or aggregated",
                { Offset: not null } => "paged with Skip (OFFSET)",
                { UserMode: true } => "run in user mode (WITH USER_MODE)",
                _ when _soql.Projection.Any(f => f.Subquery != null) => "combined with child relationships (Include of a collection, or a subquery in Select)",
                _ when _soql.Projection.Any(f => f.PolymorphicType != null) => "combined with polymorphic parents (TYPEOF)",
                _ when _soql.Projection.Any(f => f.ProviderClrType == typeof(byte[])) => "reading binary (base64) fields",
                _ => null
            };
            if (_queryContext.SearchBatch.IsCapturing)
            {
                unsupported = "run in a batch of queries (QueryBatchAsync, SearchAsync)";
            }

            if (unsupported != null)
            {
                throw new NotSupportedException(
                    $"A WithBulkApi() query can't be {unsupported}: Bulk API query jobs don't support it. Remove WithBulkApi() to run it through the REST API.");
            }

            _bulkText = new SalesforceQuerySqlGenerator().Generate(_soql, _queryContext.Parameters);

            // context.Database.ExplainAsync(query): the job's SOQL is explained instead of run.
            if (SalesforceExplainScope.Current != null)
            {
                SalesforceExplainScope.Record(_bulkText, _soql.IncludeDeleted, _queryContext.Context, _queryContext.SalesforceClient);
                _bulkRows = NoBulkRows().GetAsyncEnumerator(cancellationToken);
                return;
            }

            var bulk = _queryContext.Context.GetService<Storage.Internal.SalesforceBulkClientAccessor>().Client;
            var options = new SalesforceBulkQueryOptions { IncludeDeleted = _soql.IncludeDeleted };
            if (_queryContext.Context.GetService<Microsoft.EntityFrameworkCore.Infrastructure.IDbContextOptions>()
                    .FindExtension<Infrastructure.Internal.SalesforceOptionsExtension>()?.BulkOptions is { } bulkOptions)
            {
                options = options with
                {
                    PollInterval = bulkOptions.PollInterval, Timeout = bulkOptions.Timeout, MaxParallelDownloads = bulkOptions.QueryParallelDownloads
                };
            }

            _bulkStopwatch = Stopwatch.StartNew();
            _bulkRows = bulk.QueryAsync(_bulkText, options, cancellationToken).GetAsyncEnumerator(cancellationToken);
        }

        private static async IAsyncEnumerable<IReadOnlyDictionary<string, string?>> NoBulkRows()
        {
            await Task.CompletedTask.ConfigureAwait(false);
            yield break;
        }

        private async Task<IReadOnlyList<JsonElement>> ReadBulkChunkAsync(bool async)
        {
            // Synchronously: one blocking hop per chunk, not per row.
            var records = async
                ? await ReadChunkAsync().ConfigureAwait(false)
                : Task.Run(ReadChunkAsync).GetAwaiter().GetResult();

            // Logged once the job has run and its first results are read.
            if (_bulkStopwatch != null)
            {
                var logger = _queryContext.CommandLogger;
                logger.ExecutedQuery(
                    "(Bulk API) " + (logger.ShouldLogSensitiveData() ? _bulkText : new SalesforceQuerySqlGenerator().Generate(_soql)),
                    _bulkStopwatch.Elapsed);
                _bulkStopwatch = null;
            }

            return records;

            async Task<List<JsonElement>> ReadChunkAsync()
            {
                var chunk = new List<JsonElement>();
                while (chunk.Count < BulkChunkSize && await _bulkRows!.MoveNextAsync().ConfigureAwait(false))
                {
                    chunk.Add(SalesforceBulkRecords.ToRecord(_bulkRows.Current));
                }

                return chunk;
            }
        }
    }
}

/// <summary>Bulk API query rows as the records a REST query returns.</summary>
public static class SalesforceBulkRecords
{
    /// <summary>Relationship fields (<c>Account.Name</c>) as nested objects; a parent with no values as null.</summary>
    public static JsonElement ToRecord(IReadOnlyDictionary<string, string?> row)
    {
        // Case-insensitive, as field names are: Account.Name and account.Industry are the same parent.
        var options = new System.Text.Json.Nodes.JsonNodeOptions { PropertyNameCaseInsensitive = true };
        var record = new System.Text.Json.Nodes.JsonObject(options);
        foreach (var (column, value) in row)
        {
            var target = record;
            var segments = column.Split('.');
            for (var i = 0; i < segments.Length - 1; i++)
            {
                if (target[segments[i]] is not System.Text.Json.Nodes.JsonObject nested)
                {
                    target[segments[i]] = nested = new System.Text.Json.Nodes.JsonObject(options);
                }

                target = nested;
            }

            target[segments[^1]] = value;
        }

        NullEmptyParents(record);
        return JsonSerializer.SerializeToElement(record);

        // REST queries return a missing parent as null, not as an object of nulls.
        static bool NullEmptyParents(System.Text.Json.Nodes.JsonObject node)
        {
            var empty = true;
            foreach (var (name, value) in node.ToList())
            {
                if (value is System.Text.Json.Nodes.JsonObject nested)
                {
                    if (NullEmptyParents(nested))
                    {
                        node[name] = null;
                    }
                    else
                    {
                        empty = false;
                    }
                }
                else if (value != null)
                {
                    empty = false;
                }
            }

            return empty;
        }
    }
}
