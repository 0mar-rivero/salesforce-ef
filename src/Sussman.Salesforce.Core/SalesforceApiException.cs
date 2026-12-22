using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sussman.Salesforce;

/// <summary>
/// A single error entry returned by the Salesforce REST API.
/// </summary>
public sealed record SalesforceError(
    [property: JsonPropertyName("errorCode")] string? ErrorCode,
    [property: JsonPropertyName("message")] string? Message,
    [property: JsonPropertyName("fields")] IReadOnlyList<string>? Fields = null);

/// <summary>
/// Salesforce refused a request: an unsuccessful response, or a failure reported inside a successful one.
/// </summary>
public class SalesforceApiException : SalesforceException
{
    /// <param name="statusCode">The unsuccessful response's status; null when the failure wasn't one (see <see cref="StatusCode"/>).</param>
    /// <param name="errors">Salesforce's errors; may be empty.</param>
    /// <param name="rawBody">The response's body, if there is one.</param>
    /// <param name="innerException">The cause, if another exception.</param>
    public SalesforceApiException(HttpStatusCode? statusCode, IReadOnlyList<SalesforceError> errors, string? rawBody = null, Exception? innerException = null)
        : base(BuildMessage(statusCode, errors, rawBody), innerException)
    {
        StatusCode = statusCode;
        Errors = errors;
        RawBody = rawBody;
    }

    /// <summary>The same failure, with <paramref name="hint"/> (what to check) at the end of the message.</summary>
    internal SalesforceApiException(HttpStatusCode? statusCode, IReadOnlyList<SalesforceError> errors, string? rawBody, string hint, Exception? innerException)
        : base(SalesforceMessages.Sentence(BuildMessage(statusCode, errors, rawBody)) + " " + hint, innerException)
    {
        StatusCode = statusCode;
        Errors = errors;
        RawBody = rawBody;
    }

    /// <summary>
    /// The unsuccessful response's status (of one operation, for a Composite request's). Null when the request didn't fail with
    /// one: a record or an approval refused inside a successful response, or a request that wasn't sent
    /// (<see cref="SalesforceErrorCodes.ApiBudgetExceeded"/>).
    /// </summary>
    public HttpStatusCode? StatusCode { get; }

    public IReadOnlyList<SalesforceError> Errors { get; }

    /// <summary>
    /// Whether the same request can succeed within seconds: a 5xx, 408 or 429 response (except a SOAP fault, which Salesforce
    /// sends as a 500 whatever its cause), a locked record (<c>UNABLE_TO_LOCK_ROW</c>), <c>SERVER_UNAVAILABLE</c>, or too many
    /// long-running requests at once. Not the 24 hours' request allocation, nor the app's own API budget.
    /// </summary>
    public override bool IsTransient
        => Errors.Any(IsTransientError)
           || !Errors.Any(e => e.ErrorCode is "REQUEST_LIMIT_EXCEEDED")
           && (int?)StatusCode is 408 or 429 or >= 500
           && SalesforceSoap.Fault(RawBody) == null;

    private static bool IsTransientError(SalesforceError error)
        => error.ErrorCode is "UNABLE_TO_LOCK_ROW" or "SERVER_UNAVAILABLE" || IsConcurrentLimit(error);

    // REQUEST_LIMIT_EXCEEDED is also the requests running 20 seconds or longer at once, which clears as they finish.
    private static bool IsConcurrentLimit(SalesforceError error)
        => error.ErrorCode == "REQUEST_LIMIT_EXCEEDED" && error.Message?.Contains("Concurrent", StringComparison.OrdinalIgnoreCase) == true;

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
                return Entries(root);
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
                    return Entries(errors);
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON (e.g. an HTML error page from a proxy). The raw body is still surfaced.
        }

        return [];
    }

    /// <summary>An array's error entries (skipping others, such as nulls), with nested details as the message of those without one.</summary>
    private static List<SalesforceError> Entries(JsonElement array)
        => array.EnumerateArray()
            .Where(entry => entry.ValueKind == JsonValueKind.Object)
            .Select(entry => entry.Deserialize(CoreJsonContext.Default.SalesforceError) is { } parsed
                ? parsed with { Message = string.IsNullOrEmpty(parsed.Message) ? Details(entry) ?? parsed.Message : parsed.Message }
                : null)
            .OfType<SalesforceError>()
            .ToList();

    /// <summary>
    /// An error without a message, whose details are nested instead (the Analytics API's
    /// <c>{"dashboardErrors":{"components":{"0":{"properties":{"groupings":{"0":{"name":"Select a sort order."}}}}}}}</c>):
    /// each text as <c>path: text</c> (<c>dashboardErrors.components.0.properties.groupings.0.name: Select a sort order.</c>).
    /// </summary>
    private static string? Details(JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var details = new List<string>();
        foreach (var property in entry.EnumerateObject().Where(p => p.Name is not ("errorCode" or "message" or "fields")))
        {
            Collect(property.Value, property.Name, details);
        }

        return details.Count == 0 ? null : string.Join("; ", details);

        static void Collect(JsonElement value, string path, List<string> details)
        {
            switch (value.ValueKind)
            {
                case JsonValueKind.String when value.GetString() is { Length: > 0 } text:
                    details.Add($"{path}: {text}");
                    break;
                case JsonValueKind.Object:
                    foreach (var property in value.EnumerateObject())
                    {
                        Collect(property.Value, path + "." + property.Name, details);
                    }

                    break;
                case JsonValueKind.Array:
                    var index = 0;
                    foreach (var item in value.EnumerateArray())
                    {
                        Collect(item, $"{path}.{index++}", details);
                    }

                    break;
            }
        }
    }

    /// <summary>What to check for the errors a first setup or a busy org runs into.</summary>
    private static readonly Dictionary<string, string> Hints = new(StringComparer.Ordinal)
    {
        ["invalid_client"] = "Check the connected app's consumer key and secret (Authentication:ClientId and ClientSecret).",
        ["invalid_client_id"] = "Check the connected app's consumer key (Authentication:ClientId).",
        ["invalid_grant"] = "Salesforce's description says what failed. Commonly: for the client credentials flow, the connected app "
                            + "needs the flow enabled and a Run As user; for the JWT bearer flow, the user must be pre-authorized for "
                            + "the app (profile or permission set) and the key must match the app's certificate; a refresh token may "
                            + "have expired or been revoked.",
        ["unsupported_grant_type"] = "Enable this OAuth flow in the connected app's settings.",
        ["API_DISABLED_FOR_ORG"] = "API access isn't enabled for the org's edition, or the user lacks the API Enabled permission.",
        ["INVALID_REPLICATION_DATE"] = "Salesforce lists changes of the last 30 days only (deletions while in the Recycle Bin): "
                                       + "for an older sync, read all the records again and resume from now.",
        ["INVALID_FIELD"] = "Check that the field exists on the object in this org and that the user can see it (field-level security).",
        ["INVALID_TYPE"] = "Check that the object exists in this org and that the user can see it.",
    };

    // INVALID_TYPE: also an object the replication resources (updated, deleted) don't list.
    // REQUEST_LIMIT_EXCEEDED is two limits: the 24 hours' request allocation (TotalRequests), and the requests running 20
    // seconds or longer at once (ConcurrentPerOrgLongTxn), which clears as they finish.
    private static string? Hint(SalesforceError error)
        => error.ErrorCode == "REQUEST_LIMIT_EXCEEDED"
            ? IsConcurrentLimit(error)
                ? "Too many long-running requests (20 seconds or more) run in the org at once; retry shortly."
                : "The org's API request allocation for the last 24 hours is used up; requests work again as it frees up "
                  + "(GetLimitsAsync shows the usage)."
            : error.ErrorCode == "INVALID_TYPE" && error.Message?.Contains("not replicable", StringComparison.OrdinalIgnoreCase) == true
                ? "Salesforce doesn't list this object's changes: query the records by SystemModstamp instead (with deleted ones, if the object keeps them)."
            : error.ErrorCode is { } code ? Hints.GetValueOrDefault(code) : null;

    private static string BuildMessage(HttpStatusCode? statusCode, IReadOnlyList<SalesforceError> errors, string? rawBody)
    {
        ArgumentNullException.ThrowIfNull(errors);
        var failure = "Salesforce API request failed" + (statusCode is { } status ? $" with status {(int)status} ({status})." : ".");
        if (errors.Count > 0)
        {
            var details = string.Join("; ", errors.Select(e =>
                e.Fields is { Count: > 0 }
                    ? $"{e.ErrorCode}: {e.Message} (fields: {string.Join(", ", e.Fields)})"
                    : $"{e.ErrorCode}: {e.Message}"));

            var hints = errors.Select(Hint).OfType<string>().Distinct().ToList();
            return $"{failure} {(hints.Count > 0 ? SalesforceMessages.Sentence(details) : details)}"
                   + string.Concat(hints.Select(h => " " + h));
        }

        return string.IsNullOrWhiteSpace(rawBody)
            ? failure
            : $"{failure} Response: {Truncate(rawBody, 500)}";
    }

    private static string Truncate(string value, int length)
        => value.Length <= length ? value : value[..length] + "...";
}
