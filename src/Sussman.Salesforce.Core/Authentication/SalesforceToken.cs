using System.Text.Json.Serialization;

namespace Sussman.Salesforce.Authentication;

/// <summary>
/// An OAuth access token. Only <see cref="AccessToken"/> is guaranteed; the other fields depend on the flow.
/// </summary>
public record SalesforceToken(
    [property: JsonPropertyName("access_token")] string AccessToken,
    [property: JsonPropertyName("instance_url")] string? InstanceUrl = null,
    [property: JsonPropertyName("id")] string? Id = null,
    [property: JsonPropertyName("token_type")] string? TokenType = null,
    [property: JsonPropertyName("issued_at")] string? IssuedAt = null,
    [property: JsonPropertyName("signature")] string? Signature = null);
