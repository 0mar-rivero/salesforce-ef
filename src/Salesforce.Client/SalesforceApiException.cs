using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Salesforce.Client;

/// <summary>
/// A single error entry returned by the Salesforce REST API.
/// </summary>
public record SalesforceError(
    [property: JsonPropertyName("errorCode")] string? ErrorCode,
    [property: JsonPropertyName("message")] string? Message,
    [property: JsonPropertyName("fields")] IReadOnlyList<string>? Fields = null);

/// <summary>
/// Thrown when the Salesforce REST API returns a non-success status code.
/// </summary>
public class SalesforceApiException : Exception
{
    public SalesforceApiException(HttpStatusCode statusCode, IReadOnlyList<SalesforceError> errors, string? rawBody)
        : base(BuildMessage(statusCode, errors, rawBody))
    {
        StatusCode = statusCode;
        Errors = errors;
        RawBody = rawBody;
    }

    public HttpStatusCode StatusCode { get; }

    public IReadOnlyList<SalesforceError> Errors { get; }

    /// <summary>The first error code returned, e.g. <c>INVALID_FIELD</c> or <c>MALFORMED_QUERY</c>.</summary>
    public string? ErrorCode => Errors.Count > 0 ? Errors[0].ErrorCode : null;

    public string? RawBody { get; }

    internal static async Task<SalesforceApiException> FromResponseAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var body = response.Content is null
            ? null
            : await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        return new SalesforceApiException(response.StatusCode, ParseErrors(body), body);
    }

    internal static SalesforceApiException FromResponse(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        string? body = null;
        if (response.Content is not null)
        {
            using var reader = new StreamReader(response.Content.ReadAsStream(cancellationToken));
            body = reader.ReadToEnd();
        }

        return new SalesforceApiException(response.StatusCode, ParseErrors(body), body);
    }

    internal static IReadOnlyList<SalesforceError> ParseErrors(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return [];
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;

            // REST API errors: [{ "message": "...", "errorCode": "..." }]
            if (root.ValueKind == JsonValueKind.Array)
            {
                return root.Deserialize<List<SalesforceError>>() ?? [];
            }

            if (root.ValueKind == JsonValueKind.Object)
            {
                // OAuth errors: { "error": "invalid_client", "error_description": "..." }
                if (root.TryGetProperty("error", out var error))
                {
                    var description = root.TryGetProperty("error_description", out var d) ? d.GetString() : null;
                    return [new SalesforceError(error.GetString(), description)];
                }

                // DML results: { "id": null, "success": false, "errors": [...] }
                if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array)
                {
                    return errors.Deserialize<List<SalesforceError>>() ?? [];
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON (e.g. an HTML error page from a proxy). The raw body is still surfaced.
        }

        return [];
    }

    private static string BuildMessage(HttpStatusCode statusCode, IReadOnlyList<SalesforceError> errors, string? rawBody)
    {
        if (errors.Count > 0)
        {
            var details = string.Join("; ", errors.Select(e =>
                e.Fields is { Count: > 0 }
                    ? $"{e.ErrorCode}: {e.Message} (fields: {string.Join(", ", e.Fields)})"
                    : $"{e.ErrorCode}: {e.Message}"));

            return $"Salesforce API request failed with status {(int)statusCode} ({statusCode}). {details}";
        }

        return string.IsNullOrWhiteSpace(rawBody)
            ? $"Salesforce API request failed with status {(int)statusCode} ({statusCode})."
            : $"Salesforce API request failed with status {(int)statusCode} ({statusCode}). Response: {Truncate(rawBody, 500)}";
    }

    private static string Truncate(string value, int length)
        => value.Length <= length ? value : value[..length] + "...";
}
