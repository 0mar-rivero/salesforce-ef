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

    /// <summary>Fetches the next batch of a query using the <c>nextRecordsUrl</c> of a previous result.</summary>
    Task<SalesforceQueryResult> GetNextRecordsAsync(string nextRecordsUrl, CancellationToken cancellationToken = default);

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

    public async Task DeleteAsync(string objectName, string id, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        using var request = new HttpRequestMessage(HttpMethod.Delete, $"sobjects/{EscapeSegment(objectName)}/{EscapeSegment(id)}");
        using var _ = await SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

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

        // Subrequest URLs must be server-relative, including the version: /services/data/v67.0/sobjects/...
        var dataPath = httpClient.BaseAddress?.AbsolutePath
                       ?? throw new InvalidOperationException("The HttpClient used by SalesforceClient must have a BaseAddress.");

        var payload = new CompositeRequest(
            allOrNone,
            subrequests.Select(r => new CompositeSubrequestDto(
                r.Method.ToUpperInvariant(),
                dataPath + r.Url.TrimStart('/'),
                r.ReferenceId,
                r.Body,
                r.Headers)).ToList());

        using var request = new HttpRequestMessage(HttpMethod.Post, "composite")
        {
            Content = JsonContent.Create(payload, options: CompositeSerializerOptions)
        };

        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);

        var result = await response.Content.ReadFromJsonAsync<CompositeResponseDto>(cancellationToken).ConfigureAwait(false)
                     ?? throw new InvalidOperationException("Received an empty composite response from Salesforce.");

        return result.CompositeResponse;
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
        [property: JsonPropertyName("errors")] IReadOnlyList<SalesforceError>? Errors);
}
