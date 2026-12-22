using System.Text.Json;
using System.Runtime.CompilerServices;
using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Sussman.Salesforce.Authentication;

namespace Sussman.Salesforce.Bulk;

/// <summary>A Bulk API 2.0 ingest operation.</summary>
public enum SalesforceBulkOperation
{
    Insert,
    Update,
    Upsert,
    Delete,

    /// <summary>Deletes records without sending them to the Recycle Bin.</summary>
    HardDelete
}

/// <summary>An ingest job: what to do to which object.</summary>
/// <param name="ExternalIdFieldName">For <see cref="SalesforceBulkOperation.Upsert"/>: the external Id field matching records.</param>
public sealed record SalesforceBulkJob(string ObjectName, SalesforceBulkOperation Operation, string? ExternalIdFieldName = null);

/// <summary>How a bulk job is run.</summary>
public sealed record SalesforceBulkOptions
{
    /// <summary>Time between checks of the job's state (it doubles up to 10 times this while the job runs).</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>How long to wait for the job to finish before giving up (the job keeps running in Salesforce).</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromHours(1);

    /// <summary>
    /// How many result pages of a query job are downloaded at once (see
    /// <see cref="SalesforceBulkQueryOptions.MaxParallelDownloads"/>); 1 reads them one after another.
    /// </summary>
    public int MaxParallelDownloads
    {
        get => _maxParallelDownloads;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1, nameof(MaxParallelDownloads));
            _maxParallelDownloads = value;
        }
    }

    private readonly int _maxParallelDownloads = 1;
}

/// <summary>How bulk jobs write values in their CSV (and how results echo them).</summary>
internal static class SalesforceBulkFormat
{
    /// <summary>A value as written in a bulk job's CSV, unquoted: null is empty, dates and times in Salesforce's formats.</summary>
    public static string Format(object? value)
        => value switch
        {
            null => "",
            string s => s,
            bool b => b ? "true" : "false",
            DateTime dt => (dt.Kind == DateTimeKind.Local ? dt.ToUniversalTime() : dt).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
            DateTimeOffset dto => dto.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
            DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            TimeOnly t => t.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + "Z",
            byte[] bytes => Convert.ToBase64String(bytes),
            Enum e => e.ToString(),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? ""
        };
}

/// <summary>
/// A bulk ingest that failed after (possibly) some of its jobs completed: <see cref="PartialResult"/> holds the
/// records of the jobs that finished, which Salesforce has applied. The inner exception is the cause: when the job didn't
/// finish in time and goes on, a <see cref="SalesforceOperationTimeoutException"/> with its Id.
/// </summary>
public sealed class SalesforceBulkException(string message, SalesforceBulkResult partialResult, Exception innerException)
    : SalesforceException(message, innerException, IsTransientCause(innerException))
{
    public SalesforceBulkResult PartialResult { get; } = partialResult;

    /// <summary>
    /// Whether records without a result may have been processed, or still will be: the failure came once the last job of
    /// <see cref="PartialResult"/> was started (its data closed, or perhaps closed). Null when not known (an exception made
    /// elsewhere, e.g. by a test's mock).
    /// </summary>
    internal bool? OutcomeUnknown { get; init; }

    /// <summary>
    /// How many of the records, from the first, were in jobs that were started: Salesforce never processes the others. Null as
    /// for <see cref="OutcomeUnknown"/>.
    /// </summary>
    internal int? StartedRecords { get; init; }
}

/// <summary>A record processed by a bulk job.</summary>
/// <param name="Id">The record's Id (<c>sf__Id</c>), if it has one.</param>
/// <param name="Created">Whether an upsert created the record (<c>sf__Created</c>).</param>
/// <param name="Error">Why the record failed (<c>sf__Error</c>), or null.</param>
/// <param name="Fields">The record's fields as submitted.</param>
public sealed record SalesforceBulkRecord(string? Id, bool Created, string? Error, IReadOnlyDictionary<string, string> Fields);

/// <summary>The outcome of a bulk ingest (one or more jobs, for data larger than one job takes).</summary>
public sealed record SalesforceBulkResult(
    IReadOnlyList<string> JobIds,
    IReadOnlyList<SalesforceBulkRecord> Successful,
    IReadOnlyList<SalesforceBulkRecord> Failed,
    int Unprocessed);

/// <summary>Options of a Bulk API 2.0 query job.</summary>
public sealed record SalesforceBulkQueryOptions
{
    /// <summary>Include deleted and archived records (<c>queryAll</c>).</summary>
    public bool IncludeDeleted { get; init; }

    /// <summary>The most records read per request of the results, when they're read one page after another.</summary>
    public int PageSize { get; init; } = 50_000;

    /// <summary>
    /// How many result pages are downloaded at once. Above 1, the pages Salesforce splits the results into
    /// (<c>resultPages</c>, API 58.0 and later; their size is Salesforce's, not <see cref="PageSize"/>) are downloaded up
    /// to this many at a time while records are read, still in order; at most this many pages are held in memory.
    /// </summary>
    public int MaxParallelDownloads
    {
        get => _maxParallelDownloads;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1, nameof(MaxParallelDownloads));
            _maxParallelDownloads = value;
        }
    }

    private readonly int _maxParallelDownloads = 1;

    /// <summary>The first wait between checks of the job's state (it doubles, up to ten times this).</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>How long to wait for the job to finish before giving up (the job keeps running in Salesforce).</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromHours(1);
}

/// <summary>
/// Bulk API 2.0: loads, updates or deletes up to millions of records with a few asynchronous jobs instead of one API
/// call per 200 records, and reads millions of records with query jobs. Ingest jobs aren't atomic: each record succeeds
/// or fails on its own.
/// </summary>
/// <remarks>Implemented by this library. Minor versions may add members; mock it rather than implementing it.</remarks>
public interface ISalesforceBulkClient
{
    /// <summary>
    /// Runs an ingest job over the records (field name → value, as for <c>ISalesforceClient.CreateAsync</c>) and
    /// waits for it to finish. A null value clears the field (<c>#N/A</c>), except for inserts, where it's left out.
    /// Data larger than one job takes (about 100 MB of CSV) is split into several jobs.
    /// </summary>
    Task<SalesforceBulkResult> RunBulkJobAsync(
        SalesforceBulkJob job,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> records,
        SalesforceBulkOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs a query job and yields its records as they're read, page by page: field name → value as text (relationship
    /// fields as <c>Account.Name</c>; empty fields are null). For results too large for the REST API's query paging.
    /// </summary>
    /// <remarks>
    /// Bulk queries don't support aggregates, <c>GROUP BY</c>, <c>OFFSET</c>, <c>TYPEOF</c>, child relationship
    /// subqueries or compound fields (select their components instead). The job starts when enumeration does.
    /// </remarks>
    IAsyncEnumerable<IReadOnlyDictionary<string, string?>> QueryAsync(
        string soql, SalesforceBulkQueryOptions? options = null, CancellationToken cancellationToken = default);
}

/// <summary>
/// <see cref="ISalesforceBulkClient"/> over the Bulk API 2.0 REST resources (<c>jobs/ingest</c>). Register it with
/// <c>services.AddSalesforce().AddBulkClient()</c>.
/// </summary>
public sealed partial class SalesforceBulkClient(HttpClient httpClient) : ISalesforceBulkClient
{
    /// <summary>The user requests act for (see <see cref="ISalesforceUserContext"/>); <c>null</c> for the configured user.</summary>
    public ISalesforceUserContext? UserContext { get; init; }

    private ValueTask<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, bool sync, CancellationToken cancellationToken,
        HttpCompletionOption completionOption = HttpCompletionOption.ResponseContentRead)
        => SalesforceHttp.SendAsync(httpClient, request, UserContext, sync, cancellationToken, completionOption);

    /// <summary>A response's text as its <c>Content-Type</c> charset says (UTF-8 when it doesn't).</summary>
    private static async Task<StreamReader> ReaderAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var encoding = Encoding.UTF8;
        if (response.Content.Headers.ContentType?.CharSet is { Length: > 0 } charset)
        {
            try
            {
                encoding = Encoding.GetEncoding(charset.Trim('"'));
            }
            catch (ArgumentException)
            {
                // An unknown charset: Salesforce writes UTF-8.
            }
        }

        return new StreamReader(await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), encoding);
    }

    /// <summary>How many times a page whose stream broke while being read is requested again.</summary>
    internal const int PageReadAttempts = 3;

    private static ValueTask<T?> ReadJsonAsync<T>(HttpResponseMessage response, bool sync, CancellationToken cancellationToken)
        => SalesforceHttp.ReadJsonAsync<T>(response, sync, Json, cancellationToken);

    // Source-generated metadata (trimmed and Native AOT apps): the job's requests and responses.
    private static readonly JsonSerializerOptions Json = SalesforceJson.Options(BulkJsonContext.Default, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    [JsonSerializable(typeof(BulkJobInfo))]
    [JsonSerializable(typeof(ResultPages))]
    [JsonSerializable(typeof(Dictionary<string, string>))]
    private sealed partial class BulkJsonContext : JsonSerializerContext;

    private static string EscapeSegment(string segment) => SalesforceHttp.EscapeSegment(segment);

    /// <summary>The most CSV (in UTF-8 bytes) sent in one job; Salesforce accepts up to 150 MB, less after base64 expansion.</summary>
    internal static int MaxBulkJobBytes = 100_000_000;

    public async Task<SalesforceBulkResult> RunBulkJobAsync(
        SalesforceBulkJob job,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> records,
        SalesforceBulkOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentException.ThrowIfNullOrWhiteSpace(job.ObjectName);
        ArgumentNullException.ThrowIfNull(records);
        options ??= new SalesforceBulkOptions();
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.PollInterval, TimeSpan.Zero, nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.Timeout, TimeSpan.Zero, nameof(options));

        var jobIds = new List<string>();
        var successful = new List<SalesforceBulkRecord>();
        var failed = new List<SalesforceBulkRecord>();
        var unprocessed = 0;
        if (records.Count == 0)
        {
            return new SalesforceBulkResult(jobIds, successful, failed, unprocessed);
        }

        var columns = records.SelectMany(r => r.Keys).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var header = string.Join(",", columns.Select(Csv.Quote)) + "\n";
        var clearNulls = job.Operation is SalesforceBulkOperation.Update or SalesforceBulkOperation.Upsert;

        var startedRecords = 0;
        foreach (var (csv, count) in Csv.Chunks(header, records.Select(r => Csv.Row(columns, r, clearNulls)), MaxBulkJobBytes))
        {
            string jobId;
            try
            {
                jobId = await CreateIngestJobAsync(job, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException && jobIds.Count > 0)
            {
                throw Partial(e, outcomeUnknown: false, "The next job couldn't be created: its records weren't sent.");
            }

            jobIds.Add(jobId);
            var (earlierSuccessful, earlierFailed) = (successful.Count, failed.Count);
            var started = false;
            try
            {
                using (var upload = new HttpRequestMessage(HttpMethod.Put, $"jobs/ingest/{EscapeSegment(jobId)}/batches")
                       {
                           Content = new StringContent(csv, Encoding.UTF8, "text/csv")
                       })
                {
                    using var _ = await SendAsync(upload, sync: false, cancellationToken).ConfigureAwait(false);
                }

                // Salesforce processes a job once it's closed, and not before.
                try
                {
                    await SetJobStateAsync(jobId, "UploadComplete", CancellationToken.None).ConfigureAwait(false);
                    started = true;
                }
                catch (Exception e) when (e is SalesforceApiException && !SalesforceUnsent.Contains(e) || SalesforceUnsent.MayHaveBeenApplied(e))
                {
                    // No answer, or an error, also of a request that a handler of the app sent twice: the job says whether it was closed.
                    started = true;
                    if (await IsOpenAsync().ConfigureAwait(false))
                    {
                        if (!SalesforceUnsent.MayHaveBeenApplied(e) && e is SalesforceApiException { StatusCode: < System.Net.HttpStatusCode.InternalServerError })
                        {
                            // Refused, and it's still open.
                            started = false;
                            throw;
                        }

                        // Closing it is asked once more: the job runs once.
                        try
                        {
                            await SetJobStateAsync(jobId, "UploadComplete", CancellationToken.None).ConfigureAwait(false);
                        }
                        catch (Exception)
                        {
                            // Refused if the first request was applied meanwhile. Otherwise it still may be: the outcome stays unknown.
                            if (await IsOpenAsync().ConfigureAwait(false))
                            {
                                throw;
                            }
                        }
                    }
                }

                var info = await WaitForJobAsync(jobId, options, cancellationToken).ConfigureAwait(false);
                if (info.State is "Failed" or "Aborted" && info.NumberRecordsProcessed is null or 0)
                {
                    // Only Salesforce's own word for it says that nothing was processed: not an answer without the count, nor
                    // a job stopped while it ran, which may have had records under way.
                    started = info is not { State: "Failed", NumberRecordsProcessed: 0 };
                    throw new SalesforceException(
                        $"The Bulk API job {jobId} ({job.Operation} {job.ObjectName}) {info.State.ToLowerInvariant()}: {info.ErrorMessage}");
                }
            }
            catch (Exception e) when (e is not SalesforceOperationTimeoutException)
            {
                if (!started)
                {
                    // Best effort: don't leave it open. A job that may have started is left to finish: stopping it midway
                    // would apply some of its records.
                    try
                    {
                        await SetJobStateAsync(jobId, "Aborted", CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                    }
                }

                if (e is OperationCanceledException)
                {
                    throw started
                        ? new OperationCanceledException(
                            $"Waiting for the Bulk API job {jobId} was canceled. It keeps running in Salesforce; check it in Setup > Bulk Data Load Jobs.", e, cancellationToken)
                        : e;
                }

                // Once started, the job may have run, whatever failed since.
                throw Started(e);
            }
            catch (SalesforceOperationTimeoutException e)
            {
                // The job keeps running: it isn't aborted.
                throw Started(e);
            }

            startedRecords += count;

            try
            {
                successful.AddRange(await GetJobResultsAsync(jobId, "successfulResults", columns, cancellationToken).ConfigureAwait(false));
                failed.AddRange(await GetJobResultsAsync(jobId, "failedResults", columns, cancellationToken).ConfigureAwait(false));
                unprocessed += (await GetJobResultsAsync(jobId, "unprocessedrecords", columns, cancellationToken).ConfigureAwait(false)).Count;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // It ran, and only the results that were read say what happened to their records.
                throw Partial(e, outcomeUnknown: true, UnknownNote());
            }

            async Task<bool> IsOpenAsync()
                => (await GetJobAsync(jobId, "ingest", cancellationToken).ConfigureAwait(false)).State == "Open";

            SalesforceBulkException Started(Exception e)
            {
                startedRecords += started ? count : 0;
                return Partial(e, started, started ? UnknownNote() : $"None of the records of job {jobId} were processed.");
            }

            string UnknownNote()
                => $"Whether job {jobId} processed "
                   + (successful.Count + failed.Count > earlierSuccessful + earlierFailed ? "its other records" : "its records")
                   + " isn't known: check it in Setup > Bulk Data Load Jobs before sending them again.";
        }

        return new SalesforceBulkResult(jobIds, successful, failed, unprocessed);

        // The jobs that finished before the failure were applied: report them with it.
        SalesforceBulkException Partial(Exception e, bool outcomeUnknown, string note)
            => new($"The bulk {job.Operation.ToString().ToLowerInvariant()} of {job.ObjectName} records failed: {SalesforceMessages.Sentence(e.Message)} {note} "
                   + (successful.Count + failed.Count > 0
                       ? $"{successful.Count + failed.Count} records are known to have been processed ({successful.Count} successfully) by "
                         + $"{string.Join(", ", jobIds)}, which weren't undone."
                       : "No records were changed by earlier jobs."),
                new SalesforceBulkResult(jobIds.ToList(), successful.ToList(), failed.ToList(), unprocessed),
                e)
            {
                OutcomeUnknown = outcomeUnknown,
                StartedRecords = startedRecords
            };
    }

    public async IAsyncEnumerable<IReadOnlyDictionary<string, string?>> QueryAsync(
        string soql, SalesforceBulkQueryOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(soql);
        options ??= new SalesforceBulkQueryOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(options.PageSize, 1, nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.PollInterval, TimeSpan.Zero, nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.Timeout, TimeSpan.Zero, nameof(options));

        string jobId;
        using (var create = new HttpRequestMessage(HttpMethod.Post, "jobs/query/")
               {
                   Content = JsonContent.Create(new Dictionary<string, string>
                   {
                       ["operation"] = options.IncludeDeleted ? "queryAll" : "query",
                       ["query"] = soql,
                       ["contentType"] = "CSV",
                       ["lineEnding"] = "LF",
                       ["columnDelimiter"] = "COMMA"
                   }, Json.Info<Dictionary<string, string>>())
               })
        {
            // Not canceled midway: a job created without its Id read back couldn't be aborted.
            using var response = await SendAsync(create, sync: false, CancellationToken.None).ConfigureAwait(false);
            jobId = (await ReadJsonAsync<BulkJobInfo>(response, sync: false, CancellationToken.None).ConfigureAwait(false))?.Id
                    ?? throw new SalesforceException("Salesforce didn't return the new Bulk API query job's Id.");
        }

        BulkJobInfo info;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            info = await SalesforceOperationTimeoutException.CheckAsync($"the Bulk API query job {jobId}", jobId,
                () => WaitForJobAsync(jobId, "query", options.PollInterval, options.Timeout, cancellationToken)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await AbortAsync(jobId, "query").ConfigureAwait(false);
            throw;
        }

        if (info.State != "JobComplete")
        {
            throw new SalesforceException(
                $"The Bulk API query job {jobId} {info.State?.ToLowerInvariant()}: {SalesforceMessages.Sentence(info.ErrorMessage ?? "no reason given")}");
        }

        if (options.MaxParallelDownloads > 1)
        {
            var pages = await FirstResultPagesAsync(jobId, cancellationToken).ConfigureAwait(false);
            if (pages != null)
            {
                await foreach (var record in ParallelResultsAsync(jobId, pages, options.MaxParallelDownloads, cancellationToken).ConfigureAwait(false))
                {
                    yield return record;
                }

                yield break;
            }
        }

        string? locator = null;
        do
        {
            var path = $"jobs/query/{EscapeSegment(jobId)}/results?maxRecords={options.PageSize}"
                       + (locator == null ? "" : "&locator=" + Uri.EscapeDataString(locator));

            // Each page is parsed as it arrives, so records are yielded without holding the page in memory. A consumer
            // that takes long leaves the connection idle, which a server or proxy may drop: the page is then read again
            // (a locator keeps returning the same page) from where it broke off.
            var yielded = 0;
            for (var attempt = 1; ; attempt++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, path);
                using var response = await SendAsync(request, sync: false, cancellationToken, HttpCompletionOption.ResponseHeadersRead)
                    .ConfigureAwait(false);
                var next = response.Headers.TryGetValues("Sforce-Locator", out var values) ? values.FirstOrDefault() : null;
                using var reader = await ReaderAsync(response, cancellationToken).ConfigureAwait(false);
                await using var rows = Csv.ReadAsync(reader, cancellationToken).GetAsyncEnumerator(cancellationToken);

                List<string>? header = null;
                var seen = 0;
                Exception? broken = null;
                while (true)
                {
                    bool moved;
                    try
                    {
                        moved = await rows.MoveNextAsync().ConfigureAwait(false);
                    }
                    catch (Exception e) when (IsBroken(e, cancellationToken))
                    {
                        broken = e;
                        break;
                    }

                    if (!moved)
                    {
                        break;
                    }

                    if (header == null)
                    {
                        header = rows.Current;
                    }
                    else if (seen++ >= yielded)
                    {
                        yielded++;
                        yield return Record(header, rows.Current);
                    }
                }

                if (broken == null)
                {
                    locator = next is "null" or "" ? null : next;
                    break;
                }

                if (attempt >= PageReadAttempts)
                {
                    var message = $"Reading the results of Bulk API query job {jobId} broke off after {yielded} record{(yielded == 1 ? "" : "s")} of a page, {attempt} times: "
                                  + $"{SalesforceMessages.Sentence(broken.Message)} Records already read were returned; the job's results stay available for a while.";
                    throw broken is TimeoutException
                        ? new TimeoutException(message, broken)
                        : new SalesforceException(message, broken, isTransient: true);
                }
            }
        }
        while (locator != null);
    }

    private static Dictionary<string, string?> Record(List<string> header, List<string> row)
    {
        var record = new Dictionary<string, string?>(header.Count, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < header.Count; i++)
        {
            // Bulk query results don't distinguish an empty text from no value; Salesforce stores neither.
            record[header[i]] = i < row.Count && row[i].Length > 0 ? row[i] : null;
        }

        return record;
    }

    private static IEnumerable<IReadOnlyDictionary<string, string?>> Records(List<List<string>> rows)
    {
        if (rows.Count == 0)
        {
            yield break;
        }

        var header = rows[0];
        foreach (var row in rows.Skip(1))
        {
            yield return Record(header, row);
        }
    }

    private sealed record ResultPages(
        [property: JsonPropertyName("resultPages")] List<ResultPage>? Pages,
        [property: JsonPropertyName("nextRecordsUrl")] string? NextRecordsUrl,
        [property: JsonPropertyName("done")] bool Done);

    private sealed record ResultPage([property: JsonPropertyName("resultUrl")] string? ResultUrl);

    /// <summary>
    /// The first group of result pages, or null where the org's API version doesn't have the resource (before 58.0),
    /// however Salesforce says so: then the results are read one page after another.
    /// </summary>
    private async Task<ResultPages?> FirstResultPagesAsync(string jobId, CancellationToken cancellationToken)
    {
        try
        {
            return await GetResultPagesAsync(jobId, $"jobs/query/{EscapeSegment(jobId)}/resultPages", cancellationToken).ConfigureAwait(false);
        }
        catch (SalesforceApiException e) when (e.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.BadRequest
                                                   or System.Net.HttpStatusCode.MethodNotAllowed)
        {
            return null;
        }
    }

    private async Task<ResultPages> GetResultPagesAsync(string jobId, string path, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        using var response = await SendAsync(request, sync: false, cancellationToken).ConfigureAwait(false);
        return await ReadJsonAsync<ResultPages>(response, sync: false, cancellationToken).ConfigureAwait(false)
               ?? throw new SalesforceException($"Salesforce returned an empty list of result pages for Bulk API query job {jobId}.");
    }

    /// <summary>A URL Salesforce returns (<c>/services/data/v67.0/jobs/...</c>), relative to the client's API base.</summary>
    private static string Relative(string url)
    {
        const string prefix = "/services/data/";
        if (!url.StartsWith(prefix, StringComparison.Ordinal))
        {
            return url;
        }

        var version = url.IndexOf('/', prefix.Length);
        return version < 0 ? url : url[(version + 1)..];
    }

    /// <summary>
    /// The result pages, downloaded up to <paramref name="parallelism"/> at once ahead of the reader, and read in order.
    /// </summary>
    private async IAsyncEnumerable<IReadOnlyDictionary<string, string?>> ParallelResultsAsync(
        string jobId, ResultPages first, int parallelism, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var downloads = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var queued = new Queue<Task<List<List<string>>>>();
        var pending = new Queue<string>();
        string? next = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);

        // The pages of a group, and where the next group is (none once Salesforce says it's done, or it repeats itself).
        void Add(ResultPages group)
        {
            foreach (var page in group.Pages ?? [])
            {
                if (!string.IsNullOrEmpty(page.ResultUrl))
                {
                    pending.Enqueue(page.ResultUrl);
                }
            }

            next = group.Done || string.IsNullOrEmpty(group.NextRecordsUrl) ? null : group.NextRecordsUrl;
            if (next != null && !seen.Add(next))
            {
                throw new SalesforceException(
                    $"Salesforce returned the same group of result pages twice for Bulk API query job {jobId} ({next}).");
            }
        }

        Add(first);

        Task<List<List<string>>> DownloadAsync(string url) => ReadRowsAsync(Relative(url), jobId: null, downloads.Token);

        try
        {
            while (true)
            {
                // Keep `parallelism` downloads going: from this group of pages, then the next group's.
                while (queued.Count < parallelism)
                {
                    if (pending.Count == 0 && next != null)
                    {
                        Add(await GetResultPagesAsync(jobId, Relative(next), cancellationToken).ConfigureAwait(false));
                        continue;
                    }

                    if (pending.Count == 0)
                    {
                        break;
                    }

                    queued.Enqueue(DownloadAsync(pending.Dequeue()));
                }

                if (queued.Count == 0)
                {
                    yield break;
                }

                var rows = await queued.Dequeue().ConfigureAwait(false);
                foreach (var record in Records(rows))
                {
                    yield return record;
                }
            }
        }
        finally
        {
            // Stopped early (or failed): the downloads ahead aren't needed.
            downloads.Cancel();
            foreach (var download in queued)
            {
                try
                {
                    await download.ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Canceled, or failed after the reader stopped: nothing to report.
                }
            }
        }
    }

    private async Task AbortAsync(string jobId, string kind)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Patch, $"jobs/{kind}/{EscapeSegment(jobId)}/")
            {
                Content = JsonContent.Create(new Dictionary<string, string> { ["state"] = "Aborted" }, Json.Info<Dictionary<string, string>>())
            };
            using var _ = await SendAsync(request, sync: false, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        {
            // Best effort, without hiding the cancellation: the job finishes on its own.
        }
    }

    private async Task<string> CreateIngestJobAsync(SalesforceBulkJob job, CancellationToken cancellationToken)
    {
        var body = new Dictionary<string, object?>
        {
            ["object"] = job.ObjectName,
            ["operation"] = job.Operation switch
            {
                SalesforceBulkOperation.Insert => "insert",
                SalesforceBulkOperation.Update => "update",
                SalesforceBulkOperation.Upsert => "upsert",
                SalesforceBulkOperation.Delete => "delete",
                _ => "hardDelete"
            },
            ["contentType"] = "CSV",
            ["lineEnding"] = "LF",
            ["columnDelimiter"] = "COMMA"
        };
        if (job.Operation == SalesforceBulkOperation.Upsert)
        {
            body["externalIdFieldName"] = job.ExternalIdFieldName
                                          ?? throw new ArgumentException("An upsert job needs ExternalIdFieldName.", nameof(job));
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "jobs/ingest/") { Content = JsonContent.Create(body, Json.Info<Dictionary<string, object?>>()) };
        using var response = await SendAsync(request, sync: false, cancellationToken).ConfigureAwait(false);
        var info = await ReadJsonAsync<BulkJobInfo>(response, sync: false, cancellationToken).ConfigureAwait(false);
        return info?.Id ?? throw new SalesforceException("Salesforce didn't return the new Bulk API job's Id.");
    }

    private async Task SetJobStateAsync(string jobId, string state, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"jobs/ingest/{EscapeSegment(jobId)}/")
        {
            Content = JsonContent.Create(new Dictionary<string, string> { ["state"] = state }, Json.Info<Dictionary<string, string>>())
        };
        using var _ = await SendAsync(request, sync: false, cancellationToken).ConfigureAwait(false);
    }

    private Task<BulkJobInfo> WaitForJobAsync(string jobId, SalesforceBulkOptions options, CancellationToken cancellationToken)
        => WaitForJobAsync(jobId, "ingest", options.PollInterval, options.Timeout, cancellationToken);

    private async Task<BulkJobInfo> GetJobAsync(string jobId, string kind, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"jobs/{kind}/{EscapeSegment(jobId)}/");
        using var response = await SendAsync(request, sync: false, cancellationToken).ConfigureAwait(false);
        return await ReadJsonAsync<BulkJobInfo>(response, sync: false, cancellationToken).ConfigureAwait(false)
               ?? throw new SalesforceException($"Received an empty state for Bulk API job {jobId}.");
    }

    private async Task<BulkJobInfo> WaitForJobAsync(
        string jobId, string kind, TimeSpan pollInterval, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        var delay = pollInterval;
        while (true)
        {
            var info = await GetJobAsync(jobId, kind, cancellationToken).ConfigureAwait(false);
            if (info.State is "JobComplete" or "Failed" or "Aborted")
            {
                return info;
            }

            if (DateTimeOffset.UtcNow + delay > deadline)
            {
                throw new SalesforceOperationTimeoutException(
                    $"The Bulk API job {jobId} didn't finish within {timeout}. It keeps running in Salesforce; check it in Setup > Bulk Data Load Jobs.",
                    jobId);
            }

            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, pollInterval.Ticks * 10));
        }
    }

    /// <summary>
    /// A CSV resource's rows. Read as it arrives, as large results may take longer than a request's timeout, and from the
    /// start again if it breaks off or stalls. Results of an ingest job (<paramref name="jobId"/>) decide what may be sent
    /// again, so anything but CSV, such as a proxy's page, isn't taken for them.
    /// </summary>
    private async Task<List<List<string>>> ReadRowsAsync(string path, string? jobId, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            using var response = await SendAsync(request, sync: false, cancellationToken, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            if (jobId != null && response.Content.Headers.ContentType?.MediaType is var type && !"text/csv".Equals(type, StringComparison.OrdinalIgnoreCase))
            {
                throw new SalesforceException($"The results of Bulk API job {jobId} couldn't be read: the answer is {type ?? "of no type"}, not CSV.");
            }

            try
            {
                using var reader = await ReaderAsync(response, cancellationToken).ConfigureAwait(false);
                var rows = new List<List<string>>();
                await foreach (var row in Csv.ReadAsync(reader, cancellationToken).ConfigureAwait(false))
                {
                    rows.Add(row);
                }

                return rows;
            }
            catch (Exception e) when (attempt < PageReadAttempts && IsBroken(e, cancellationToken))
            {
            }
            catch (IOException e) when (!cancellationToken.IsCancellationRequested)
            {
                // As a body that breaks off while HttpClient reads it.
                throw SalesforceResponseBodyHandler.BrokenOff(e);
            }
        }
    }

    /// <summary>A body that broke off or stalled while being read.</summary>
    private static bool IsBroken(Exception exception, CancellationToken cancellationToken)
        => exception is IOException or HttpRequestException or TimeoutException && !cancellationToken.IsCancellationRequested;

    private async Task<List<SalesforceBulkRecord>> GetJobResultsAsync(
        string jobId, string kind, List<string> columns, CancellationToken cancellationToken)
    {
        var rows = await ReadRowsAsync($"jobs/ingest/{EscapeSegment(jobId)}/{kind}/", jobId, cancellationToken).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return [];
        }

        var header = rows[0];
        // Unprocessed records say what may be sent again, by their rows; without any, they say nothing.
        var expected = kind != "unprocessedrecords" ? ["sf__Id"] : rows.Count > 1 ? columns : [];
        if (expected.Except(header, StringComparer.OrdinalIgnoreCase).FirstOrDefault() is { } missing)
        {
            // A proxy's page, ...: it says nothing about the records.
            throw new SalesforceException($"The {kind} of Bulk API job {jobId} couldn't be read: they have no {missing} column.");
        }

        var results = new List<SalesforceBulkRecord>();
        foreach (var row in rows.Skip(1))
        {
            var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string? id = null, error = null;
            var created = false;
            for (var i = 0; i < header.Count && i < row.Count; i++)
            {
                switch (header[i])
                {
                    case "sf__Id":
                        id = row[i].Length > 0 ? row[i] : null;
                        break;
                    case "sf__Created":
                        created = string.Equals(row[i], "true", StringComparison.OrdinalIgnoreCase);
                        break;
                    case "sf__Error":
                        error = row[i];
                        break;
                    default:
                        fields[header[i]] = row[i];
                        break;
                }
            }

            results.Add(new SalesforceBulkRecord(id, created, error, fields));
        }

        return results;
    }

    private sealed record BulkJobInfo(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("state")] string? State,
        [property: JsonPropertyName("numberRecordsProcessed")] long? NumberRecordsProcessed = null,
        [property: JsonPropertyName("numberRecordsFailed")] long NumberRecordsFailed = 0,
        [property: JsonPropertyName("errorMessage")] string? ErrorMessage = null);

    /// <summary>The CSV Bulk API 2.0 reads and writes (RFC 4180, LF line endings).</summary>
    internal static class Csv
    {
        /// <summary>Clears a field in an update (an empty value leaves it unchanged).</summary>
        public const string Null = "#N/A";

        public static string Quote(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";

        public static string Row(IReadOnlyList<string> columns, IReadOnlyDictionary<string, object?> record, bool clearNulls)
        {
            var builder = new StringBuilder();
            for (var i = 0; i < columns.Count; i++)
            {
                if (i > 0)
                {
                    builder.Append(',');
                }

                // A column a record doesn't have is left unchanged; an explicit null is cleared (or left blank on insert).
                if (!TryGetValue(record, columns[i], out var value))
                {
                    continue;
                }

                builder.Append(value switch
                {
                    null => clearNulls ? Null : "",
                    bool b => b ? "true" : "false",
                    _ => Quote(SalesforceBulkFormat.Format(value))
                });
            }

            // A one-column row with no value would be a blank line, which isn't a record.
            if (builder.Length == 0)
            {
                builder.Append("\"\"");
            }

            return builder.Append('\n').ToString();
        }

        private static bool TryGetValue(IReadOnlyDictionary<string, object?> record, string column, out object? value)
        {
            if (record.TryGetValue(column, out value))
            {
                return true;
            }

            foreach (var (key, candidate) in record)
            {
                if (string.Equals(key, column, StringComparison.OrdinalIgnoreCase))
                {
                    value = candidate;
                    return true;
                }
            }

            return false;
        }

        /// <summary>Splits rows into CSV documents of at most <paramref name="maxBytes"/>, each with the header, and how many rows each has.</summary>
        public static IEnumerable<(string Csv, int Count)> Chunks(string header, IEnumerable<string> rows, int maxBytes)
        {
            var headerBytes = Encoding.UTF8.GetByteCount(header);
            var builder = new StringBuilder(header);
            var bytes = headerBytes;
            var count = 0;
            foreach (var row in rows)
            {
                var rowBytes = Encoding.UTF8.GetByteCount(row);
                if (count > 0 && bytes + rowBytes > maxBytes)
                {
                    yield return (builder.ToString(), count);
                    builder.Clear().Append(header);
                    bytes = headerBytes;
                    count = 0;
                }

                builder.Append(row);
                bytes += rowBytes;
                count++;
            }

            if (count > 0)
            {
                yield return (builder.ToString(), count);
            }
        }

        public static List<List<string>> Parse(string text) => SalesforceCsv.Parse(text);

        /// <inheritdoc cref="SalesforceCsv.ReadAsync" />
        public static IAsyncEnumerable<List<string>> ReadAsync(TextReader reader, CancellationToken cancellationToken)
            => SalesforceCsv.ReadAsync(reader, cancellationToken);
    }
}

