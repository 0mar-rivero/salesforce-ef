using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;
using Sussman.Salesforce;

namespace Sussman.EntityFrameworkCore.Salesforce.Testing;

/// <summary>
/// The in-memory org as an <see cref="ISalesforceClient"/>: the REST API's record operations (sObject, Composite,
/// Composite Graph and Collections requests, upserts, files) over the org's records. Queries are evaluated from the
/// provider's translated query (see <c>UseSalesforceInMemory</c>), not from SOQL text.
/// </summary>
internal sealed partial class InMemorySalesforceClient(InMemorySalesforceOrg org) : ISalesforceClient, Sussman.Salesforce.Soap.ISalesforceSoapClient, ISalesforceBulkClient
{
    public InMemorySalesforceOrg Org { get; } = org;

    private static Task<T> Unsupported<T>(string what) => Task.FromException<T>(NotAvailable(what));

    private static NotSupportedException NotAvailable(string what)
        => new($"Not available in the in-memory Salesforce org (Sussman.EntityFrameworkCore.Salesforce.Testing): {what}. Test it against a sandbox.");

    // --- The Bulk API: implemented to say that it isn't available, rather than that a client is missing. ---

    public Task<SalesforceBulkResult> RunBulkJobAsync(
        SalesforceBulkJob job, IReadOnlyList<IReadOnlyDictionary<string, object?>> records, SalesforceBulkOptions? options = null,
        CancellationToken cancellationToken = default)
        => Unsupported<SalesforceBulkResult>("the Bulk API");

    public IAsyncEnumerable<IReadOnlyDictionary<string, string?>> QueryAsync(
        string soql, SalesforceBulkQueryOptions? options = null, CancellationToken cancellationToken = default)
        => throw NotAvailable("the Bulk API");

    // --- Queries: only the provider's own record type lookup comes as text; LINQ queries are evaluated from their tree. ---

    public Task<SalesforceQueryResult> ExecuteSoqlAsync(string soql, CancellationToken cancellationToken = default)
    {
        if (RecordTypeQuery().Match(soql) is { Success: true } match)
        {
            lock (Org.Lock)
            {
                var records = Org.RecordsOf("RecordType", includeDeleted: false)
                    .Where(r => string.Equals(r["SobjectType"]?.GetValue<string>(), match.Groups["object"].Value, StringComparison.OrdinalIgnoreCase)
                                && r["IsActive"]?.GetValue<bool>() != false)
                    .Select(r => Serialize(new JsonObject
                    {
                        ["attributes"] = new JsonObject { ["type"] = "RecordType" },
                        ["Id"] = r.Id,
                        ["DeveloperName"] = r["DeveloperName"]?.DeepClone()
                    }))
                    .ToList();
                return Task.FromResult(new SalesforceQueryResult(records.Count, true, null, records));
            }
        }

        // Recently viewed records (GetRecentlyViewedAsync): those with a LastViewedDate, last viewed first.
        if (RecentlyViewedQuery().Match(soql) is { Success: true } recent)
        {
            lock (Org.Lock)
            {
                var type = recent.Groups["type"].Success ? recent.Groups["type"].Value : null;
                // By when they were viewed (timestamps in any form the org reads), skipping values that aren't one.
                var records = Org.AllRecords()
                    .Where(r => type == null || string.Equals(r.ObjectName, type, StringComparison.OrdinalIgnoreCase))
                    .Select(r => (Record: r, Viewed: ViewedAt(r)))
                    .Where(v => v.Viewed != null)
                    .OrderByDescending(v => v.Viewed)
                    .Take(int.Parse(recent.Groups["limit"].Value, System.Globalization.CultureInfo.InvariantCulture))
                    .Select(v => Serialize(new JsonObject
                    {
                        ["attributes"] = new JsonObject { ["type"] = "RecentlyViewed" },
                        ["Id"] = v.Record.Id,
                        ["Name"] = DisplayName(v.Record),
                        ["Type"] = type ?? v.Record.ObjectName,
                        ["LastViewedDate"] = v.Viewed!.Value.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'+0000'", System.Globalization.CultureInfo.InvariantCulture)
                    }))
                    .ToList();
                return Task.FromResult(new SalesforceQueryResult(records.Count, true, null, records));
            }
        }

        // Event Monitoring log files (GetEventLogFilesAsync): seeded EventLogFile records, latest first.
        if (EventLogFilesQuery().Match(soql) is { Success: true } logs)
        {
            lock (Org.Lock)
            {
                var filters = logs.Groups["filters"].Success
                    ? logs.Groups["filters"].Value.Split(" AND ").Select(f => EventLogFilter().Match(f)).ToList()
                    : [];
                var records = Org.RecordsOf("EventLogFile", includeDeleted: false)
                    .Select(r => (Record: r, LogDate: InMemorySalesforceOrg.ReadTimestamp(r["LogDate"])))
                    .Where(l => l.LogDate != null && filters.All(f => f.Groups["field"].Value switch
                    {
                        "LogDate" => f.Groups["op"].Value == ">="
                            ? l.LogDate >= InMemorySalesforceOrg.ReadTimestamp(JsonValue.Create(f.Groups["value"].Value))
                            : l.LogDate < InMemorySalesforceOrg.ReadTimestamp(JsonValue.Create(f.Groups["value"].Value)),
                        var field => string.Equals(l.Record[field]?.ToString() ?? (field == "Interval" ? "Daily" : null), f.Groups["value"].Value.Trim('\''), StringComparison.OrdinalIgnoreCase)
                    }))
                    .OrderByDescending(l => l.LogDate)
                    .ThenBy(l => l.Record["EventType"]?.ToString(), StringComparer.Ordinal)
                    .ThenBy(l => l.Record["Sequence"] is JsonValue sequence && sequence.TryGetValue<int>(out var n) ? n : 1)
                    .Select(l => Serialize(new JsonObject
                    {
                        ["attributes"] = new JsonObject { ["type"] = "EventLogFile" },
                        ["Id"] = l.Record.Id,
                        ["EventType"] = l.Record["EventType"]?.DeepClone(),
                        ["LogDate"] = l.LogDate!.Value.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'+0000'", System.Globalization.CultureInfo.InvariantCulture),
                        ["Interval"] = l.Record["Interval"]?.DeepClone() ?? "Daily",
                        // The file's size, unless seeded.
                        ["LogFileLength"] = l.Record["LogFileLength"]?.DeepClone()
                                            ?? LogFileLength(l.Record["LogFile"]),
                        ["Sequence"] = l.Record["Sequence"]?.DeepClone() ?? 1
                    }))
                    .ToList();
                return Task.FromResult(new SalesforceQueryResult(records.Count, true, null, records));
            }
        }

        // A record's files (GetFilesAsync).
        if (FilesQuery().Match(soql) is { Success: true } files)
        {
            lock (Org.Lock)
            {
                var recordId = files.Groups["id"].Value;
                var records = Org.RecordsOf("ContentDocumentLink", includeDeleted: false)
                    .Where(l => l["LinkedEntityId"]?.GetValue<string>() is { } linked
                                && string.Equals(linked[..Math.Min(15, linked.Length)], recordId[..Math.Min(15, recordId.Length)], StringComparison.Ordinal))
                    .Select(l => (Link: l, Document: Org.RecordsOf("ContentDocument", false).FirstOrDefault(d => d.Id == l["ContentDocumentId"]?.GetValue<string>())))
                    .Where(p => p.Document != null)
                    .OrderBy(p => p.Document!["CreatedDate"]?.GetValue<string>(), StringComparer.Ordinal).ThenBy(p => p.Document!.Id, StringComparer.Ordinal)
                    .Select(p => Serialize(new JsonObject
                    {
                        ["attributes"] = new JsonObject { ["type"] = "ContentDocumentLink" },
                        ["ContentDocumentId"] = p.Document!.Id,
                        ["ContentDocument"] = new JsonObject
                        {
                            ["attributes"] = new JsonObject { ["type"] = "ContentDocument" },
                            ["Title"] = p.Document["Title"]?.DeepClone(),
                            ["FileExtension"] = p.Document["FileExtension"]?.DeepClone(),
                            ["ContentSize"] = p.Document["ContentSize"]?.DeepClone(),
                            ["LatestPublishedVersionId"] = p.Document["LatestPublishedVersionId"]?.DeepClone(),
                            ["CreatedDate"] = p.Document["CreatedDate"]?.DeepClone()
                        }
                    }))
                    .ToList();
                return Task.FromResult(new SalesforceQueryResult(records.Count, true, null, records));
            }
        }

        return Unsupported<SalesforceQueryResult>($"SOQL text ('{soql}', e.g. FromSoql)");
    }

    public Task<SalesforceQueryResult> ExecuteSoqlIncludingDeletedAsync(string soql, CancellationToken cancellationToken = default)
        => Unsupported<SalesforceQueryResult>($"SOQL text ('{soql}')");

    public Task<SalesforceQueryResult> SearchAsync(string sosl, CancellationToken cancellationToken = default)
        => Unsupported<SalesforceQueryResult>("SOSL search");

    public Task<IReadOnlyList<SalesforceListView>> GetListViewsAsync(string objectName, CancellationToken cancellationToken = default)
        => Unsupported<IReadOnlyList<SalesforceListView>>("list views");

    public Task<SalesforceListViewDescription> DescribeListViewAsync(string objectName, string listViewId, CancellationToken cancellationToken = default)
        => Unsupported<SalesforceListViewDescription>("list views");

    public Task<SalesforceLayout> DescribeLayoutAsync(string objectName, string? recordTypeId = null, CancellationToken cancellationToken = default)
        => Unsupported<SalesforceLayout>("page layouts");

    public Task<IReadOnlyList<SalesforceQuickAction>> GetQuickActionsAsync(string objectName, CancellationToken cancellationToken = default)
        => Unsupported<IReadOnlyList<SalesforceQuickAction>>("quick actions");

    public Task<SalesforceQuickActionDescription> DescribeQuickActionAsync(string actionName, CancellationToken cancellationToken = default)
        => Unsupported<SalesforceQuickActionDescription>("quick actions");

    public Task<IReadOnlyDictionary<string, JsonElement>> GetQuickActionDefaultsAsync(string actionName, string? contextId = null, CancellationToken cancellationToken = default)
        => Unsupported<IReadOnlyDictionary<string, JsonElement>>("quick actions");

    public Task<SalesforceQuickActionResult> InvokeQuickActionAsync(
        string actionName, string? contextId, IReadOnlyDictionary<string, object?> record, CancellationToken cancellationToken = default)
        => Unsupported<SalesforceQuickActionResult>("quick actions");

    public Task<IReadOnlyDictionary<string, IReadOnlyList<SalesforceApprovalProcess>>> GetApprovalProcessesAsync(CancellationToken cancellationToken = default)
        => Unsupported<IReadOnlyDictionary<string, IReadOnlyList<SalesforceApprovalProcess>>>("approval processes");

    public Task<IReadOnlyList<SalesforceApprovalResult>> ProcessApprovalsAsync(IReadOnlyList<SalesforceApprovalRequest> requests, CancellationToken cancellationToken = default)
        => Unsupported<IReadOnlyList<SalesforceApprovalResult>>("approval processes");

    public Task<SalesforceQueryResult> GetNextRecordsAsync(string nextRecordsUrl, CancellationToken cancellationToken = default)
        => Unsupported<SalesforceQueryResult>("query paging");

    public Task<SalesforceObjectDescription> DescribeAsync(string objectName, CancellationToken cancellationToken = default)
        => Unsupported<SalesforceObjectDescription>("describe (ValidateSalesforceModelAsync, scaffolding)");

    public Task<IReadOnlyList<SalesforceObjectSummary>> DescribeGlobalAsync(CancellationToken cancellationToken = default)
        => Unsupported<IReadOnlyList<SalesforceObjectSummary>>("describe");

    // A seeded log file's size: 0 for content that isn't base64 text, so one bad seed doesn't break the listing.
    private static int LogFileLength(JsonNode? content)
    {
        if (content is not JsonValue value || !value.TryGetValue<string>(out var base64))
        {
            return 0;
        }

        var bytes = new byte[base64.Length];
        return Convert.TryFromBase64String(base64, bytes, out var length) ? length : 0;
    }

    private static DateTime? ViewedAt(InMemorySalesforceOrg.Record record)
    {
        try
        {
            return record["LastViewedDate"] is JsonValue value && value.GetValueKind() == System.Text.Json.JsonValueKind.String
                ? InMemorySalesforceOrg.ReadTimestamp(value)
                : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    // The record's name as Salesforce shows it: Name, a person's names, or a case's number; null without one.
    private static string? DisplayName(InMemorySalesforceOrg.Record record)
    {
        string? Text(string field) => record[field] is JsonValue value && value.GetValueKind() == System.Text.Json.JsonValueKind.String ? value.GetValue<string>() : null;
        return Text("Name")
               ?? (Text("FirstName") == null && Text("LastName") == null ? null : $"{Text("FirstName")} {Text("LastName")}".Trim())
               ?? Text("CaseNumber");
    }

    public Task<IReadOnlyDictionary<string, long>> GetRecordCountsAsync(IReadOnlyList<string>? objectNames = null, CancellationToken cancellationToken = default)
    {
        if (objectNames != null && (objectNames.Count == 0 || objectNames.Any(string.IsNullOrWhiteSpace)))
        {
            throw new ArgumentException("Name the objects to count (or pass null for all).", nameof(objectNames));
        }

        lock (Org.Lock)
        {
            var counts = Org.AllRecords().GroupBy(r => r.ObjectName, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => (long)g.Count(), StringComparer.OrdinalIgnoreCase);
            IReadOnlyDictionary<string, long> result = objectNames == null
                ? counts
                : objectNames.Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(o => o, o => counts.GetValueOrDefault(o), StringComparer.OrdinalIgnoreCase);
            return Task.FromResult(result);
        }
    }

    public Task<IReadOnlyDictionary<string, SalesforceOrgLimit>> GetLimitsAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyDictionary<string, SalesforceOrgLimit>>(new Dictionary<string, SalesforceOrgLimit>());

    public Task<SalesforceUpdatedRecords> GetUpdatedAsync(string objectName, DateTimeOffset start, DateTimeOffset end, CancellationToken cancellationToken = default)
    {
        // As Salesforce: whole minutes (the window's start and end truncated).
        var (from, to) = (Minute(start), Minute(end));
        lock (Org.Lock)
        {
            var ids = Org.RecordsOf(objectName, false)
                .Where(r => InMemorySalesforceOrg.ReadTimestamp(r["LastModifiedDate"]) is { } modified && modified >= from && modified < to)
                .Select(r => r.Id)
                .ToList();
            return Task.FromResult(new SalesforceUpdatedRecords(ids, new DateTimeOffset(to, TimeSpan.Zero)));
        }
    }

    public Task<SalesforceDeletedRecords> GetDeletedAsync(string objectName, DateTimeOffset start, DateTimeOffset end, CancellationToken cancellationToken = default)
    {
        var (from, to) = (Minute(start), Minute(end));
        lock (Org.Lock)
        {
            var deleted = Org.RecordsOf(objectName, true)
                .Where(r => r.DeletedAt is { } at && at >= from && at < to)
                .Select(r => new SalesforceDeletedRecord(r.Id, new DateTimeOffset(r.DeletedAt!.Value, TimeSpan.Zero)))
                .ToList();
            return Task.FromResult(new SalesforceDeletedRecords(deleted, null, new DateTimeOffset(to, TimeSpan.Zero)));
        }
    }

    private static DateTime Minute(DateTimeOffset value) => new(value.UtcTicks - value.UtcTicks % TimeSpan.TicksPerMinute, DateTimeKind.Utc);

    /// <summary>The picklists set with <see cref="InMemorySalesforceOrg.SetPicklist"/>; a record type the org doesn't have fails, as in Salesforce.</summary>
    public Task<IReadOnlyDictionary<string, SalesforcePicklistField>> GetPicklistValuesAsync(string objectName, string? recordTypeId = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objectName);
        if (recordTypeId != null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(recordTypeId);
        }

        try
        {
            return Task.FromResult(Org.Picklists(objectName, recordTypeId));
        }
        catch (InMemorySaveException e)
        {
            return Task.FromException<IReadOnlyDictionary<string, SalesforcePicklistField>>(
                new SalesforceApiException((System.Net.HttpStatusCode)e.Status, [new SalesforceError(e.ErrorCode, e.Message)], null));
        }
    }

    /// <summary>
    /// As Salesforce suggests: records whose name (Name; for Contacts and Leads, FirstName and LastName; for Cases,
    /// CaseNumber) has, for each typed word, a word starting with it (at least 3 characters in all).
    /// </summary>

    public Task<SalesforceSuggestions> SuggestAsync(string objectName, string text, int? limit = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objectName);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (limit is < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), limit, "The limit must be at least 1.");
        }

        if (text.Trim().Length < 3)
        {
            return Task.FromException<SalesforceSuggestions>(new SalesforceApiException(System.Net.HttpStatusCode.BadRequest,
                [new SalesforceError("INVALID_SEARCH", "Your search term must have 3 or more characters")], null));
        }

        lock (Org.Lock)
        {
            var typed = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var matches = Org.RecordsOf(objectName, false)
                .Where(r => NameOf(r).Split(' ', StringSplitOptions.RemoveEmptyEntries) is var words
                            && typed.All(t => words.Any(word => word.StartsWith(t, StringComparison.OrdinalIgnoreCase))))
                .ToList();
            var max = limit ?? 5;
            var records = matches.Take(max)
                .Select(r => Serialize(new System.Text.Json.Nodes.JsonObject
                {
                    ["attributes"] = new System.Text.Json.Nodes.JsonObject { ["type"] = objectName },
                    ["Id"] = r.Id,
                    ["Name"] = NameOf(r)
                }))
                .ToList();
            return Task.FromResult(new SalesforceSuggestions(records, matches.Count > max));
        }
    }

    private static string NameOf(InMemorySalesforceOrg.Record record)
    {
        static string? Text(JsonNode? node) => node?.GetValueKind() == JsonValueKind.String ? node.GetValue<string>() : null;
        return Text(record["Name"])
               ?? Text(record["CaseNumber"])
               ?? string.Join(' ', new[] { Text(record["FirstName"]), Text(record["LastName"]) }.OfType<string>());
    }

    public Task<SalesforceQueryExplanation> ExplainSoqlAsync(string soql, CancellationToken cancellationToken = default)
        => Unsupported<SalesforceQueryExplanation>("query plans (ExplainAsync)");

    public Task<TResult?> CallApexAsync<TResult>(HttpMethod method, string path, object? body = null, CancellationToken cancellationToken = default)
        => Unsupported<TResult?>("Apex REST");

    public Task CallApexAsync(HttpMethod method, string path, object? body = null, CancellationToken cancellationToken = default)
        => Unsupported<object?>("Apex REST");

    public Task<IReadOnlyList<SalesforceActionResult>> InvokeActionAsync(
        string action, IReadOnlyList<IReadOnlyDictionary<string, object?>> inputs, CancellationToken cancellationToken = default)
        => Unsupported<IReadOnlyList<SalesforceActionResult>>("Flows and invocable actions");

    // --- Records ---

    public Task<string> CreateAsync(string objectName, IReadOnlyDictionary<string, object?> fields, CancellationToken cancellationToken = default)
        => Run(() => Org.Insert(objectName, InMemorySalesforceOrg.ToNodes(fields)).Id);

    public Task UpdateAsync(string objectName, string id, IReadOnlyDictionary<string, object?> fields, CancellationToken cancellationToken = default)
        => Run(() => Org.Update(objectName, id, InMemorySalesforceOrg.ToNodes(fields), null));

    public Task DeleteAsync(string objectName, string id, CancellationToken cancellationToken = default)
        => Run(() => { Org.Existing(objectName, id); Org.Delete(id, null); return true; });

    public Task<SalesforceUpsertResult> UpsertAsync(
        string objectName, string externalIdField, string externalIdValue, IReadOnlyDictionary<string, object?> fields, CancellationToken cancellationToken = default)
        => Run(() =>
        {
            var (record, created) = Upsert(objectName, externalIdField, externalIdValue, InMemorySalesforceOrg.ToNodes(fields), null);
            return new SalesforceUpsertResult(record.Id, created);
        });

    public Task<IReadOnlyList<JsonElement>> RetrieveRecordsAsync(
        string objectName, IReadOnlyList<string> ids, IReadOnlyList<string> fields, CancellationToken cancellationToken = default)
    {
        lock (Org.Lock)
        {
            IReadOnlyList<JsonElement> records = ids.Select(id => Org.FindRecord(id) is { IsDeleted: false } record
                    ? Serialize(Fields(record, fields))
                    : JsonSerializer.SerializeToElement<object?>(null))
                .ToList();
            return Task.FromResult(records);
        }
    }

    public Task<IReadOnlyList<SalesforceRecordResult>> CreateRecordsAsync(
        IReadOnlyList<SalesforceNewRecord> records, bool allOrNone = true, CancellationToken cancellationToken = default)
        => Collection(records, allOrNone, r => Org.Insert(r.ObjectName, InMemorySalesforceOrg.ToNodes(r.Fields)).Id);

    public Task<IReadOnlyList<SalesforceRecordResult>> UpdateRecordsAsync(
        IReadOnlyList<SalesforceRecord> records, bool allOrNone = true, CancellationToken cancellationToken = default)
        => Collection(records, allOrNone, r => Org.Update(r.ObjectName, r.Id, InMemorySalesforceOrg.ToNodes(r.Fields), null).Id);

    public Task<IReadOnlyList<SalesforceRecordResult>> DeleteRecordsAsync(
        IReadOnlyList<string> ids, bool allOrNone = true, CancellationToken cancellationToken = default)
        => Collection(ids, allOrNone, id => { Org.Delete(id, null); return id; });

    public Task<IReadOnlyList<SalesforceCompositeSubresponse>> ExecuteCompositeAsync(
        IReadOnlyList<SalesforceCompositeSubrequest> subrequests, bool allOrNone = true, CancellationToken cancellationToken = default)
        => Task.FromResult(Composite(subrequests, allOrNone).Responses);

    public Task<SalesforceGraphResult> ExecuteGraphAsync(IReadOnlyList<SalesforceCompositeSubrequest> subrequests, CancellationToken cancellationToken = default)
    {
        if (subrequests.FirstOrDefault(r => r.Headers is { Count: > 0 }) is { } conditional)
        {
            // As Salesforce: "HttpHeaders are not supported in Graph API".
            return Task.FromException<SalesforceGraphResult>(new SalesforceApiException(System.Net.HttpStatusCode.BadRequest,
                [new SalesforceError("JSON_PARSER_ERROR", $"Found httpHeaders in subrequest with ref id {conditional.ReferenceId}. HttpHeaders are not supported in Graph API.")], null));
        }

        var (responses, succeeded) = Composite(subrequests, allOrNone: true);
        return Task.FromResult(new SalesforceGraphResult(succeeded, responses));
    }

    // --- Files: the content is the field's value (base64), as the REST API stores it. ---

    public Task<byte[]> DownloadBlobAsync(string blobUrl, CancellationToken cancellationToken = default)
    {
        var parts = blobUrl.TrimEnd('/').Split('/');
        return OpenContent(parts[^3], parts[^2], parts[^1]) is { } content
            ? Task.FromResult(content)
            : Task.FromException<byte[]>(new SalesforceApiException(System.Net.HttpStatusCode.NotFound, [new SalesforceError("NOT_FOUND", "The requested resource does not exist")], null));
    }

    public Task<Stream> OpenBlobAsync(string objectName, string id, string fieldName, CancellationToken cancellationToken = default)
        => OpenContent(objectName, id, fieldName) is { } content
            ? Task.FromResult<Stream>(new MemoryStream(content, writable: false))
            : Task.FromException<Stream>(new SalesforceApiException(System.Net.HttpStatusCode.NotFound, [new SalesforceError("NOT_FOUND", "The requested resource does not exist")], null));

    public Task<string> CreateWithBlobAsync(
        string objectName, IReadOnlyDictionary<string, object?> fields, string blobFieldName, Stream content, string fileName, CancellationToken cancellationToken = default)
    {
        var nodes = InMemorySalesforceOrg.ToNodes(fields);
        nodes[blobFieldName] = Convert.ToBase64String(ReadAll(content));
        return Run(() => Org.Insert(objectName, nodes).Id);
    }

    public Task UpdateWithBlobAsync(
        string objectName, string id, IReadOnlyDictionary<string, object?> fields, string blobFieldName, Stream content, string fileName,
        CancellationToken cancellationToken = default)
    {
        var nodes = InMemorySalesforceOrg.ToNodes(fields);
        nodes[blobFieldName] = Convert.ToBase64String(ReadAll(content));
        return Run(() => Org.Update(objectName, id, nodes, null));
    }

    private byte[]? OpenContent(string objectName, string id, string fieldName)
    {
        lock (Org.Lock)
        {
            return Org.FindRecord(id) is { IsDeleted: false } record && string.Equals(record.ObjectName, objectName, StringComparison.OrdinalIgnoreCase)
                                                             && record[fieldName]?.GetValue<string>() is { } base64
                ? Convert.FromBase64String(base64)
                : null;
        }
    }

    private static byte[] ReadAll(Stream content)
    {
        using var copy = new MemoryStream();
        content.CopyTo(copy);
        return copy.ToArray();
    }

    // --- Requests ---

    /// <summary>One request: under the org's lock, a failure as Salesforce's error.</summary>
    private Task<T> Run<T>(Func<T> write)
    {
        lock (Org.Lock)
        {
            var snapshot = Org.Snapshot();
            try
            {
                return Task.FromResult(write());
            }
            catch (InMemorySaveException e)
            {
                Org.Restore(snapshot);
                return Task.FromException<T>(new SalesforceApiException((System.Net.HttpStatusCode)e.Status, [new SalesforceError(e.ErrorCode, e.Message)], null));
            }
            catch
            {
                Org.Restore(snapshot);
                throw;
            }
        }
    }

    private Task<IReadOnlyList<SalesforceRecordResult>> Collection<T>(IReadOnlyList<T> items, bool allOrNone, Func<T, string> write)
    {
        lock (Org.Lock)
        {
            var snapshot = Org.Snapshot();
            var results = new List<SalesforceRecordResult>();
            foreach (var item in items)
            {
                try
                {
                    results.Add(new SalesforceRecordResult(write(item), true, []));
                }
                catch (InMemorySaveException e)
                {
                    results.Add(new SalesforceRecordResult(null, false, [new SalesforceError(e.ErrorCode, e.Message)]));
                }
                catch
                {
                    // Not Salesforce's failure (a rule that throws): nothing of the request stays.
                    Org.Restore(snapshot);
                    throw;
                }
            }

            if (allOrNone && results.Any(r => !r.IsSuccess))
            {
                Org.Restore(snapshot);
                results = results.Select(r => r.IsSuccess ? new SalesforceRecordResult(null, false, [new SalesforceError("ALL_OR_NONE_OPERATION_ROLLED_BACK", "Record rolled back because not all records were valid and the request was using AllOrNone header")]) : r).ToList();
            }

            return Task.FromResult<IReadOnlyList<SalesforceRecordResult>>(results);
        }
    }

    private (IReadOnlyList<SalesforceCompositeSubresponse> Responses, bool Succeeded) Composite(IReadOnlyList<SalesforceCompositeSubrequest> subrequests, bool allOrNone)
    {
        lock (Org.Lock)
        {
            var snapshot = Org.Snapshot();
            var results = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            var responses = new List<SalesforceCompositeSubresponse>();
            var failed = false;
            foreach (var request in subrequests)
            {
                if (failed && allOrNone)
                {
                    responses.Add(Error(request.ReferenceId, 400, "PROCESSING_HALTED", "The transaction was rolled back since another operation in the same transaction failed."));
                    continue;
                }

                try
                {
                    var (status, body) = Execute(request, results);
                    if (body is JsonObject result)
                    {
                        results[request.ReferenceId] = result;
                    }

                    responses.Add(new SalesforceCompositeSubresponse(request.ReferenceId, status, body == null ? default : Serialize(body)));
                }
                catch (InMemorySaveException e)
                {
                    failed = true;
                    responses.Add(Error(request.ReferenceId, e.Status, e.ErrorCode, e.Message));
                }
                catch
                {
                    Org.Restore(snapshot);
                    throw;
                }
            }

            if (failed && allOrNone)
            {
                Org.Restore(snapshot);

                // The operations before the failure were rolled back too.
                responses = responses.Select(r => r.IsSuccess
                        ? Error(r.ReferenceId, 400, "PROCESSING_HALTED", "The transaction was rolled back since another operation in the same transaction failed.")
                        : r)
                    .ToList();
            }

            return (responses, !failed);
        }
    }

    private (int Status, JsonNode? Body) Execute(SalesforceCompositeSubrequest request, Dictionary<string, JsonObject> results)
    {
        var url = Resolve(request.Url, results);
        var q = url.IndexOf('?');
        var query = q >= 0 ? url[(q + 1)..] : null;
        var path = (q >= 0 ? url[..q] : url).Trim('/');
        var segments = path.Split('/').Select(Uri.UnescapeDataString).ToArray();
        if (segments is not ["sobjects", var objectName, ..])
        {
            throw new InMemorySaveException(400, "NOT_SUPPORTED", $"The in-memory org doesn't handle '{request.Method} {request.Url}'.");
        }

        var fields = request.Body == null
            ? new Dictionary<string, JsonNode?>(StringComparer.OrdinalIgnoreCase)
            : Resolve(InMemorySalesforceOrg.ToNodes(ToDictionary(request.Body)), results);
        var ifUnmodifiedSince = request.Headers?.FirstOrDefault(h => string.Equals(h.Key, "If-Unmodified-Since", StringComparison.OrdinalIgnoreCase)).Value;

        switch (request.Method.ToUpperInvariant(), segments.Length)
        {
            case ("POST", 2):
                return (201, new JsonObject { ["id"] = Org.Insert(objectName, fields).Id, ["success"] = true, ["errors"] = new JsonArray() });

            case ("PATCH", 3):
                Org.Update(objectName, segments[2], fields, ifUnmodifiedSince);
                return (204, null);

            case ("PATCH", 4):
            {
                var (record, created) = Upsert(objectName, segments[2], segments[3], fields, ifUnmodifiedSince);
                return (created ? 201 : 200, new JsonObject { ["id"] = record.Id, ["success"] = true, ["created"] = created, ["errors"] = new JsonArray() });
            }

            case ("DELETE", 3):
                Org.Existing(objectName, segments[2]);
                Org.Delete(segments[2], ifUnmodifiedSince);
                return (204, null);

            case ("GET", 3):
            {
                var record = Org.Existing(objectName, segments[2]);
                var names = query?.Split('&').Select(p => p.Split('=', 2)).FirstOrDefault(p => p[0] == "fields")?[1].Split(',').Select(Uri.UnescapeDataString).ToList();
                return (200, Fields(record, names));
            }

            default:
                throw new InMemorySaveException(400, "NOT_SUPPORTED", $"The in-memory org doesn't handle '{request.Method} {request.Url}'.");
        }
    }

    private (InMemorySalesforceOrg.Record Record, bool Created) Upsert(
        string objectName, string externalIdField, string externalIdValue, Dictionary<string, JsonNode?> fields, string? ifUnmodifiedSince)
    {
        var matches = Org.RecordsOf(objectName, includeDeleted: false)
            .Where(r => string.Equals(r[externalIdField]?.ToString(), externalIdValue, StringComparison.OrdinalIgnoreCase))
            .ToList();
        switch (matches.Count)
        {
            case 0:
                // The body's value keeps its type (a number); the URL's text otherwise.
                if (!fields.ContainsKey(externalIdField) || fields[externalIdField] == null)
                {
                    fields[externalIdField] = externalIdValue;
                }

                return (Org.Insert(objectName, fields), true);
            case 1:
                return (Org.Update(objectName, matches[0].Id, fields, ifUnmodifiedSince), false);
            default:
                throw new InMemorySaveException(300, "MULTIPLE_CHOICES", $"More than one record has {externalIdField} '{externalIdValue}'.");
        }
    }

    private static JsonObject Fields(InMemorySalesforceOrg.Record record, IReadOnlyList<string>? names)
    {
        var result = new JsonObject { ["attributes"] = new JsonObject { ["type"] = record.ObjectName } };
        foreach (var name in names ?? record.Fields.Keys.ToList())
        {
            result[name] = record[name]?.DeepClone();
        }

        result["Id"] ??= record.Id;
        return result;
    }

    // @{referenceId.field}: an earlier operation's result in this request.
    private static string Resolve(string text, Dictionary<string, JsonObject> results)
        => Reference().Replace(text, m => results.TryGetValue(m.Groups["ref"].Value, out var result) && result[m.Groups["field"].Value] is { } value
            ? value.ToString()
            : throw new InMemorySaveException(400, "INVALID_REFERENCE", $"The reference {m.Value} doesn't match an earlier operation's result."));

    private static Dictionary<string, JsonNode?> Resolve(Dictionary<string, JsonNode?> fields, Dictionary<string, JsonObject> results)
    {
        foreach (var key in fields.Keys.ToList())
        {
            if (fields[key] is JsonValue value && value.GetValueKind() == JsonValueKind.String && value.GetValue<string>() is var text && text.Contains("@{", StringComparison.Ordinal))
            {
                fields[key] = Resolve(text, results);
            }
        }

        return fields;
    }

    private static IReadOnlyDictionary<string, object?> ToDictionary(object body)
        => body as IReadOnlyDictionary<string, object?>
           ?? JsonSerializer.SerializeToNode(body)?.AsObject().ToDictionary(p => p.Key, p => (object?)p.Value, StringComparer.OrdinalIgnoreCase)
           ?? new Dictionary<string, object?>();

    private static SalesforceCompositeSubresponse Error(string referenceId, int status, string code, string message)
        => new(referenceId, status, Serialize(new JsonArray(new JsonObject { ["errorCode"] = code, ["message"] = message })));

    internal static JsonElement Serialize(JsonNode node) => JsonSerializer.SerializeToElement(node);

    [GeneratedRegex(@"^SELECT Id, DeveloperName FROM RecordType WHERE SobjectType = '(?<object>[^']+)'", RegexOptions.IgnoreCase)]
    private static partial Regex RecordTypeQuery();

    [GeneratedRegex(@"^SELECT ContentDocumentId, ContentDocument\.Title, .* FROM ContentDocumentLink WHERE LinkedEntityId = '(?<id>\w+)'")]
    private static partial Regex FilesQuery();

    [GeneratedRegex(@"^SELECT Id, EventType, LogDate, Interval, LogFileLength, Sequence FROM EventLogFile( WHERE (?<filters>.+))? ORDER BY LogDate DESC, EventType, Sequence$")]
    private static partial Regex EventLogFilesQuery();

    [GeneratedRegex(@"^(?<field>EventType|Interval|LogDate) (?<op>=|>=|<) (?<value>\S+)$")]
    private static partial Regex EventLogFilter();

    [GeneratedRegex(@"^SELECT Id, Name, Type, LastViewedDate FROM RecentlyViewed WHERE LastViewedDate != null( AND Type = '(?<type>\w+)')? ORDER BY LastViewedDate DESC LIMIT (?<limit>\d+)$")]
    private static partial Regex RecentlyViewedQuery();

    [GeneratedRegex(@"@\{(?<ref>\w+)\.(?<field>\w+)\}")]
    private static partial Regex Reference();
}
