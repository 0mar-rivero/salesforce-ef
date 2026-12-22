using System.Text;
using System.Text.Json.Serialization;

namespace Sussman.Salesforce.Authentication;

/// <summary>
/// An OAuth access token. Only <see cref="AccessToken"/> is guaranteed; the other fields depend on the flow. Its
/// <c>ToString()</c> shows whether the token and its signature are set (<c>***</c>), not their values.
/// </summary>
public sealed record SalesforceToken(
    [property: JsonPropertyName("access_token")] string AccessToken,
    [property: JsonPropertyName("instance_url")] string? InstanceUrl = null,
    [property: JsonPropertyName("id")] string? Id = null,
    [property: JsonPropertyName("token_type")] string? TokenType = null,
    [property: JsonPropertyName("issued_at")] string? IssuedAt = null,
    [property: JsonPropertyName("signature")] string? Signature = null)
{
    // The generated one would write the token to any log it's printed in. Add new properties here.
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append($"AccessToken = {SalesforceSecret.Redact(AccessToken)}, InstanceUrl = {InstanceUrl}, Id = {Id}, TokenType = {TokenType}, ");
        builder.Append($"IssuedAt = {IssuedAt}, Signature = {SalesforceSecret.Redact(Signature)}");
        return true;
    }
}
