using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Salesforce.Authentication;

namespace Salesforce.Tooling;

/// <summary>
/// The Salesforce Tooling API (<c>/services/data/vXX.X/tooling/</c>): metadata as records (custom fields, Apex classes,
/// Change Data Capture channel members), tooling queries, and anonymous Apex. Setup helpers are extensions in
/// <see cref="SalesforceToolingExtensions"/>.
/// </summary>
public interface ISalesforceToolingClient
{
    /// <summary>Runs a tooling SOQL query (e.g. over <c>CustomField</c>, <c>ApexClass</c>) and returns every record.</summary>
    Task<IReadOnlyList<JsonElement>> QueryAsync(string soql, CancellationToken cancellationToken = default);

    /// <summary>Creates a tooling record (e.g. <c>CustomField</c> with <c>FullName</c> and <c>Metadata</c>) and returns its Id.</summary>
    Task<string> CreateAsync(string type, object record, CancellationToken cancellationToken = default);

    /// <summary>Updates a tooling record.</summary>
    Task UpdateAsync(string type, string id, object fields, CancellationToken cancellationToken = default);

    /// <summary>Deletes a tooling record.</summary>
    Task DeleteAsync(string type, string id, CancellationToken cancellationToken = default);

    /// <summary>Runs anonymous Apex as the API user. Compile errors and exceptions are in the result, not thrown.</summary>
    Task<SalesforceAnonymousApexResult> ExecuteAnonymousAsync(string apex, CancellationToken cancellationToken = default);

    /// <summary>The Id of the user the requests act for (from the OpenID Connect user info).</summary>
    Task<string> GetUserIdAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends a request to the data API (<c>sobjects/...</c>, <c>query</c>) on the same connection, for the setup objects
    /// that live there (permission sets, field permissions). Relative to <c>/services/data/vXX.X/</c>.
    /// </summary>
    Task<JsonElement?> SendDataAsync(HttpMethod method, string path, object? body = null, CancellationToken cancellationToken = default);
}

/// <summary>The outcome of anonymous Apex.</summary>
public sealed record SalesforceAnonymousApexResult(
    [property: JsonPropertyName("compiled")] bool Compiled,
    [property: JsonPropertyName("success")] bool Success,
    [property: JsonPropertyName("compileProblem")] string? CompileProblem = null,
    [property: JsonPropertyName("exceptionMessage")] string? ExceptionMessage = null,
    [property: JsonPropertyName("exceptionStackTrace")] string? ExceptionStackTrace = null,
    [property: JsonPropertyName("line")] int Line = -1,
    [property: JsonPropertyName("column")] int Column = -1);

/// <summary><see cref="ISalesforceToolingClient"/> over the REST endpoints of the Tooling API.</summary>
public sealed class SalesforceToolingClient(HttpClient httpClient) : ISalesforceToolingClient
{
    /// <summary>The user requests act for (see <see cref="ISalesforceUserContext"/>); <c>null</c> for the configured user.</summary>
    public ISalesforceUserContext? UserContext { get; init; }

    private ValueTask<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => SalesforceHttp.SendAsync(httpClient, request, UserContext, sync: false, cancellationToken);

    public async Task<IReadOnlyList<JsonElement>> QueryAsync(string soql, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(soql);
        var records = new List<JsonElement>();
        var next = "tooling/query?q=" + Uri.EscapeDataString(soql);
        while (next != null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, next);
            using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
            var page = await SalesforceHttp.ReadJsonAsync<QueryPage>(response, sync: false, cancellationToken).ConfigureAwait(false)
                       ?? throw new InvalidOperationException("Received an empty tooling query result from Salesforce.");
            records.AddRange(page.Records);
            next = page is { Done: false, NextRecordsUrl: { Length: > 0 } url } ? url : null;
        }

        return records;
    }

    public async Task<string> CreateAsync(string type, object record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"tooling/sobjects/{SalesforceHttp.EscapeSegment(type)}/")
        {
            Content = JsonContent.Create(record, record.GetType(), options: AsWritten)
        };
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        var created = await SalesforceHttp.ReadJsonAsync<CreateResult>(response, sync: false, cancellationToken).ConfigureAwait(false);
        return created?.Id ?? throw new InvalidOperationException($"Salesforce didn't return the new {type}'s Id.");
    }

    public async Task UpdateAsync(string type, string id, object fields, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fields);
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"tooling/sobjects/{SalesforceHttp.EscapeSegment(type)}/{SalesforceHttp.EscapeSegment(id)}")
        {
            Content = JsonContent.Create(fields, fields.GetType(), options: AsWritten)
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
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        return await SalesforceHttp.ReadJsonAsync<SalesforceAnonymousApexResult>(response, sync: false, cancellationToken).ConfigureAwait(false)
               ?? throw new InvalidOperationException("Received an empty anonymous Apex result from Salesforce.");
    }

    public async Task<string> GetUserIdAsync(CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/services/oauth2/userinfo");
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        return document.RootElement.TryGetProperty("user_id", out var id) && id.GetString() is { Length: > 0 } userId
            ? userId
            : throw new InvalidOperationException("The user info didn't include the user's Id.");
    }

    public async Task<JsonElement?> SendDataAsync(HttpMethod method, string path, object? body = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (path.Contains("://", StringComparison.Ordinal) || path.StartsWith('/') || path.Split('?')[0].Split('/').Any(s => s is "." or ".."))
        {
            throw new ArgumentException("The path is relative to the data API, e.g. \"sobjects/PermissionSet\".", nameof(path));
        }

        using var request = new HttpRequestMessage(method, path);
        if (body != null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: AsWritten);
        }

        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(text) ? null : JsonDocument.Parse(text).RootElement.Clone();
    }

    /// <summary>Field names as written (<c>FullName</c>, <c>Metadata</c>): no camel-casing.</summary>
    private static readonly JsonSerializerOptions AsWritten = new();

    private sealed record QueryPage(
        [property: JsonPropertyName("done")] bool Done,
        [property: JsonPropertyName("nextRecordsUrl")] string? NextRecordsUrl,
        [property: JsonPropertyName("records")] IReadOnlyList<JsonElement> Records);

    private sealed record CreateResult([property: JsonPropertyName("id")] string? Id);
}

/// <summary>Registers <see cref="ISalesforceToolingClient"/>.</summary>
public static class SalesforceToolingBuilderExtensions
{
    /// <summary>Adds <see cref="ISalesforceToolingClient"/> (the Tooling API) to the Salesforce connection.</summary>
    public static SalesforceBuilder AddToolingClient(this SalesforceBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.AddApiClient<ISalesforceToolingClient>((http, sp) => new SalesforceToolingClient(http) { UserContext = sp.GetService<ISalesforceUserContext>() });
        return builder;
    }
}
