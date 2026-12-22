using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Sussman.Salesforce.Authentication;

namespace Sussman.Salesforce.Tooling;

/// <summary>
/// The Salesforce Tooling API (<c>/services/data/vXX.X/tooling/</c>): metadata as records (custom fields, Apex classes,
/// Change Data Capture channel members), tooling queries, and anonymous Apex. Setup helpers are extensions in
/// <see cref="SalesforceToolingExtensions"/>.
/// </summary>
/// <remarks>Implemented by this library. Minor versions may add members; mock it rather than implementing it.</remarks>
public interface ISalesforceToolingClient
{
    /// <summary>Runs a tooling SOQL query (e.g. over <c>CustomField</c>, <c>ApexClass</c>) and returns every record.</summary>
    Task<IReadOnlyList<JsonElement>> QueryAsync(string soql, CancellationToken cancellationToken = default);

    /// <summary>Creates a tooling record (e.g. <c>CustomField</c> with <c>FullName</c> and <c>Metadata</c>) and returns its Id.</summary>
    Task<string> CreateAsync(string type, IReadOnlyDictionary<string, object?> record, CancellationToken cancellationToken = default);

    /// <summary>Updates a tooling record's fields.</summary>
    Task UpdateAsync(string type, string id, IReadOnlyDictionary<string, object?> fields, CancellationToken cancellationToken = default);

    /// <summary>Deletes a tooling record.</summary>
    Task DeleteAsync(string type, string id, CancellationToken cancellationToken = default);

    /// <summary>Runs anonymous Apex as the API user. Compile errors and exceptions are in the result, not thrown.</summary>
    Task<SalesforceAnonymousApexResult> ExecuteAnonymousAsync(string apex, CancellationToken cancellationToken = default);

    /// <summary>The Id of the user the requests act for (from the OpenID Connect user info).</summary>
    Task<string> GetUserIdAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends a request to the data API (<c>sobjects/...</c>, <c>query</c>) on the same connection, for the setup objects
    /// that live there (permission sets, field permissions). Relative to <c>/services/data/vXX.X/</c>. The body is sent as
    /// JSON, or as given if it's an <see cref="HttpContent"/> (a multipart deployment), which the call then owns and disposes.
    /// A response that isn't JSON (e.g. plain text) comes back as a JSON string.
    /// </summary>
    Task<JsonElement?> SendDataAsync(HttpMethod method, string path, object? body = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves metadata components (Apex classes, objects, layouts, flows, ...) as files, as in a project's source: the
    /// Metadata API's <c>retrieve</c> (only its SOAP endpoint has it), waited for. Components that weren't retrieved (e.g.
    /// that don't exist) are in the result's <c>Problems</c>, not thrown.
    /// </summary>
    Task<SalesforceRetrieveResult> RetrieveMetadataAsync(
        IReadOnlyList<SalesforceMetadataComponent> components, SalesforceRetrieveOptions? options = null, CancellationToken cancellationToken = default);
}

/// <summary>The outcome of anonymous Apex.</summary>
public sealed record SalesforceAnonymousApexResult
{
    public SalesforceAnonymousApexResult()
    {
    }

    // The source-generated JSON metadata sets init properties to their type's default when the JSON doesn't have them, not
    // to these values: it needs them as a constructor's.
    [JsonConstructor]
    internal SalesforceAnonymousApexResult(int line = -1, int column = -1)
    {
        Line = line;
        Column = column;
    }

    [JsonPropertyName("compiled")]
    public bool Compiled { get; init; }

    [JsonPropertyName("success")]
    public bool IsSuccess { get; init; }

    [JsonPropertyName("compileProblem")]
    public string? CompileProblem { get; init; }

    [JsonPropertyName("exceptionMessage")]
    public string? ExceptionMessage { get; init; }

    [JsonPropertyName("exceptionStackTrace")]
    public string? ExceptionStackTrace { get; init; }

    [JsonPropertyName("line")]
    public int Line { get; init; } = -1;

    [JsonPropertyName("column")]
    public int Column { get; init; } = -1;
}

/// <summary><see cref="ISalesforceToolingClient"/> over the REST endpoints of the Tooling API.</summary>
public sealed partial class SalesforceToolingClient : ISalesforceToolingClient
{
    private readonly HttpClient _httpClient;

    // Internal: AddToolingClient() registers it.
    internal SalesforceToolingClient(HttpClient httpClient) => _httpClient = httpClient;

    /// <summary>The user requests act for (see <see cref="ISalesforceUserContext"/>); <c>null</c> for the configured user.</summary>
    internal ISalesforceUserContext? UserContext { get; init; }

    /// <summary>The tokens of the connection, whose identity URL names the user (see <see cref="GetUserIdAsync"/>).</summary>
    internal ISalesforceTokenProvider? Tokens { get; init; }

    private ValueTask<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => SalesforceHttp.SendAsync(_httpClient, request, UserContext, sync: false, cancellationToken);

    public async Task<IReadOnlyList<JsonElement>> QueryAsync(string soql, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(soql);
        var records = new List<JsonElement>();
        var next = "tooling/query?q=" + Uri.EscapeDataString(soql);
        while (next != null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, next);
            using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
            var page = await SalesforceHttp.ReadJsonAsync<QueryPage>(response, sync: false, Read, cancellationToken).ConfigureAwait(false)
                       ?? throw new SalesforceException("Received an empty tooling query result from Salesforce.");
            records.AddRange(page.Records ?? throw new SalesforceException("A tooling query result had no records."));
            next = page is { Done: false, NextRecordsUrl: { Length: > 0 } url } ? url : null;
        }

        return records;
    }

    public async Task<string> CreateAsync(string type, IReadOnlyDictionary<string, object?> record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"tooling/sobjects/{SalesforceHttp.EscapeSegment(type)}/")
        {
            Content = JsonContent.Create(record, AsWritten.Info<IReadOnlyDictionary<string, object?>>())
        };
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        var created = await SalesforceHttp.ReadJsonAsync<CreateResult>(response, sync: false, Read, cancellationToken).ConfigureAwait(false);
        return created?.Id ?? throw new SalesforceException($"Salesforce didn't return the new {type}'s Id.");
    }

    public async Task UpdateAsync(string type, string id, IReadOnlyDictionary<string, object?> fields, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fields);
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"tooling/sobjects/{SalesforceHttp.EscapeSegment(type)}/{SalesforceHttp.EscapeSegment(id)}")
        {
            Content = JsonContent.Create(fields, AsWritten.Info<IReadOnlyDictionary<string, object?>>())
        };
        using var _ = await SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string type, string id, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"tooling/sobjects/{SalesforceHttp.EscapeSegment(type)}/{SalesforceHttp.EscapeSegment(id)}");
        using var _ = await SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SalesforceAnonymousApexResult> ExecuteAnonymousAsync(string apex, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apex);
        using var request = new HttpRequestMessage(HttpMethod.Get, "tooling/executeAnonymous/?anonymousBody=" + Uri.EscapeDataString(apex));

        // A GET that runs code: never resent, even after a timeout.
        request.Options.Set(SalesforceRequestOptions.NoRetry, true);
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        return await SalesforceHttp.ReadJsonAsync<SalesforceAnonymousApexResult>(response, sync: false, Read, cancellationToken).ConfigureAwait(false)
               ?? throw new SalesforceException("Received an empty anonymous Apex result from Salesforce.");
    }

    public async Task<string> GetUserIdAsync(CancellationToken cancellationToken = default)
    {
        // The token's identity URL (https://login.salesforce.com/id/{orgId}/{userId}) needs no extra scope.
        if (Tokens != null
            && (await Tokens.GetTokenAsync(UserContext, cancellationToken: cancellationToken).ConfigureAwait(false)).Id is { } identity
            && Uri.TryCreate(identity, UriKind.Absolute, out var identityUrl) && identityUrl.Segments.Length >= 3
            && identityUrl.Segments[^1].TrimEnd('/') is { Length: >= 15 } fromToken)
        {
            return fromToken;
        }

        // Otherwise the OpenID Connect user info (needs the openid scope).
        using var request = new HttpRequestMessage(HttpMethod.Get, "/services/oauth2/userinfo");
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        var user = SalesforceHttp.ParseJson(response, await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        return user.ValueKind == JsonValueKind.Object && user.TryGetProperty("user_id", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() is { Length: > 0 } userId
            ? userId
            : throw new SalesforceException("The user info didn't include the user's Id.");
    }

    public async Task<JsonElement?> SendDataAsync(HttpMethod method, string path, object? body = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        // Checked as the request will resolve it (Uri turns \ into / and decodes %2e before removing dot segments).
        var pathOnly = path.Split('?', 2)[0];
        var baseAddress = _httpClient.BaseAddress ?? throw new InvalidOperationException("The HttpClient must have a BaseAddress.");
        var target = new Uri(baseAddress, path);
        if (path.Contains("://", StringComparison.Ordinal) || path.StartsWith('/') || pathOnly.Contains('\\')
            || pathOnly.Contains("%2e", StringComparison.OrdinalIgnoreCase) || pathOnly.Split('/').Any(s => s is "." or "..")
            || !target.AbsolutePath.StartsWith(baseAddress.AbsolutePath, StringComparison.Ordinal))
        {
            throw new ArgumentException("The path is relative to the data API, e.g. \"sobjects/PermissionSet\".", nameof(path));
        }

        using var request = new HttpRequestMessage(method, target);
        if (body != null)
        {
            // Content as given (multipart deployments), otherwise JSON.
            request.Content = body as HttpContent ?? JsonContent.Create(body, AsWritten.GetTypeInfo(body.GetType()));
        }

        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        // Text that isn't JSON (a debug log's body, ...) comes back as a JSON string: by its type, or if it doesn't parse.
        if (response.Content.Headers.ContentType?.MediaType is { } mediaType && !mediaType.Contains("json", StringComparison.OrdinalIgnoreCase))
        {
            return JsonSerializer.SerializeToElement(text, AsWritten.Info<string>());
        }

        try
        {
            return SalesforceHttp.ParseJson(response, text);
        }
        catch (SalesforceException) when (response.Content.Headers.ContentType == null)
        {
            return JsonSerializer.SerializeToElement(text, AsWritten.Info<string>());
        }
    }

    /// <summary>Field names as written (<c>FullName</c>, <c>Metadata</c>): no camel-casing.</summary>
    // Source-generated metadata (trimmed and Native AOT apps); records and fields as written (Tooling names are PascalCase).
    internal static readonly JsonSerializerOptions AsWritten = SalesforceJson.Options(ToolingJsonContext.Default);
    internal static readonly JsonSerializerOptions Read = SalesforceJson.Options(ToolingJsonContext.Default, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    [JsonSerializable(typeof(QueryPage))]
    [JsonSerializable(typeof(CreateResult))]
    [JsonSerializable(typeof(SalesforceAnonymousApexResult))]
    [JsonSerializable(typeof(List<SalesforceDeployFailure>))]
    private sealed partial class ToolingJsonContext : JsonSerializerContext;

    private sealed record QueryPage(
        [property: JsonPropertyName("done")] bool Done,
        [property: JsonPropertyName("nextRecordsUrl")] string? NextRecordsUrl,
        [property: JsonPropertyName("records")] IReadOnlyList<JsonElement> Records);

    private sealed record CreateResult([property: JsonPropertyName("id")] string? Id);
}

