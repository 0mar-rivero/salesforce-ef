using System.Text.Json;
using System.Text.Json.Serialization;

namespace Salesforce.Client;

/// <summary>
/// One operation of a Composite API request.
/// </summary>
/// <param name="Method">HTTP method: GET, POST, PATCH or DELETE.</param>
/// <param name="Url">
/// URL relative to the versioned data endpoint, e.g. <c>sobjects/Account</c> or <c>sobjects/Account/@{newAccount.id}</c>.
/// Earlier results can be referenced with <c>@{referenceId.field}</c>.
/// </param>
/// <param name="ReferenceId">Unique id within the request: letters, digits and underscores, starting with a letter.</param>
/// <param name="Body">JSON-serializable request body, or <c>null</c>.</param>
/// <param name="Headers">Extra headers such as <c>If-Unmodified-Since</c>.</param>
public sealed record SalesforceCompositeSubrequest(
    string Method,
    string Url,
    string ReferenceId,
    object? Body = null,
    IReadOnlyDictionary<string, string>? Headers = null);

/// <summary>
/// The result of one operation of a Composite API request.
/// </summary>
public sealed record SalesforceCompositeSubresponse(
    [property: JsonPropertyName("referenceId")] string ReferenceId,
    [property: JsonPropertyName("httpStatusCode")] int HttpStatusCode,
    [property: JsonPropertyName("body")] JsonElement Body)
{
    public bool IsSuccess => HttpStatusCode is >= 200 and < 300;

    /// <summary>Errors returned for a failed operation.</summary>
    public IReadOnlyList<SalesforceError> Errors
        => !IsSuccess && Body.ValueKind == JsonValueKind.Array
            ? Body.Deserialize<List<SalesforceError>>() ?? []
            : [];

    /// <summary>
    /// With <c>allOrNone</c>, operations that did not fail themselves but were rolled back because another one failed
    /// report this error code.
    /// </summary>
    public bool WasRolledBack => Errors is [{ ErrorCode: "PROCESSING_HALTED" }];
}
