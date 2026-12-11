using System.Collections;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Storage;
using Salesforce.Bulk;
using Salesforce.Rest;
using Salesforce.EntityFrameworkCore.Diagnostics.Internal;
using Salesforce.EntityFrameworkCore.Query.Expressions;
using Salesforce.EntityFrameworkCore.Storage.Internal;

namespace Salesforce.EntityFrameworkCore.Query.Internal;

/// <summary>
/// Executes a SOQL query (split into batches for long IN lists), follows <c>nextRecordsUrl</c> pagination for the
/// query and its child relationship subqueries, and shapes each record.
/// </summary>
public class SalesforceQueryingEnumerable<T>(
    SalesforceQueryContext queryContext,
    SoqlExpression soqlExpression,
    Func<QueryContext, ValueBuffer, T> shaper,
    bool standAloneStateManager)
    : IEnumerable<T>, IAsyncEnumerable<T>, IQueryingEnumerable
{
    private readonly SalesforceQueryContext _queryContext = queryContext;
    private readonly SoqlExpression _soqlExpression = soqlExpression;
    private readonly Func<QueryContext, ValueBuffer, T> _shaper = shaper;
    private readonly bool _standAloneStateManager = standAloneStateManager;

    public IEnumerator<T> GetEnumerator() => new Enumerator(this, CancellationToken.None);

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        => new Enumerator(this, cancellationToken);

    public string ToQueryString() => new SalesforceQuerySqlGenerator().Generate(_soqlExpression);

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

        public T Current { get; private set; } = default!;

        object IEnumerator.Current => Current!;

        public bool MoveNext() => MoveNextAsync(async: false).GetAwaiter().GetResult();

        public ValueTask<bool> MoveNextAsync() => MoveNextAsync(async: true);

        private async ValueTask<bool> MoveNextAsync(bool async)
        {
            try
            {
                return await MoveNextCoreAsync(async).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _queryContext.QueryLogger.QueryIterationFailed(_queryContext.Context.GetType(), exception);
                throw;
            }
        }

        private async ValueTask<bool> MoveNextCoreAsync(bool async)
        {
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
        /// For a query split by fields: reads the other fields of this page's records by Id, and merges them into the
        /// records (relationship paths such as <c>Account.Name</c> into the nested objects).
        /// </summary>
        private async Task<IReadOnlyList<JsonElement>> AddWideFieldsAsync(
            IReadOnlyList<JsonElement> records, SalesforceQuerySqlGenerator.SoqlWidePlan wide, bool async)
        {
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
                    var result = await ExecuteAsync(batch, async).ConfigureAwait(false);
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

        private async Task<SalesforceQueryResult> ExecuteAsync(SoqlBatch batch, bool async)
        {
            // context.SearchAsync(...): this search is part of one request over several objects.
            if (_queryContext.SearchBatch.TryIntercept(batch, _queryContext.Parameters, out var batched))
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

                // Fields of an optional parent are null when there is no parent; the entity is then null.
                if (value == null && !field.IsOptional && field.Property is { IsNullable: false } property && property.ClrType.IsValueType)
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

        public void Dispose() => _rows?.Dispose();

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
