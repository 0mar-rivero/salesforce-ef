using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sussman.Salesforce.Rest;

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
            ? Body.Deserialize(SalesforceJson.Write.Info<List<SalesforceError>>()) ?? []
            : [];

    /// <summary>
    /// With <c>allOrNone</c>, operations that did not fail themselves but were rolled back because another one failed
    /// report this error code.
    /// </summary>
    public bool WasRolledBack => Errors is [{ ErrorCode: "PROCESSING_HALTED" }];
}

/// <summary>The result of an upsert: the record's Id, and whether it was created (rather than updated).</summary>
public sealed record SalesforceUpsertResult(string Id, bool Created);

/// <summary>A record to update through sObject Collections: its object, Id and the fields to set.</summary>
public sealed record SalesforceRecord(string ObjectName, string Id, IReadOnlyDictionary<string, object?> Fields);

/// <summary>A record to create through sObject Collections: its object and the fields to set.</summary>
public sealed record SalesforceNewRecord(string ObjectName, IReadOnlyDictionary<string, object?> Fields);

/// <summary>The result for one record of an sObject Collections call.</summary>
public sealed record SalesforceRecordResult(string? Id, bool Success, IReadOnlyList<SalesforceError> Errors)
{
    /// <summary>
    /// With <c>allOrNone</c>, records that didn't fail themselves but were rolled back because another one failed
    /// report this error code.
    /// </summary>
    public bool WasRolledBack => Errors is [{ ErrorCode: "ALL_OR_NONE_OPERATION_ROLLED_BACK" }];
}

/// <summary>The result of a composite graph: whether it was applied, and one result per operation.</summary>
public sealed record SalesforceGraphResult(bool IsSuccessful, IReadOnlyList<SalesforceCompositeSubresponse> Responses);
