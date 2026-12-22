using System.Collections.Frozen;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sussman.Salesforce.Authentication;

namespace Sussman.Salesforce.Rest;

/// <remarks>Implemented by this library. Minor versions may add members; mock it rather than implementing it.</remarks>
public interface ISalesforceClient
{
    /// <summary>Executes a SOQL query and returns the first batch of results.</summary>
    Task<SalesforceQueryResult> ExecuteSoqlAsync(string soql, CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes a SOQL query that also returns deleted (Recycle Bin) and archived records, through <c>queryAll</c>.
    /// </summary>
    Task<SalesforceQueryResult> ExecuteSoqlIncludingDeletedAsync(string soql, CancellationToken cancellationToken = default);

    /// <summary>Gets an object's metadata: its fields and child relationships.</summary>
    Task<SalesforceObjectDescription> DescribeAsync(string objectName, CancellationToken cancellationToken = default);

    /// <summary>Lists the org's objects the API user can see (<c>sobjects</c>, the global describe).</summary>
    Task<IReadOnlyList<SalesforceObjectSummary>> DescribeGlobalAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes a SOSL search (<c>FIND {acme*} IN ALL FIELDS RETURNING Account(Id, Name)</c>) through the <c>search</c>
    /// resource. The result holds every record found (SOSL returns at most 2,000), and is never paged.
    /// </summary>
    Task<SalesforceQueryResult> SearchAsync(string sosl, CancellationToken cancellationToken = default);

    /// <summary>
    /// The org's limits (<c>limits</c> resource), e.g. <c>DailyApiRequests</c>, by name. Reading them doesn't count
    /// against the daily API request limit.
    /// </summary>
    Task<IReadOnlyDictionary<string, SalesforceOrgLimit>> GetLimitsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// How many records objects hold (<c>limits/recordCount</c>), by object name: the given ones, or every object with
    /// records. Salesforce refreshes these counts periodically, so they're approximate (for storage and limits, not logic).
    /// </summary>
    Task<IReadOnlyDictionary<string, long>> GetRecordCountsAsync(IReadOnlyList<string>? objectNames = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// The Ids of an object's records created or updated between <paramref name="start"/> and <paramref name="end"/>
    /// (<c>sobjects/{object}/updated</c>, for replication), at most 30 days back, to the minute. Resume the next sync from
    /// <see cref="SalesforceUpdatedRecords.LatestDateCovered"/>, which can be earlier than <paramref name="end"/>.
    /// </summary>
    Task<SalesforceUpdatedRecords> GetUpdatedAsync(string objectName, DateTimeOffset start, DateTimeOffset end, CancellationToken cancellationToken = default);

    /// <summary>
    /// An object's records deleted between <paramref name="start"/> and <paramref name="end"/>
    /// (<c>sobjects/{object}/deleted</c>): their Ids and deletion times, while in the Recycle Bin (about 15 days).
    /// </summary>
    Task<SalesforceDeletedRecords> GetDeletedAsync(string objectName, DateTimeOffset start, DateTimeOffset end, CancellationToken cancellationToken = default);

    /// <summary>
    /// How Salesforce would run a SOQL query, without running it (<c>query?explain=</c>): its plans, cheapest first,
    /// with whether each uses an index or scans the object, its relative cost and notes on unused filters.
    /// </summary>
    Task<SalesforceQueryExplanation> ExplainSoqlAsync(string soql, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records of an object whose name matches <paramref name="text"/> (at least 3 characters), as Salesforce's
    /// type-ahead suggests them (<c>search/suggestions</c>): up to <paramref name="limit"/> (5 by default), with their Id
    /// and name fields, most relevant first. Recently created records are suggested too.
    /// </summary>
    Task<SalesforceSuggestions> SuggestAsync(string objectName, string text, int? limit = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// The values of an object's picklist fields for a record type, as users see them (<c>ui-api/object-info/{object}/picklist-values/{recordType}</c>):
    /// labels in the API user's language, the record type's default, and which values a dependent picklist allows for
    /// each value of its controlling field. By field name; <paramref name="recordTypeId"/> is the master record type by default.
    /// </summary>
    Task<IReadOnlyDictionary<string, SalesforcePicklistField>> GetPicklistValuesAsync(string objectName, string? recordTypeId = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// The values of an object's picklist fields for a record type (see <see cref="GetPicklistValuesAsync(string, string?, CancellationToken)"/>),
    /// from the connection's <see cref="SalesforcePicklistCache"/> if they were read at most <paramref name="maxAge"/> ago:
    /// for forms that read them often. Cached by org, API version, user, object and record type; concurrent reads of the
    /// same values make one request. Clients that don't cache (e.g. an in-memory org) read them each time.
    /// </summary>
    Task<IReadOnlyDictionary<string, SalesforcePicklistField>> GetPicklistValuesAsync(string objectName, string? recordTypeId, TimeSpan maxAge, CancellationToken cancellationToken = default)
        => maxAge <= TimeSpan.Zero
            ? Task.FromException<IReadOnlyDictionary<string, SalesforcePicklistField>>(
                new ArgumentOutOfRangeException(nameof(maxAge), maxAge, "The maximum age must be positive."))
            : GetPicklistValuesAsync(objectName, recordTypeId, cancellationToken);

    /// <summary>An object's list views the API user can see (<c>sobjects/{object}/listviews</c>), with their Ids and developer names.</summary>
    Task<IReadOnlyList<SalesforceListView>> GetListViewsAsync(string objectName, CancellationToken cancellationToken = default);

    /// <summary>
    /// A list view's definition (<c>sobjects/{object}/listviews/{id}/describe</c>): the SOQL query it runs (its filters,
    /// scope and sort order, for the API user) and its columns.
    /// </summary>
    Task<SalesforceListViewDescription> DescribeListViewAsync(string objectName, string listViewId, CancellationToken cancellationToken = default);

    /// <summary>
    /// An object's record page layout, as the API user sees it (<c>sobjects/{object}/describe/layouts/{recordType}</c>): its
    /// sections and their fields, with which are required or read-only, when viewing and when editing a record. For
    /// <paramref name="recordTypeId"/>, or the API user's default record type.
    /// </summary>
    Task<SalesforceLayout> DescribeLayoutAsync(string objectName, string? recordTypeId = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// The quick actions on an object's records the API user can see (<c>sobjects/{object}/quickActions</c>): its own and
    /// the global ones on its layout, e.g. <c>LogACall</c>, <c>NewTask</c>. Actions the REST API doesn't offer (the Chatter
    /// publisher's <c>FeedItem.TextPost</c>, <c>FeedItem.PollPost</c>, ..., listed without resources) are left out.
    /// </summary>
    Task<IReadOnlyList<SalesforceQuickAction>> GetQuickActionsAsync(string objectName, CancellationToken cancellationToken = default);

    /// <summary>
    /// A quick action's definition (<c>.../quickActions/{name}/describe</c>): the object it creates or updates and its form's
    /// fields. <paramref name="actionName"/> is as <see cref="GetQuickActionsAsync"/> lists it: <c>NewTask</c> (global) or
    /// <c>Account.Update_Rating</c> (an object's).
    /// </summary>
    Task<SalesforceQuickActionDescription> DescribeQuickActionAsync(string actionName, CancellationToken cancellationToken = default);

    /// <summary>
    /// The values a quick action's form starts with (<c>.../quickActions/{name}/defaultValues/{contextId}</c>), by field: for
    /// the context record <paramref name="contextId"/> (e.g. <c>WhatId</c> set to an Account's Id for <c>LogACall</c>), or
    /// without one.
    /// </summary>
    Task<IReadOnlyDictionary<string, JsonElement>> GetQuickActionDefaultsAsync(string actionName, string? contextId = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs a quick action (<c>POST .../quickActions/{name}</c>) on the context record <paramref name="contextId"/> (required
    /// by an object's actions, e.g. <c>Account.Update_Rating</c>; optional for a global one), with the fields of <paramref name="record"/>, e.g. <c>Subject</c>
    /// for <c>LogACall</c>. Defaults aren't filled in: pass the ones wanted (see <see cref="GetQuickActionDefaultsAsync"/>).
    /// Returns the created or updated record's Id; an action Salesforce refuses fails the call with its error.
    /// </summary>
    Task<SalesforceQuickActionResult> InvokeQuickActionAsync(
        string actionName, string? contextId, IReadOnlyDictionary<string, object?> record, CancellationToken cancellationToken = default);

    /// <summary>The org's active approval processes the API user can see (<c>process/approvals</c>), by object.</summary>
    Task<IReadOnlyDictionary<string, IReadOnlyList<SalesforceApprovalProcess>>> GetApprovalProcessesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Submits records for approval, or approves or rejects their pending work items (<c>process/approvals</c>), as the
    /// API user: one result per request, in order. A request Salesforce refuses (no applicable process, a work item
    /// that isn't pending) fails the call with its error, e.g. <c>NO_APPLICABLE_PROCESS</c>.
    /// </summary>
    Task<IReadOnlyList<SalesforceApprovalResult>> ProcessApprovalsAsync(IReadOnlyList<SalesforceApprovalRequest> requests, CancellationToken cancellationToken = default);

    /// <summary>Fetches the next batch of a query using the <c>nextRecordsUrl</c> of a previous result.</summary>
    Task<SalesforceQueryResult> GetNextRecordsAsync(string nextRecordsUrl, CancellationToken cancellationToken = default);

    /// <summary>
    /// Downloads the content of a binary (base64) field. Queries return such fields as a URL, e.g.
    /// <c>/services/data/v67.0/sobjects/Attachment/00P.../Body</c>.
    /// </summary>
    Task<byte[]> DownloadBlobAsync(string blobUrl, CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens the content of a record's binary field (<c>sobjects/{Object}/{Id}/{Field}</c>, e.g. a ContentVersion's
    /// <c>VersionData</c>) as a stream, without loading it into memory. Dispose the stream to release the connection.
    /// Reading it throws an <see cref="IOException"/> when the connection breaks off, and a <see cref="TimeoutException"/> when nothing arrives
    /// for <c>Resilience.AttemptTimeout</c>.
    /// </summary>
    Task<Stream> OpenBlobAsync(string objectName, string id, string fieldName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a record whose binary field (e.g. ContentVersion's <c>VersionData</c>) is sent from a stream as a multipart
    /// request, which allows files up to 2 GB instead of what fits in a JSON request. Returns the new record's Id.
    /// </summary>
    Task<string> CreateWithBlobAsync(
        string objectName,
        IReadOnlyDictionary<string, object?> fields,
        string blobFieldName,
        Stream content,
        string fileName,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the content of an existing record's binary field (e.g. an Attachment's <c>Body</c>, a Document's) from a
    /// stream, as a multipart request, with <paramref name="fields"/> updated too. A ContentVersion's <c>VersionData</c> can't
    /// be replaced (Salesforce refuses it): a file's new content is a new ContentVersion of its ContentDocumentId.
    /// </summary>
    Task UpdateWithBlobAsync(
        string objectName,
        string id,
        IReadOnlyDictionary<string, object?> fields,
        string blobFieldName,
        Stream content,
        string fileName,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Calls an Apex REST endpoint (a class with <c>@RestResource(urlMapping='/orders/*')</c>), e.g.
    /// <c>CallApexAsync&lt;Order&gt;(HttpMethod.Get, "orders/42")</c>: <c>/services/apexrest/orders/42</c>, with
    /// <paramref name="body"/> sent as JSON (or as given, an <see cref="HttpContent"/>, which the call disposes). Returns the
    /// JSON response read as <typeparamref name="TResult"/>, or default for an empty one.
    /// </summary>
    Task<TResult?> CallApexAsync<TResult>(HttpMethod method, string path, object? body = null, CancellationToken cancellationToken = default);

    /// <summary>Calls an Apex REST endpoint whose response isn't read (see <see cref="CallApexAsync{TResult}"/>).</summary>
    Task CallApexAsync(HttpMethod method, string path, object? body = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs an invocable action once per input (up to 200 in one call): an autolaunched Flow (<c>custom/flow/My_Flow</c>),
    /// an <c>@InvocableMethod</c> Apex class (<c>custom/apex/MyClass</c>), or a standard action (<c>standard/chatterPost</c>).
    /// Returns one result per input, in order; failed inputs don't throw: check <see cref="SalesforceActionResult.IsSuccess"/>.
    /// </summary>
    Task<IReadOnlyList<SalesforceActionResult>> InvokeActionAsync(
        string action,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> inputs,
        CancellationToken cancellationToken = default);

    /// <summary>Creates a record and returns its new Salesforce ID.</summary>
    Task<string> CreateAsync(
        string objectName,
        IReadOnlyDictionary<string, object?> fields,
        CancellationToken cancellationToken = default);

    /// <summary>Updates the given fields of an existing record.</summary>
    Task UpdateAsync(
        string objectName,
        string id,
        IReadOnlyDictionary<string, object?> fields,
        CancellationToken cancellationToken = default);

    /// <summary>Deletes a record.</summary>
    Task DeleteAsync(string objectName, string id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates the record whose external Id field has the given value, or creates one if none matches.
    /// </summary>
    Task<SalesforceUpsertResult> UpsertAsync(
        string objectName,
        string externalIdField,
        string externalIdValue,
        IReadOnlyDictionary<string, object?> fields,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes a Composite Graph request: up to <see cref="SalesforceClient.MaxGraphNodes"/> operations in one graph,
    /// which Salesforce applies all-or-nothing. Operations can reference earlier ones with <c>@{referenceId.field}</c>.
    /// </summary>
    /// <returns>One result per subrequest, and whether the graph succeeded. Failed operations don't throw.</returns>
    Task<SalesforceGraphResult> ExecuteGraphAsync(
        IReadOnlyList<SalesforceCompositeSubrequest> subrequests,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates up to <see cref="SalesforceClient.MaxCollectionRecords"/> records in one sObject Collections call.
    /// </summary>
    /// <returns>One result per record, in request order, with the new Ids. Failed records don't throw; inspect the results.</returns>
    Task<IReadOnlyList<SalesforceRecordResult>> CreateRecordsAsync(
        IReadOnlyList<SalesforceNewRecord> records,
        bool allOrNone = true,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads fields of up to <see cref="SalesforceClient.MaxCollectionRecords"/> records of one object in one call.
    /// </summary>
    /// <returns>One record per Id, in request order; <see cref="JsonValueKind.Null"/> for records that don't exist.</returns>
    Task<IReadOnlyList<JsonElement>> RetrieveRecordsAsync(
        string objectName,
        IReadOnlyList<string> ids,
        IReadOnlyList<string> fields,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates up to <see cref="SalesforceClient.MaxCollectionRecords"/> records in one sObject Collections call.
    /// </summary>
    /// <returns>One result per record, in request order. Failed records don't throw; inspect the results.</returns>
    Task<IReadOnlyList<SalesforceRecordResult>> UpdateRecordsAsync(
        IReadOnlyList<SalesforceRecord> records,
        bool allOrNone = true,
        CancellationToken cancellationToken = default);

    /// <summary>Deletes up to <see cref="SalesforceClient.MaxCollectionRecords"/> records in one sObject Collections call.</summary>
    /// <returns>One result per record, in request order. Failed records don't throw; inspect the results.</returns>
    Task<IReadOnlyList<SalesforceRecordResult>> DeleteRecordsAsync(
        IReadOnlyList<string> ids,
        bool allOrNone = true,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes up to <see cref="SalesforceClient.MaxCompositeSubrequests"/> operations in one Composite API call.
    /// With <paramref name="allOrNone"/>, Salesforce rolls back every operation if any of them fails.
    /// </summary>
    /// <returns>One result per subrequest, in request order. Failed operations do not throw; inspect the results.</returns>
    Task<IReadOnlyList<SalesforceCompositeSubresponse>> ExecuteCompositeAsync(
        IReadOnlyList<SalesforceCompositeSubrequest> subrequests,
        bool allOrNone = true,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// <see cref="ISalesforceClient"/> backed by the Salesforce REST API. The <see cref="HttpClient"/> must have its
/// <see cref="HttpClient.BaseAddress"/> set to the versioned data endpoint
/// (e.g. <c>https://example.my.salesforce.com/services/data/v67.0/</c>) and must attach authentication.
/// </summary>
public sealed partial class SalesforceClient(HttpClient httpClient) : ISalesforceClient, ISalesforceSyncClient
{
    /// <summary>The Composite API's limit on subrequests per call.</summary>
    public const int MaxCompositeSubrequests = 25;

    /// <summary>The Composite Graph API's limit on operations per graph.</summary>
    public const int MaxGraphNodes = 500;

    /// <summary>
    /// The longest chain of operations in a graph that each reference the one before (<c>@{ref.id}</c>): 15, verified
    /// against an org (16 fail).
    /// </summary>
    public const int MaxGraphDepth = 15;

    /// <summary>The sObject Collections API's limit on records per call.</summary>
    public const int MaxCollectionRecords = 200;

    /// <inheritdoc />
    /// <remarks>
    /// Set it only when every handler of the <see cref="HttpClient"/> overrides <c>Send</c> (or doesn't override either
    /// method); otherwise synchronous EF Core calls run the asynchronous methods on the thread pool.
    /// </remarks>
    public bool SupportsSynchronousIO { get; init; }

    /// <summary>The user requests act for (see <see cref="ISalesforceUserContext"/>); <c>null</c> for the configured user.</summary>
    public ISalesforceUserContext? UserContext { get; init; }

    private static readonly JsonSerializerOptions SerializerOptions = SalesforceJson.Options(RestJsonContext.Default, new JsonSerializerOptions
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    });

    /// <summary>Responses, and Apex REST bodies (web defaults: case-insensitive names, camelCase).</summary>
    internal static readonly JsonSerializerOptions WebJson = SalesforceJson.Options(RestJsonContext.Default, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    public Task<SalesforceQueryResult> ExecuteSoqlAsync(string soql, CancellationToken cancellationToken = default)
        => GetQueryResultAsync(QueryUri("query", soql), sync: false, cancellationToken).AsTask();

    public SalesforceQueryResult ExecuteSoql(string soql, CancellationToken cancellationToken = default)
        => GetQueryResultAsync(QueryUri("query", soql), sync: true, cancellationToken).GetAwaiter().GetResult();

    public Task<SalesforceQueryResult> ExecuteSoqlIncludingDeletedAsync(string soql, CancellationToken cancellationToken = default)
        => GetQueryResultAsync(QueryUri("queryAll", soql), sync: false, cancellationToken).AsTask();

    public SalesforceQueryResult ExecuteSoqlIncludingDeleted(string soql, CancellationToken cancellationToken = default)
        => GetQueryResultAsync(QueryUri("queryAll", soql), sync: true, cancellationToken).GetAwaiter().GetResult();

    public Task<SalesforceQueryResult> SearchAsync(string sosl, CancellationToken cancellationToken = default)
        => SearchCoreAsync(sosl, sync: false, cancellationToken).AsTask();

    public SalesforceQueryResult Search(string sosl, CancellationToken cancellationToken = default)
        => SearchCoreAsync(sosl, sync: true, cancellationToken).GetAwaiter().GetResult();

    private async ValueTask<SalesforceQueryResult> SearchCoreAsync(string sosl, bool sync, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, QueryUri("search", sosl));
        using var response = await SendAsync(request, sync, cancellationToken).ConfigureAwait(false);

        var result = await ReadJsonAsync<SearchResponseDto>(response, sync, cancellationToken).ConfigureAwait(false)
                     ?? throw new SalesforceException("Received an empty search response from Salesforce.");
        var records = result.SearchRecords ?? [];
        return new SalesforceQueryResult(records.Count, true, null, records);
    }

    private sealed record SearchResponseDto(
        [property: JsonPropertyName("searchRecords")] IReadOnlyList<JsonElement>? SearchRecords);

    /// <summary>The most inputs one invocable action call takes.</summary>
    public const int MaxActionInputs = 200;

    public async Task<TResult?> CallApexAsync<TResult>(HttpMethod method, string path, object? body = null, CancellationToken cancellationToken = default)
    {
        // Resolved first: a result type a trimmed or AOT app has no metadata for fails before the request is sent (and applied).
        var resultType = WebJson.Info<TResult>();
        using var response = await SendApexAsync(method, path, body, cancellationToken).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        // As the body was written (web defaults): camelCase JSON binds to the same DTO.
        if (string.IsNullOrWhiteSpace(text))
        {
            return default;
        }

        try
        {
            return JsonSerializer.Deserialize(text, resultType);
        }
        catch (JsonException e)
        {
            throw new SalesforceException($"The Apex REST response couldn't be read as {typeof(TResult).Name}: {e.Message}", e);
        }
    }

    public async Task CallApexAsync(HttpMethod method, string path, object? body = null, CancellationToken cancellationToken = default)
    {
        using var _ = await SendApexAsync(method, path, body, cancellationToken).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendApexAsync(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        // Stays under /services/apexrest/: no absolute URL, no dot segments, backslashes or encoded dots in the path
        // (Uri normalizes all of them), and checked once more on the URL the request will use.
        var pathOnly = path.Split('?', 2)[0];
        var target = new Uri(
            httpClient.BaseAddress ?? throw new InvalidOperationException("The HttpClient used by SalesforceClient must have a BaseAddress."),
            "/services/apexrest/" + path.TrimStart('/'));
        if (path.Contains("://", StringComparison.Ordinal) || pathOnly.Contains('\\')
            || pathOnly.Contains("%2e", StringComparison.OrdinalIgnoreCase) || pathOnly.Split('/').Any(segment => segment is ".." or ".")
            || !target.AbsolutePath.StartsWith("/services/apexrest/", StringComparison.Ordinal))
        {
            throw new ArgumentException("The path is relative to /services/apexrest/, e.g. \"orders/42\".", nameof(path));
        }

        // Apex REST lives beside the versioned data API: /services/apexrest/...
        using var request = new HttpRequestMessage(method, target);
        if (body != null)
        {
            // Content as given (e.g. JSON a trimmed app serialized with its own metadata: the request owns and disposes it), or the body as JSON.
            request.Content = body as HttpContent ?? JsonContent.Create(body, WebJson.GetTypeInfo(body.GetType()));
        }

        return await SendAsync(request, sync: false, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SalesforceActionResult>> InvokeActionAsync(
        string action,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> inputs,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(action);
        ArgumentNullException.ThrowIfNull(inputs);
        if (inputs.Count is 0 or > MaxActionInputs)
        {
            throw new ArgumentException($"An invocable action takes between 1 and {MaxActionInputs} inputs, but {inputs.Count} were given.", nameof(inputs));
        }

        var segments = action.Trim('/').Split('/');
        if (segments.Length is < 2 or > 3
            || segments.Any(s => string.IsNullOrWhiteSpace(s) || s is "." or ".." || s.Contains('\\') || s.Contains('%')))
        {
            throw new ArgumentException(
                "The action is its type and name, e.g. \"custom/flow/My_Flow\", \"custom/apex/MyClass\" or \"standard/chatterPost\".", nameof(action));
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "actions/" + string.Join('/', segments.Select(EscapeSegment)))
        {
            Content = JsonContent.Create(new Dictionary<string, object> { ["inputs"] = inputs }, WebJson.Info<Dictionary<string, object>>())
        };
        try
        {
            using var response = await SendAsync(request, sync: false, cancellationToken).ConfigureAwait(false);
            var results = await ReadJsonAsync<List<ActionResultDto>>(response, sync: false, cancellationToken).ConfigureAwait(false)
                          ?? throw new SalesforceException("Received an empty invocable action response from Salesforce.");
            return results.Select(ActionResult).ToList();
        }
        catch (SalesforceApiException e) when (e.StatusCode == System.Net.HttpStatusCode.BadRequest && ActionResults(e.RawBody) is { } failed)
        {
            // Inputs that failed come back as a 400 with each input's result: report them as results, like partial failures.
            return failed;
        }
    }

    /// <summary>A body of per-input action results (each with <c>isSuccess</c>), or null.</summary>
    private static List<SalesforceActionResult>? ActionResults(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Array && document.RootElement.GetArrayLength() > 0
                   && document.RootElement.EnumerateArray().All(r => r.ValueKind == JsonValueKind.Object && r.TryGetProperty("isSuccess", out _))
                ? document.RootElement.Deserialize(WebJson.Info<List<ActionResultDto>>())?.Select(ActionResult).ToList()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static SalesforceActionResult ActionResult(ActionResultDto result)
        => new(result.ActionName, result.IsSuccess, Errors(result.Errors), result.OutputValues);

    private sealed record ActionResultDto(
        [property: JsonPropertyName("actionName")] string? ActionName,
        [property: JsonPropertyName("isSuccess")] bool IsSuccess,
        [property: JsonPropertyName("errors")] IReadOnlyList<ResultErrorDto>? Errors,
        [property: JsonPropertyName("outputValues")] IReadOnlyDictionary<string, JsonElement>? OutputValues);

    public Task<SalesforceUpdatedRecords> GetUpdatedAsync(string objectName, DateTimeOffset start, DateTimeOffset end, CancellationToken cancellationToken = default)
        => GetReplicationAsync<SalesforceUpdatedRecords>(objectName, "updated", start, end, cancellationToken);

    public Task<SalesforceDeletedRecords> GetDeletedAsync(string objectName, DateTimeOffset start, DateTimeOffset end, CancellationToken cancellationToken = default)
        => GetReplicationAsync<SalesforceDeletedRecords>(objectName, "deleted", start, end, cancellationToken);

    private async Task<T> GetReplicationAsync<T>(string objectName, string resource, DateTimeOffset start, DateTimeOffset end, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objectName);
        if (end <= start)
        {
            throw new ArgumentException($"The window's end ({end:O}) must be after its start ({start:O}).", nameof(end));
        }

        static string Format(DateTimeOffset value) => Uri.EscapeDataString(value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture));
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"sobjects/{Uri.EscapeDataString(objectName)}/{resource}/?start={Format(start)}&end={Format(end)}");
        using var response = await SendAsync(request, sync: false, cancellationToken).ConfigureAwait(false);
        return await ReadJsonAsync<T>(response, sync: false, cancellationToken).ConfigureAwait(false)
               ?? throw new SalesforceException($"Received an empty {resource} records response from Salesforce.");
    }

    /// <summary>The Id of an object's master record type (every object has one, even without record types).</summary>
    public const string MasterRecordTypeId = "012000000000000AAA";

    /// <summary>
    /// The cache of <see cref="GetPicklistValuesAsync(string, string?, TimeSpan, CancellationToken)"/>: the connection's
    /// (<c>AddRestClient()</c> sets it), or one of this client's own.
    /// </summary>
    /// <remarks>
    /// Entries are keyed by <see cref="UserContext"/>'s user (or the configured user without one). Set it only on a client
    /// whose requests act as that user: one whose <see cref="HttpClient"/> authenticates per user some other way (its own
    /// handler) must not cache, or must have a cache per user. A client built by hand without a <see cref="UserContext"/>
    /// or a cache set here doesn't cache, as its handler may authenticate per user.
    /// </remarks>
    public SalesforcePicklistCache PicklistCache
    {
        get => _picklistCache ?? LazyInitializer.EnsureInitialized(ref _ownPicklistCache, static () => new SalesforcePicklistCache());
        init => _picklistCache = value ?? throw new ArgumentNullException(nameof(value));
    }

    private readonly SalesforcePicklistCache? _picklistCache;
    private SalesforcePicklistCache? _ownPicklistCache;

    public async Task<IReadOnlyDictionary<string, SalesforcePicklistField>> GetPicklistValuesAsync(string objectName, string? recordTypeId = null, CancellationToken cancellationToken = default)
    {
        ValidatePicklistArguments(objectName, recordTypeId);
        return await ReadPicklistValuesAsync(objectName, recordTypeId, UserContext, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyDictionary<string, SalesforcePicklistField>> GetPicklistValuesAsync(string objectName, string? recordTypeId, TimeSpan maxAge, CancellationToken cancellationToken = default)
    {
        ValidatePicklistArguments(objectName, recordTypeId);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxAge, TimeSpan.Zero);

        // Who the requests act as isn't known for a client built by hand without a user context or a cache (its own
        // handler may authenticate per user): not cached.
        if (UserContext == null && _picklistCache == null)
        {
            return await ReadPicklistValuesAsync(objectName, recordTypeId, null, cancellationToken).ConfigureAwait(false);
        }

        // The user is read once: the shared read (which outlives its callers) acts as them on every attempt, even after
        // the request that started it ended.
        var user = UserContext == null ? null : await PinnedUser.ResolveAsync(UserContext, cancellationToken).ConfigureAwait(false);

        // The values depend on the org and API version (the base address), the user (labels in their language, the
        // fields they can see), the object and the record type.
        var key = new SalesforcePicklistCache.Key(httpClient.BaseAddress?.AbsoluteUri ?? "", user?.Key ?? "", objectName, recordTypeId ?? MasterRecordTypeId);
        return await PicklistCache.GetOrReadAsync(key, maxAge, () => ReadPicklistValuesAsync(objectName, recordTypeId, user, CancellationToken.None), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// A user context's user, read once (its own token, else its username; neither: the configured user), as
    /// <see cref="Sussman.Salesforce.Authentication.SalesforceTokenProvider"/> picks them.
    /// </summary>
    private sealed class PinnedUser(string? username, SalesforceToken? token, string key) : ISalesforceUserContext
    {
        public string? Username => username;

        public string Key => key;

        public ValueTask<SalesforceToken?> GetAccessTokenAsync(CancellationToken cancellationToken) => ValueTask.FromResult(token);

        public static async ValueTask<PinnedUser> ResolveAsync(ISalesforceUserContext context, CancellationToken cancellationToken)
        {
            if (await context.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false) is { } token)
            {
                // The identity URL names the org and user; without it, the token itself (hashed: never kept as is).
                return new PinnedUser(null, token, token.Id is { Length: > 0 } id
                    ? "id:" + id
                    : "token:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token.AccessToken))));
            }

            // Usernames are case-insensitive.
            return context.Username is { Length: > 0 } username
                ? new PinnedUser(username, null, "user:" + username.ToLowerInvariant())
                : new PinnedUser(null, null, "");
        }
    }

    private static void ValidatePicklistArguments(string objectName, string? recordTypeId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objectName);
        if (recordTypeId != null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(recordTypeId);
        }
    }

    private async Task<IReadOnlyDictionary<string, SalesforcePicklistField>> ReadPicklistValuesAsync(
        string objectName, string? recordTypeId, ISalesforceUserContext? user, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"ui-api/object-info/{EscapeSegment(objectName)}/picklist-values/{EscapeSegment(recordTypeId ?? MasterRecordTypeId)}");
        using var response = await SalesforceHttp.SendAsync(httpClient, request, user, sync: false, cancellationToken).ConfigureAwait(false);
        var result = await ReadJsonAsync<PicklistValuesDto>(response, sync: false, cancellationToken).ConfigureAwait(false);
        // Read-only throughout, so that cached values can be shared.
        return (result?.PicklistFieldValues ?? []).ToFrozenDictionary(
            f => f.Key,
            f => new SalesforcePicklistField(
                f.Key,
                Array.AsReadOnly(f.Value.Values?.Select(v => new SalesforcePicklistEntry(v.Value, v.Label ?? v.Value, Array.AsReadOnly(v.ValidFor?.ToArray() ?? []))).ToArray() ?? []),
                f.Value.DefaultValue?.Value,
                (f.Value.ControllerValues ?? []).ToFrozenDictionary()),
            StringComparer.OrdinalIgnoreCase);
    }

    private sealed record PicklistValuesDto(
        [property: JsonPropertyName("picklistFieldValues")] Dictionary<string, PicklistFieldDto>? PicklistFieldValues);

    private sealed record PicklistFieldDto(
        [property: JsonPropertyName("values")] IReadOnlyList<PicklistValueDto>? Values,
        [property: JsonPropertyName("defaultValue")] PicklistValueDto? DefaultValue,
        [property: JsonPropertyName("controllerValues")] Dictionary<string, int>? ControllerValues);

    private sealed record PicklistValueDto(
        [property: JsonPropertyName("value")] string Value,
        [property: JsonPropertyName("label")] string? Label,
        [property: JsonPropertyName("validFor")] IReadOnlyList<int>? ValidFor);

    public async Task<SalesforceSuggestions> SuggestAsync(string objectName, string text, int? limit = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objectName);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (limit is < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), limit, "The limit must be at least 1.");
        }

        var uri = $"search/suggestions?q={Uri.EscapeDataString(text)}&sobject={Uri.EscapeDataString(objectName)}"
                  + (limit is { } max ? $"&limit={max}" : "");
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await SendAsync(request, sync: false, cancellationToken).ConfigureAwait(false);
        return await ReadJsonAsync<SalesforceSuggestions>(response, sync: false, cancellationToken).ConfigureAwait(false)
               ?? throw new SalesforceException("Received an empty suggestions response from Salesforce.");
    }

    public async Task<SalesforceQueryExplanation> ExplainSoqlAsync(string soql, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(soql);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"query?explain={Uri.EscapeDataString(soql)}");
        using var response = await SendAsync(request, sync: false, cancellationToken).ConfigureAwait(false);
        return await ReadJsonAsync<SalesforceQueryExplanation>(response, sync: false, cancellationToken).ConfigureAwait(false)
               ?? throw new SalesforceException("Received an empty query plan from Salesforce.");
    }

    public async Task<IReadOnlyDictionary<string, SalesforceOrgLimit>> GetLimitsAsync(CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "limits");
        using var response = await SendAsync(request, sync: false, cancellationToken).ConfigureAwait(false);
        return await ReadJsonAsync<Dictionary<string, SalesforceOrgLimit>>(response, sync: false, cancellationToken).ConfigureAwait(false)
               ?? throw new SalesforceException("Received an empty limits response from Salesforce.");
    }

    public async Task<IReadOnlyList<SalesforceListView>> GetListViewsAsync(string objectName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objectName);
        var views = new List<SalesforceListView>();
        string? uri = $"sobjects/{EscapeSegment(objectName)}/listviews";
        while (uri != null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            using var response = await SendAsync(request, sync: false, cancellationToken).ConfigureAwait(false);
            var page = await ReadJsonAsync<ListViewsDto>(response, sync: false, cancellationToken).ConfigureAwait(false);
            views.AddRange(page?.ListViews ?? []);

            // Server-relative, as a query's nextRecordsUrl; a page that adds nothing, or points back to itself, ends it.
            uri = page is { Done: false, NextRecordsUrl: { Length: > 0 } next, ListViews.Count: > 0 } && next != uri ? next : null;
        }

        return views;
    }

    private sealed record ListViewsDto(
        [property: JsonPropertyName("done")] bool Done,
        [property: JsonPropertyName("nextRecordsUrl")] string? NextRecordsUrl,
        [property: JsonPropertyName("listviews")] IReadOnlyList<SalesforceListView>? ListViews);

    public async Task<SalesforceListViewDescription> DescribeListViewAsync(string objectName, string listViewId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objectName);
        ArgumentException.ThrowIfNullOrWhiteSpace(listViewId);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"sobjects/{EscapeSegment(objectName)}/listviews/{EscapeSegment(listViewId)}/describe");
        using var response = await SendAsync(request, sync: false, cancellationToken).ConfigureAwait(false);
        return await ReadJsonAsync<SalesforceListViewDescription>(response, sync: false, cancellationToken).ConfigureAwait(false)
               ?? throw new SalesforceException($"Received an empty description of list view '{listViewId}' from Salesforce.");
    }

    public async Task<IReadOnlyDictionary<string, IReadOnlyList<SalesforceApprovalProcess>>> GetApprovalProcessesAsync(CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "process/approvals/");
        using var response = await SendAsync(request, sync: false, cancellationToken).ConfigureAwait(false);
        var result = await ReadJsonAsync<ApprovalProcessesDto>(response, sync: false, cancellationToken).ConfigureAwait(false);
        return (result?.Approvals ?? []).ToDictionary(p => p.Key, p => (IReadOnlyList<SalesforceApprovalProcess>)p.Value, StringComparer.OrdinalIgnoreCase);
    }

    private sealed record ApprovalProcessesDto(
        [property: JsonPropertyName("approvals")] Dictionary<string, List<SalesforceApprovalProcess>>? Approvals);

    public async Task<IReadOnlyList<SalesforceApprovalResult>> ProcessApprovalsAsync(IReadOnlyList<SalesforceApprovalRequest> requests, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requests);
        if (requests.Count == 0)
        {
            return [];
        }

        var payload = new ApprovalRequestsDto(requests.Select(r =>
        {
            if (r is null)
            {
                throw new ArgumentException("An approval request is null.", nameof(requests));
            }

            ArgumentException.ThrowIfNullOrWhiteSpace(r.ContextId, nameof(requests));
            return new ApprovalRequestDto(
                r.Action.ToString(), r.ContextId, r.Comments, r.NextApproverIds is { Count: > 0 } approvers ? approvers : null, r.ProcessDefinitionNameOrId, r.SkipEntryCriteria);
        }).ToList());

        // A POST: never retried (a lost response may have submitted or approved already). Fields not given aren't sent.
        using var request = new HttpRequestMessage(HttpMethod.Post, "process/approvals/")
        {
            Content = JsonContent.Create(payload, ApprovalSerializerOptions.Info<ApprovalRequestsDto>())
        };
        using var response = await SendAsync(request, sync: false, cancellationToken).ConfigureAwait(false);
        var results = await ReadJsonAsync<List<ApprovalResultDto>>(response, sync: false, cancellationToken).ConfigureAwait(false) ?? [];
        if (results.Count != requests.Count)
        {
            throw new SalesforceException($"Salesforce returned {results.Count} approval results for {requests.Count} requests.");
        }

        return results.Select(r => new SalesforceApprovalResult
        {
            IsSuccess = r.Success,
            EntityId = r.EntityId,
            InstanceId = r.InstanceId,
            InstanceStatus = r.InstanceStatus,
            NewWorkitemIds = r.NewWorkitemIds ?? [],
            ActorIds = r.ActorIds ?? [],
            Errors = Errors(r.Errors)
        }).ToList();
    }

    private static readonly JsonSerializerOptions ApprovalSerializerOptions = SalesforceJson.Options(
        RestJsonContext.Default, new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull });

    private sealed record ApprovalRequestsDto([property: JsonPropertyName("requests")] IReadOnlyList<ApprovalRequestDto> Requests);

    private sealed record ApprovalRequestDto(
        [property: JsonPropertyName("actionType")] string ActionType,
        [property: JsonPropertyName("contextId")] string ContextId,
        [property: JsonPropertyName("comments")] string? Comments,
        [property: JsonPropertyName("nextApproverIds")] IReadOnlyList<string>? NextApproverIds,
        [property: JsonPropertyName("processDefinitionNameOrId")] string? ProcessDefinitionNameOrId,
        [property: JsonPropertyName("skipEntryCriteria")] bool? SkipEntryCriteria);

    private sealed record ApprovalResultDto(
        [property: JsonPropertyName("success")] bool Success,
        [property: JsonPropertyName("entityId")] string? EntityId,
        [property: JsonPropertyName("instanceId")] string? InstanceId,
        [property: JsonPropertyName("instanceStatus")] string? InstanceStatus,
        [property: JsonPropertyName("newWorkitemIds")] IReadOnlyList<string>? NewWorkitemIds,
        [property: JsonPropertyName("actorIds")] IReadOnlyList<string>? ActorIds,
        [property: JsonPropertyName("errors")] IReadOnlyList<ResultErrorDto>? Errors);

    /// <summary>
    /// The errors of a result (an action's, an approval's, ...), which name their code <c>statusCode</c> where a failed
    /// request's name it <c>errorCode</c>; none if there's no list.
    /// </summary>
    private static List<SalesforceError> Errors(IReadOnlyList<ResultErrorDto>? errors)
        => errors?.Select(e => new SalesforceError(e.ErrorCode ?? e.StatusCode, e.Message, e.Fields)).ToList() ?? [];

    private sealed record ResultErrorDto(
        [property: JsonPropertyName("statusCode")] string? StatusCode,
        [property: JsonPropertyName("errorCode")] string? ErrorCode,
        [property: JsonPropertyName("message")] string? Message,
        [property: JsonPropertyName("fields")] IReadOnlyList<string>? Fields);

    public async Task<IReadOnlyDictionary<string, long>> GetRecordCountsAsync(IReadOnlyList<string>? objectNames = null, CancellationToken cancellationToken = default)
    {
        var uri = "limits/recordCount";
        if (objectNames != null)
        {
            if (objectNames.Count == 0 || objectNames.Any(string.IsNullOrWhiteSpace))
            {
                throw new ArgumentException("Name the objects to count (or pass null for all).", nameof(objectNames));
            }

            uri += "?sObjects=" + string.Join(",", objectNames.Select(Uri.EscapeDataString));
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await SendAsync(request, sync: false, cancellationToken).ConfigureAwait(false);
        var result = await ReadJsonAsync<RecordCountsDto>(response, sync: false, cancellationToken).ConfigureAwait(false);
        var counts = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var count in result?.SObjects ?? [])
        {
            if (count.Name is { Length: > 0 } name)
            {
                counts[name] = count.Count;
            }
        }

        return counts;
    }

    private sealed record RecordCountsDto([property: JsonPropertyName("sObjects")] IReadOnlyList<RecordCountDto>? SObjects);

    private sealed record RecordCountDto([property: JsonPropertyName("name")] string? Name, [property: JsonPropertyName("count")] long Count);

    // nextRecordsUrl is server-relative, e.g. "/services/data/v67.0/query/01gXX-2000".
    public Task<SalesforceQueryResult> GetNextRecordsAsync(string nextRecordsUrl, CancellationToken cancellationToken = default)
        => GetQueryResultAsync(NotBlank(nextRecordsUrl), sync: false, cancellationToken).AsTask();

    public SalesforceQueryResult GetNextRecords(string nextRecordsUrl, CancellationToken cancellationToken = default)
        => GetQueryResultAsync(NotBlank(nextRecordsUrl), sync: true, cancellationToken).GetAwaiter().GetResult();

    private static string QueryUri(string resource, string soql)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(soql);
        return $"{resource}?q={Uri.EscapeDataString(soql)}";
    }

    private static string NotBlank(string value, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(value))] string? name = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, name);
        return value;
    }

    public Task<byte[]> DownloadBlobAsync(string blobUrl, CancellationToken cancellationToken = default)
        => DownloadBlobCoreAsync(blobUrl, sync: false, cancellationToken).AsTask();

    public byte[] DownloadBlob(string blobUrl, CancellationToken cancellationToken = default)
        => DownloadBlobCoreAsync(blobUrl, sync: true, cancellationToken).GetAwaiter().GetResult();

    private async ValueTask<byte[]> DownloadBlobCoreAsync(string blobUrl, bool sync, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(blobUrl);

        using var request = new HttpRequestMessage(HttpMethod.Get, blobUrl);
        // Read as it arrives: a large file may take longer than a request's timeout.
        using var response = await SendAsync(request, sync, cancellationToken, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        try
        {
            if (sync)
            {
                // A synchronous read takes no token: disposing the response ends it.
                using var registration = cancellationToken.UnsafeRegister(static r => ((HttpResponseMessage)r!).Dispose(), response);
                using var stream = response.Content.ReadAsStream(cancellationToken);
                stream.CopyTo(buffer);
            }
            else
            {
                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (sync && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException("Reading the response was canceled.", e, cancellationToken);
        }
        catch (IOException e)
        {
            throw SalesforceResponseBodyHandler.BrokenOff(e);
        }

        // Disposed, it may look like its end.
        cancellationToken.ThrowIfCancellationRequested();
        return buffer.ToArray();
    }

    public async Task<Stream> OpenBlobAsync(string objectName, string id, string fieldName, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get, $"sobjects/{EscapeSegment(objectName)}/{EscapeSegment(id)}/{EscapeSegment(fieldName)}");
        var response = await SendAsync(request, sync: false, cancellationToken, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        try
        {
            return new ResponseStream(await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), response);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    public async Task<string> CreateWithBlobAsync(
        string objectName,
        IReadOnlyDictionary<string, object?> fields,
        string blobFieldName,
        Stream content,
        string fileName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objectName);
        using var request = BlobRequest(HttpMethod.Post, $"sobjects/{EscapeSegment(objectName)}/", objectName, fields, blobFieldName, content, fileName);
        using var response = await SendAsync(request, sync: false, cancellationToken).ConfigureAwait(false);

        var result = await ReadJsonAsync<SalesforceSaveResult>(response, sync: false, cancellationToken).ConfigureAwait(false)
                     ?? throw new SalesforceException("Received an empty response from Salesforce when creating a record.");

        return result is { Success: true, Id: { Length: > 0 } id }
            ? id
            : throw new SalesforceApiException(null, result.Errors ?? []);
    }

    public async Task UpdateWithBlobAsync(
        string objectName,
        string id,
        IReadOnlyDictionary<string, object?> fields,
        string blobFieldName,
        Stream content,
        string fileName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objectName);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        using var request = BlobRequest(
            HttpMethod.Patch, $"sobjects/{EscapeSegment(objectName)}/{EscapeSegment(id)}", objectName, fields, blobFieldName, content, fileName);
        using var response = await SendAsync(request, sync: false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// A multipart request: the record's fields as JSON (in a part named after the object: <c>entity_content</c> for
    /// ContentVersion), then the file.
    /// </summary>
    private static HttpRequestMessage BlobRequest(
        HttpMethod method, string path, string objectName, IReadOnlyDictionary<string, object?> fields, string blobFieldName, Stream content, string fileName)
    {
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentException.ThrowIfNullOrWhiteSpace(blobFieldName);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

        var entityPart = objectName.Equals("ContentVersion", StringComparison.OrdinalIgnoreCase)
            ? "entity_content"
            : "entity_" + objectName.ToLowerInvariant();
        var multipart = new MultipartFormDataContent("salesforce-" + Guid.NewGuid().ToString("N"))
        {
            { JsonContent.Create(fields, SerializerOptions.Info<IReadOnlyDictionary<string, object?>>()), entityPart },
        };

        // The caller owns the stream: disposing the request mustn't dispose it.
        var file = new StreamContent(new NonDisposingStream(content));
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        multipart.Add(file, blobFieldName, fileName);

        var request = new HttpRequestMessage(method, path) { Content = multipart };

        // The stream can only be sent once: neither authentication (after a 401) nor the retry policy may resend it.
        request.Options.Set(SalesforceRequestOptions.NotReplayable, true);
        return request;
    }

    /// <summary>A caller's stream, read by a request without being disposed with it.</summary>
    private sealed class NonDisposingStream(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => inner.Read(buffer);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => inner.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A response's content stream that disposes the response with it.</summary>
    private sealed class ResponseStream(Stream inner, HttpResponseMessage response) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;

        // The content's size, from Content-Length (the network stream itself has no length).
        public override long Length => response.Content.Headers.ContentLength
                                       ?? throw new NotSupportedException("Salesforce didn't send the content's length.");
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => inner.Read(buffer);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => inner.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                response.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    public async Task<string> CreateAsync(
        string objectName,
        IReadOnlyDictionary<string, object?> fields,
        CancellationToken cancellationToken = default)
    {
        const bool sync = false;
        using var request = new HttpRequestMessage(HttpMethod.Post, $"sobjects/{EscapeSegment(objectName)}/")
        {
            Content = JsonContent.Create(fields, SerializerOptions.Info<IReadOnlyDictionary<string, object?>>())
        };

        using var response = await SendAsync(request, sync, cancellationToken).ConfigureAwait(false);

        var result = await ReadJsonAsync<SalesforceSaveResult>(response, sync, cancellationToken).ConfigureAwait(false)
                     ?? throw new SalesforceException("Received an empty response from Salesforce when creating a record.");

        if (!result.Success || string.IsNullOrEmpty(result.Id))
        {
            throw new SalesforceApiException(null, result.Errors ?? []);
        }

        return result.Id;
    }

    public async Task UpdateAsync(
        string objectName,
        string id,
        IReadOnlyDictionary<string, object?> fields,
        CancellationToken cancellationToken = default)
    {
        const bool sync = false;
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        using var request = new HttpRequestMessage(HttpMethod.Patch, $"sobjects/{EscapeSegment(objectName)}/{EscapeSegment(id)}")
        {
            Content = JsonContent.Create(fields, SerializerOptions.Info<IReadOnlyDictionary<string, object?>>())
        };

        using var _ = await SendAsync(request, sync, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SalesforceUpsertResult> UpsertAsync(
        string objectName,
        string externalIdField,
        string externalIdValue,
        IReadOnlyDictionary<string, object?> fields,
        CancellationToken cancellationToken = default)
    {
        const bool sync = false;
        ArgumentException.ThrowIfNullOrWhiteSpace(externalIdValue);

        using var request = new HttpRequestMessage(
            HttpMethod.Patch,
            $"sobjects/{EscapeSegment(objectName)}/{EscapeSegment(externalIdField)}/{EscapeSegment(externalIdValue)}")
        {
            Content = JsonContent.Create(fields, SerializerOptions.Info<IReadOnlyDictionary<string, object?>>())
        };

        using var response = await SendAsync(request, sync, cancellationToken).ConfigureAwait(false);

        // 201 Created or 200 OK, both with { id, success, created } (API version 46.0 and later).
        var result = await ReadJsonAsync<SalesforceSaveResult>(response, sync, cancellationToken).ConfigureAwait(false);
        if (result is not { Success: true, Id.Length: > 0 })
        {
            throw new SalesforceApiException(null, result?.Errors ?? []);
        }

        return new SalesforceUpsertResult(result.Id, result.Created ?? response.StatusCode == System.Net.HttpStatusCode.Created);
    }

    public async Task DeleteAsync(string objectName, string id, CancellationToken cancellationToken = default)
    {
        const bool sync = false;
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        using var request = new HttpRequestMessage(HttpMethod.Delete, $"sobjects/{EscapeSegment(objectName)}/{EscapeSegment(id)}");
        using var _ = await SendAsync(request, sync, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SalesforceObjectDescription> DescribeAsync(string objectName, CancellationToken cancellationToken = default)
    {
        const bool sync = false;
        using var request = new HttpRequestMessage(HttpMethod.Get, $"sobjects/{EscapeSegment(objectName)}/describe");
        HttpResponseMessage response;
        try
        {
            response = await SendAsync(request, sync, cancellationToken).ConfigureAwait(false);
        }
        catch (SalesforceApiException e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            // Salesforce only says that "the requested resource" doesn't exist.
            throw new SalesforceApiException(e.StatusCode, e.Errors, e.RawBody,
                $"The org has no object '{objectName}', or the API user can't see it: check the API name (custom objects end in __c) and the user's object permissions.", e);
        }

        using var disposable = response;
        return await ReadJsonAsync<SalesforceObjectDescription>(response, sync, cancellationToken).ConfigureAwait(false)
               ?? throw new SalesforceException($"Received an empty description of '{objectName}' from Salesforce.");
    }

    public async Task<IReadOnlyList<SalesforceObjectSummary>> DescribeGlobalAsync(CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "sobjects");
        using var response = await SendAsync(request, sync: false, cancellationToken).ConfigureAwait(false);
        return (await ReadJsonAsync<GlobalDescribe>(response, sync: false, cancellationToken).ConfigureAwait(false))?.SObjects
               ?? throw new SalesforceException("Received an empty global describe from Salesforce.");
    }

    private sealed record GlobalDescribe([property: JsonPropertyName("sobjects")] IReadOnlyList<SalesforceObjectSummary> SObjects);

    public Task<SalesforceGraphResult> ExecuteGraphAsync(IReadOnlyList<SalesforceCompositeSubrequest> subrequests, CancellationToken cancellationToken = default)
        => ExecuteGraphCoreAsync(subrequests, sync: false, cancellationToken).AsTask();

    public SalesforceGraphResult ExecuteGraph(IReadOnlyList<SalesforceCompositeSubrequest> subrequests, CancellationToken cancellationToken = default)
        => ExecuteGraphCoreAsync(subrequests, sync: true, cancellationToken).GetAwaiter().GetResult();

    private async ValueTask<SalesforceGraphResult> ExecuteGraphCoreAsync(IReadOnlyList<SalesforceCompositeSubrequest> subrequests, bool sync, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subrequests);
        if (subrequests.Count is 0 or > MaxGraphNodes)
        {
            throw new ArgumentException(
                $"A composite graph must contain between 1 and {MaxGraphNodes} operations, but {subrequests.Count} were given.",
                nameof(subrequests));
        }

        var payload = new GraphRequestDto([new GraphDto("graph0", ToDtos(subrequests))]);
        using var request = new HttpRequestMessage(HttpMethod.Post, "composite/graph")
        {
            Content = JsonContent.Create(payload, CompositeSerializerOptions.GetTypeInfo(payload.GetType()))
        };

        using var response = await SendAsync(request, sync, cancellationToken).ConfigureAwait(false);

        var result = await ReadJsonAsync<GraphResponseDto>(response, sync, cancellationToken).ConfigureAwait(false);
        var graph = result?.Graphs?.FirstOrDefault()
                    ?? throw new SalesforceException("Received an empty composite graph response from Salesforce.");

        return new SalesforceGraphResult(graph.IsSuccessful, graph.GraphResponse?.CompositeResponse ?? []);
    }

    private sealed record GraphRequestDto([property: JsonPropertyName("graphs")] IReadOnlyList<GraphDto> Graphs);

    private sealed record GraphDto(
        [property: JsonPropertyName("graphId")] string GraphId,
        [property: JsonPropertyName("compositeRequest")] IReadOnlyList<CompositeSubrequestDto> CompositeRequest);

    private sealed record GraphResponseDto([property: JsonPropertyName("graphs")] IReadOnlyList<GraphResultDto>? Graphs);

    private sealed record GraphResultDto(
        [property: JsonPropertyName("graphId")] string? GraphId,
        [property: JsonPropertyName("isSuccessful")] bool IsSuccessful,
        [property: JsonPropertyName("graphResponse")] CompositeResponseDto? GraphResponse);

    public Task<IReadOnlyList<SalesforceRecordResult>> CreateRecordsAsync(IReadOnlyList<SalesforceNewRecord> records, bool allOrNone = true, CancellationToken cancellationToken = default)
        => CreateRecordsCoreAsync(records, allOrNone, sync: false, cancellationToken).AsTask();

    public IReadOnlyList<SalesforceRecordResult> CreateRecords(IReadOnlyList<SalesforceNewRecord> records, bool allOrNone = true, CancellationToken cancellationToken = default)
        => CreateRecordsCoreAsync(records, allOrNone, sync: true, cancellationToken).GetAwaiter().GetResult();

    private async ValueTask<IReadOnlyList<SalesforceRecordResult>> CreateRecordsCoreAsync(IReadOnlyList<SalesforceNewRecord> records, bool allOrNone, bool sync, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(records);
        CheckCollectionSize(records.Count);

        var payload = new Dictionary<string, object?>
        {
            ["allOrNone"] = allOrNone,
            ["records"] = records.Select(record =>
            {
                var body = new Dictionary<string, object?>
                {
                    ["attributes"] = new Dictionary<string, string> { ["type"] = record.ObjectName }
                };

                foreach (var (field, value) in record.Fields)
                {
                    body[field] = value;
                }

                return body;
            }).ToList()
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, "composite/sobjects")
        {
            Content = JsonContent.Create(payload, SerializerOptions.Info<Dictionary<string, object?>>())
        };

        return await ReadCollectionResultsAsync(request, sync, cancellationToken).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<JsonElement>> RetrieveRecordsAsync(string objectName, IReadOnlyList<string> ids, IReadOnlyList<string> fields, CancellationToken cancellationToken = default)
        => RetrieveRecordsCoreAsync(objectName, ids, fields, sync: false, cancellationToken).AsTask();

    public IReadOnlyList<JsonElement> RetrieveRecords(string objectName, IReadOnlyList<string> ids, IReadOnlyList<string> fields, CancellationToken cancellationToken = default)
        => RetrieveRecordsCoreAsync(objectName, ids, fields, sync: true, cancellationToken).GetAwaiter().GetResult();

    private async ValueTask<IReadOnlyList<JsonElement>> RetrieveRecordsCoreAsync(string objectName, IReadOnlyList<string> ids, IReadOnlyList<string> fields, bool sync, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objectName);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(fields);
        CheckCollectionSize(ids.Count);
        if (fields.Count == 0)
        {
            throw new ArgumentException("At least one field must be given.", nameof(fields));
        }

        var uri = $"composite/sobjects/{Uri.EscapeDataString(objectName)}"
                  + $"?ids={string.Join(",", ids.Select(Uri.EscapeDataString))}"
                  + $"&fields={string.Join(",", fields.Select(Uri.EscapeDataString))}";
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await SendAsync(request, sync, cancellationToken).ConfigureAwait(false);

        var records = await ReadJsonAsync<List<JsonElement>>(response, sync, cancellationToken).ConfigureAwait(false)
                      ?? throw new SalesforceException("Received an empty sObject Collections response from Salesforce.");
        return records;
    }

    public Task<IReadOnlyList<SalesforceRecordResult>> UpdateRecordsAsync(IReadOnlyList<SalesforceRecord> records, bool allOrNone = true, CancellationToken cancellationToken = default)
        => UpdateRecordsCoreAsync(records, allOrNone, sync: false, cancellationToken).AsTask();

    public IReadOnlyList<SalesforceRecordResult> UpdateRecords(IReadOnlyList<SalesforceRecord> records, bool allOrNone = true, CancellationToken cancellationToken = default)
        => UpdateRecordsCoreAsync(records, allOrNone, sync: true, cancellationToken).GetAwaiter().GetResult();

    private async ValueTask<IReadOnlyList<SalesforceRecordResult>> UpdateRecordsCoreAsync(IReadOnlyList<SalesforceRecord> records, bool allOrNone, bool sync, CancellationToken cancellationToken)
    {
        CheckCollectionSize(records.Count);

        var payload = new Dictionary<string, object?>
        {
            ["allOrNone"] = allOrNone,
            ["records"] = records.Select(record =>
            {
                var body = new Dictionary<string, object?>
                {
                    ["attributes"] = new Dictionary<string, string> { ["type"] = record.ObjectName },
                    ["id"] = record.Id
                };

                foreach (var (field, value) in record.Fields)
                {
                    body[field] = value;
                }

                return body;
            }).ToList()
        };

        using var request = new HttpRequestMessage(HttpMethod.Patch, "composite/sobjects")
        {
            Content = JsonContent.Create(payload, SerializerOptions.Info<Dictionary<string, object?>>())
        };

        return await ReadCollectionResultsAsync(request, sync, cancellationToken).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<SalesforceRecordResult>> DeleteRecordsAsync(IReadOnlyList<string> ids, bool allOrNone = true, CancellationToken cancellationToken = default)
        => DeleteRecordsCoreAsync(ids, allOrNone, sync: false, cancellationToken).AsTask();

    public IReadOnlyList<SalesforceRecordResult> DeleteRecords(IReadOnlyList<string> ids, bool allOrNone = true, CancellationToken cancellationToken = default)
        => DeleteRecordsCoreAsync(ids, allOrNone, sync: true, cancellationToken).GetAwaiter().GetResult();

    private async ValueTask<IReadOnlyList<SalesforceRecordResult>> DeleteRecordsCoreAsync(IReadOnlyList<string> ids, bool allOrNone, bool sync, CancellationToken cancellationToken)
    {
        CheckCollectionSize(ids.Count);

        var query = $"composite/sobjects?ids={string.Join(",", ids.Select(Uri.EscapeDataString))}&allOrNone={(allOrNone ? "true" : "false")}";
        using var request = new HttpRequestMessage(HttpMethod.Delete, query);

        return await ReadCollectionResultsAsync(request, sync, cancellationToken).ConfigureAwait(false);
    }

    private static void CheckCollectionSize(int count)
    {
        if (count is 0 or > MaxCollectionRecords)
        {
            throw new ArgumentException(
                $"An sObject Collections call must contain between 1 and {MaxCollectionRecords} records, but {count} were given.");
        }
    }

    private async ValueTask<IReadOnlyList<SalesforceRecordResult>> ReadCollectionResultsAsync(
        HttpRequestMessage request, bool sync, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(request, sync, cancellationToken).ConfigureAwait(false);

        var results = await ReadJsonAsync<List<CollectionResultDto>>(response, sync, cancellationToken).ConfigureAwait(false)
                      ?? throw new SalesforceException("Received an empty sObject Collections response from Salesforce.");

        // sObject Collections report errors with "statusCode" where other resources use "errorCode".
        return results
            .Select(r => new SalesforceRecordResult(
                r.Id,
                r.Success,
                (r.Errors ?? []).Select(e => new SalesforceError(e.StatusCode, e.Message, e.Fields)).ToList()))
            .ToList();
    }

    private sealed record CollectionResultDto(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("success")] bool Success,
        [property: JsonPropertyName("errors")] IReadOnlyList<CollectionErrorDto>? Errors);

    private sealed record CollectionErrorDto(
        [property: JsonPropertyName("statusCode")] string? StatusCode,
        [property: JsonPropertyName("message")] string? Message,
        [property: JsonPropertyName("fields")] IReadOnlyList<string>? Fields);

    public Task<IReadOnlyList<SalesforceCompositeSubresponse>> ExecuteCompositeAsync(IReadOnlyList<SalesforceCompositeSubrequest> subrequests, bool allOrNone = true, CancellationToken cancellationToken = default)
        => ExecuteCompositeCoreAsync(subrequests, allOrNone, sync: false, cancellationToken).AsTask();

    public IReadOnlyList<SalesforceCompositeSubresponse> ExecuteComposite(IReadOnlyList<SalesforceCompositeSubrequest> subrequests, bool allOrNone = true, CancellationToken cancellationToken = default)
        => ExecuteCompositeCoreAsync(subrequests, allOrNone, sync: true, cancellationToken).GetAwaiter().GetResult();

    private async ValueTask<IReadOnlyList<SalesforceCompositeSubresponse>> ExecuteCompositeCoreAsync(IReadOnlyList<SalesforceCompositeSubrequest> subrequests, bool allOrNone, bool sync, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subrequests);
        if (subrequests.Count is 0 or > MaxCompositeSubrequests)
        {
            throw new ArgumentException(
                $"A composite request must contain between 1 and {MaxCompositeSubrequests} subrequests, but {subrequests.Count} were given.",
                nameof(subrequests));
        }

        var payload = new CompositeRequest(allOrNone, ToDtos(subrequests));

        using var request = new HttpRequestMessage(HttpMethod.Post, "composite")
        {
            Content = JsonContent.Create(payload, CompositeSerializerOptions.GetTypeInfo(payload.GetType()))
        };

        // Only queries: nothing is applied twice if it's retried, and each needs its time.
        if (subrequests.All(IsQuery))
        {
            request.Options.Set(SalesforceRequestOptions.Queries, subrequests.Count);
        }

        using var response = await SendAsync(request, sync, cancellationToken).ConfigureAwait(false);

        var result = await ReadJsonAsync<CompositeResponseDto>(response, sync, cancellationToken).ConfigureAwait(false)
                     ?? throw new SalesforceException("Received an empty composite response from Salesforce.");

        return result.CompositeResponse ?? throw new SalesforceException("Received a composite response without results from Salesforce.");
    }

    private static bool IsQuery(SalesforceCompositeSubrequest subrequest)
        => string.Equals(subrequest.Method, "GET", StringComparison.OrdinalIgnoreCase)
           && subrequest.Url.TrimStart('/') is var url
           && (url.StartsWith("query?", StringComparison.OrdinalIgnoreCase)
               || url.StartsWith("queryAll?", StringComparison.OrdinalIgnoreCase)
               || url.StartsWith("search?", StringComparison.OrdinalIgnoreCase));

    /// <summary>Subrequest URLs must be server-relative, including the version: /services/data/v67.0/sobjects/...</summary>
    private List<CompositeSubrequestDto> ToDtos(IReadOnlyList<SalesforceCompositeSubrequest> subrequests)
    {
        var dataPath = httpClient.BaseAddress?.AbsolutePath
                       ?? throw new InvalidOperationException("The HttpClient used by SalesforceClient must have a BaseAddress.");

        return subrequests.Select(r => new CompositeSubrequestDto(
            r.Method.ToUpperInvariant(),
            dataPath + r.Url.TrimStart('/'),
            r.ReferenceId,
            r.Body,
            r.Headers)).ToList();
    }

    private static readonly JsonSerializerOptions CompositeSerializerOptions = SalesforceJson.Options(RestJsonContext.Default, new JsonSerializerOptions
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    });

    private sealed record CompositeRequest(
        [property: JsonPropertyName("allOrNone")] bool AllOrNone,
        [property: JsonPropertyName("compositeRequest")] IReadOnlyList<CompositeSubrequestDto> Subrequests);

    private sealed record CompositeSubrequestDto(
        [property: JsonPropertyName("method")] string Method,
        [property: JsonPropertyName("url")] string Url,
        [property: JsonPropertyName("referenceId")] string ReferenceId,
        [property: JsonPropertyName("body"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object? Body,
        [property: JsonPropertyName("httpHeaders"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyDictionary<string, string>? HttpHeaders);

    private sealed record CompositeResponseDto(
        [property: JsonPropertyName("compositeResponse")] IReadOnlyList<SalesforceCompositeSubresponse> CompositeResponse);

    private async ValueTask<SalesforceQueryResult> GetQueryResultAsync(string uri, bool sync, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await SendAsync(request, sync, cancellationToken).ConfigureAwait(false);

        return await ReadJsonAsync<SalesforceQueryResult>(response, sync, cancellationToken).ConfigureAwait(false)
               ?? throw new SalesforceException("Received an empty query response from Salesforce.");
    }

    /// <summary>
    /// Sends a request; with <paramref name="sync"/>, through <see cref="HttpClient.Send(HttpRequestMessage, CancellationToken)"/>,
    /// so that synchronous EF Core calls don't block on asynchronous I/O.
    /// </summary>
    private ValueTask<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, bool sync, CancellationToken cancellationToken,
        HttpCompletionOption completionOption = HttpCompletionOption.ResponseContentRead)
        => SalesforceHttp.SendAsync(httpClient, request, UserContext, sync, cancellationToken, completionOption);

    private static ValueTask<T?> ReadJsonAsync<T>(HttpResponseMessage response, bool sync, CancellationToken cancellationToken)
        => SalesforceHttp.ReadJsonAsync<T>(response, sync, WebJson, cancellationToken);

    /// <summary>The REST client's JSON types (source-generated metadata, for trimmed and Native AOT apps).</summary>
    [JsonSerializable(typeof(SearchResponseDto))]
    [JsonSerializable(typeof(RecordCountsDto))]
    [JsonSerializable(typeof(PicklistValuesDto))]
    [JsonSerializable(typeof(ListViewsDto))]
    [JsonSerializable(typeof(ApprovalProcessesDto))]
    [JsonSerializable(typeof(ApprovalRequestsDto))]
    [JsonSerializable(typeof(List<ApprovalResultDto>))]
    [JsonSerializable(typeof(GlobalDescribe))]
    [JsonSerializable(typeof(LayoutsDto))]
    [JsonSerializable(typeof(LayoutDto))]
    [JsonSerializable(typeof(List<QuickActionDto>))]
    [JsonSerializable(typeof(QuickActionDescriptionDto))]
    [JsonSerializable(typeof(QuickActionRequestDto))]
    [JsonSerializable(typeof(QuickActionResultDto))]
    [JsonSerializable(typeof(Dictionary<string, JsonElement>))]
    [JsonSerializable(typeof(GraphRequestDto))]
    [JsonSerializable(typeof(GraphResponseDto))]
    [JsonSerializable(typeof(CompositeRequest))]
    [JsonSerializable(typeof(CompositeResponseDto))]
    [JsonSerializable(typeof(List<CollectionResultDto>))]
    [JsonSerializable(typeof(SalesforceQueryResult))]
    [JsonSerializable(typeof(SalesforceSaveResult))]
    [JsonSerializable(typeof(SalesforceObjectDescription))]
    [JsonSerializable(typeof(SalesforceSuggestions))]
    [JsonSerializable(typeof(SalesforceQueryExplanation))]
    [JsonSerializable(typeof(Dictionary<string, SalesforceOrgLimit>))]
    [JsonSerializable(typeof(SalesforceListViewDescription))]
    [JsonSerializable(typeof(List<ActionResultDto>))]
    [JsonSerializable(typeof(SalesforceUpdatedRecords))]
    [JsonSerializable(typeof(SalesforceDeletedRecords))]
    [JsonSerializable(typeof(List<JsonElement>))]
    [JsonSerializable(typeof(List<SalesforceError>))]
    [JsonSerializable(typeof(IReadOnlyDictionary<string, object?>))]
    [JsonSerializable(typeof(Dictionary<string, object?>))]
    [JsonSerializable(typeof(Dictionary<string, object>))]
    [JsonSerializable(typeof(Dictionary<string, string>))]
    [JsonSerializable(typeof(List<Dictionary<string, object?>>))]
    [JsonSerializable(typeof(List<IReadOnlyDictionary<string, object?>>))]
    [JsonSerializable(typeof(IReadOnlyList<IReadOnlyDictionary<string, object?>>))]
    [JsonSerializable(typeof(List<object?>))]
    [JsonSerializable(typeof(List<string>))]
    [JsonSerializable(typeof(string[]))]
    [JsonSerializable(typeof(JsonElement))]
    [JsonSerializable(typeof(System.Text.Json.Nodes.JsonNode))]
    [JsonSerializable(typeof(System.Text.Json.Nodes.JsonObject))]
    [JsonSerializable(typeof(System.Text.Json.Nodes.JsonArray))]
    [JsonSerializable(typeof(string))]
    [JsonSerializable(typeof(bool))]
    [JsonSerializable(typeof(int))]
    [JsonSerializable(typeof(long))]
    [JsonSerializable(typeof(decimal))]
    [JsonSerializable(typeof(double))]
    [JsonSerializable(typeof(float))]
    [JsonSerializable(typeof(DateTime))]
    [JsonSerializable(typeof(DateTimeOffset))]
    [JsonSerializable(typeof(DateOnly))]
    [JsonSerializable(typeof(TimeOnly))]
    [JsonSerializable(typeof(Guid))]
    [JsonSerializable(typeof(byte[]))]
    private sealed partial class RestJsonContext : JsonSerializerContext;

    private static string EscapeSegment(string segment) => SalesforceHttp.EscapeSegment(segment);

    private sealed record SalesforceSaveResult(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("success")] bool Success,
        [property: JsonPropertyName("errors")] IReadOnlyList<SalesforceError>? Errors,
        [property: JsonPropertyName("created")] bool? Created = null);
}
