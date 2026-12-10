using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Salesforce.Client;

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

    /// <summary>Fetches the next batch of a query using the <c>nextRecordsUrl</c> of a previous result.</summary>
    Task<SalesforceQueryResult> GetNextRecordsAsync(string nextRecordsUrl, CancellationToken cancellationToken = default);

    /// <summary>
    /// Downloads the content of a binary (base64) field. Queries return such fields as a URL, e.g.
    /// <c>/services/data/v67.0/sobjects/Attachment/00P.../Body</c>.
    /// </summary>
    Task<byte[]> DownloadBlobAsync(string blobUrl, CancellationToken cancellationToken = default);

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
public class SalesforceClient(HttpClient httpClient) : ISalesforceClient
{
    /// <summary>The Composite API's limit on subrequests per call.</summary>
    public const int MaxCompositeSubrequests = 25;

    /// <summary>The Composite Graph API's limit on operations per graph.</summary>
    public const int MaxGraphNodes = 500;

    /// <summary>The sObject Collections API's limit on records per call.</summary>
    public const int MaxCollectionRecords = 200;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    public Task<SalesforceQueryResult> ExecuteSoqlAsync(string soql, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(soql);

        return GetQueryResultAsync($"query?q={Uri.EscapeDataString(soql)}", cancellationToken);
    }

    public Task<SalesforceQueryResult> ExecuteSoqlIncludingDeletedAsync(string soql, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(soql);

        return GetQueryResultAsync($"queryAll?q={Uri.EscapeDataString(soql)}", cancellationToken);
    }

    public Task<SalesforceQueryResult> GetNextRecordsAsync(string nextRecordsUrl, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nextRecordsUrl);

        // nextRecordsUrl is server-relative, e.g. "/services/data/v67.0/query/01gXX-2000".
        return GetQueryResultAsync(nextRecordsUrl, cancellationToken);
    }

    public async Task<byte[]> DownloadBlobAsync(string blobUrl, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(blobUrl);

        using var request = new HttpRequestMessage(HttpMethod.Get, blobUrl);
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        return await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> CreateAsync(
        string objectName,
        IReadOnlyDictionary<string, object?> fields,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"sobjects/{EscapeSegment(objectName)}/")
        {
            Content = JsonContent.Create(fields, options: SerializerOptions)
        };

        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);

        var result = await response.Content.ReadFromJsonAsync<SalesforceSaveResult>(cancellationToken).ConfigureAwait(false)
                     ?? throw new InvalidOperationException("Received an empty response from Salesforce when creating a record.");

        if (!result.Success || string.IsNullOrEmpty(result.Id))
        {
            throw new SalesforceApiException(response.StatusCode, result.Errors ?? [], null);
        }

        return result.Id;
    }

    public async Task UpdateAsync(
        string objectName,
        string id,
        IReadOnlyDictionary<string, object?> fields,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        using var request = new HttpRequestMessage(HttpMethod.Patch, $"sobjects/{EscapeSegment(objectName)}/{EscapeSegment(id)}")
        {
            Content = JsonContent.Create(fields, options: SerializerOptions)
        };

        using var _ = await SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SalesforceUpsertResult> UpsertAsync(
        string objectName,
        string externalIdField,
        string externalIdValue,
        IReadOnlyDictionary<string, object?> fields,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(externalIdValue);

        using var request = new HttpRequestMessage(
            HttpMethod.Patch,
            $"sobjects/{EscapeSegment(objectName)}/{EscapeSegment(externalIdField)}/{EscapeSegment(externalIdValue)}")
        {
            Content = JsonContent.Create(fields, options: SerializerOptions)
        };

        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);

        // 201 Created or 200 OK, both with { id, success, created } (API version 46.0 and later).
        var result = await response.Content.ReadFromJsonAsync<SalesforceSaveResult>(cancellationToken).ConfigureAwait(false);
        if (result is not { Success: true, Id.Length: > 0 })
        {
            throw new SalesforceApiException(response.StatusCode, result?.Errors ?? [], null);
        }

        return new SalesforceUpsertResult(result.Id, result.Created ?? response.StatusCode == System.Net.HttpStatusCode.Created);
    }

    public async Task DeleteAsync(string objectName, string id, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        using var request = new HttpRequestMessage(HttpMethod.Delete, $"sobjects/{EscapeSegment(objectName)}/{EscapeSegment(id)}");
        using var _ = await SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SalesforceObjectDescription> DescribeAsync(string objectName, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"sobjects/{EscapeSegment(objectName)}/describe");
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);

        return await response.Content.ReadFromJsonAsync<SalesforceObjectDescription>(cancellationToken).ConfigureAwait(false)
               ?? throw new InvalidOperationException($"Received an empty description of '{objectName}' from Salesforce.");
    }

    public async Task<SalesforceGraphResult> ExecuteGraphAsync(
        IReadOnlyList<SalesforceCompositeSubrequest> subrequests,
        CancellationToken cancellationToken = default)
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
            Content = JsonContent.Create(payload, options: CompositeSerializerOptions)
        };

        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);

        var result = await response.Content.ReadFromJsonAsync<GraphResponseDto>(cancellationToken).ConfigureAwait(false);
        var graph = result?.Graphs?.FirstOrDefault()
                    ?? throw new InvalidOperationException("Received an empty composite graph response from Salesforce.");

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

    public async Task<IReadOnlyList<SalesforceRecordResult>> CreateRecordsAsync(
        IReadOnlyList<SalesforceNewRecord> records,
        bool allOrNone = true,
        CancellationToken cancellationToken = default)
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
            Content = JsonContent.Create(payload, options: SerializerOptions)
        };

        return await ReadCollectionResultsAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<JsonElement>> RetrieveRecordsAsync(
        string objectName,
        IReadOnlyList<string> ids,
        IReadOnlyList<string> fields,
        CancellationToken cancellationToken = default)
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
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);

        var records = await response.Content.ReadFromJsonAsync<List<JsonElement>>(cancellationToken).ConfigureAwait(false)
                      ?? throw new InvalidOperationException("Received an empty sObject Collections response from Salesforce.");
        return records;
    }

    public async Task<IReadOnlyList<SalesforceRecordResult>> UpdateRecordsAsync(
        IReadOnlyList<SalesforceRecord> records,
        bool allOrNone = true,
        CancellationToken cancellationToken = default)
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
            Content = JsonContent.Create(payload, options: SerializerOptions)
        };

        return await ReadCollectionResultsAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SalesforceRecordResult>> DeleteRecordsAsync(
        IReadOnlyList<string> ids,
        bool allOrNone = true,
        CancellationToken cancellationToken = default)
    {
        CheckCollectionSize(ids.Count);

        var query = $"composite/sobjects?ids={string.Join(",", ids.Select(Uri.EscapeDataString))}&allOrNone={(allOrNone ? "true" : "false")}";
        using var request = new HttpRequestMessage(HttpMethod.Delete, query);

        return await ReadCollectionResultsAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private static void CheckCollectionSize(int count)
    {
        if (count is 0 or > MaxCollectionRecords)
        {
            throw new ArgumentException(
                $"An sObject Collections call must contain between 1 and {MaxCollectionRecords} records, but {count} were given.");
        }
    }

    private async Task<IReadOnlyList<SalesforceRecordResult>> ReadCollectionResultsAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);

        var results = await response.Content.ReadFromJsonAsync<List<CollectionResultDto>>(cancellationToken).ConfigureAwait(false)
                      ?? throw new InvalidOperationException("Received an empty sObject Collections response from Salesforce.");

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

    public async Task<IReadOnlyList<SalesforceCompositeSubresponse>> ExecuteCompositeAsync(
        IReadOnlyList<SalesforceCompositeSubrequest> subrequests,
        bool allOrNone = true,
        CancellationToken cancellationToken = default)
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
            Content = JsonContent.Create(payload, options: CompositeSerializerOptions)
        };

        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);

        var result = await response.Content.ReadFromJsonAsync<CompositeResponseDto>(cancellationToken).ConfigureAwait(false)
                     ?? throw new InvalidOperationException("Received an empty composite response from Salesforce.");

        return result.CompositeResponse;
    }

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

    private static readonly JsonSerializerOptions CompositeSerializerOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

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

    private async Task<SalesforceQueryResult> GetQueryResultAsync(string uri, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);

        return await response.Content.ReadFromJsonAsync<SalesforceQueryResult>(cancellationToken).ConfigureAwait(false)
               ?? throw new InvalidOperationException("Received an empty query response from Salesforce.");
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            using (response)
            {
                throw await SalesforceApiException.FromResponseAsync(response, cancellationToken).ConfigureAwait(false);
            }
        }

        return response;
    }

    private static string EscapeSegment(string segment)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(segment);
        return Uri.EscapeDataString(segment);
    }

    private sealed record SalesforceSaveResult(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("success")] bool Success,
        [property: JsonPropertyName("errors")] IReadOnlyList<SalesforceError>? Errors,
        [property: JsonPropertyName("created")] bool? Created = null);
}
