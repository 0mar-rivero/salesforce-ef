using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json.Serialization;

namespace Sussman.Salesforce.Authentication;

/// <summary>
/// An OAuth access token. Only <see cref="AccessToken"/> is guaranteed; the other fields depend on the flow. Its
/// <c>ToString()</c> shows whether the token and its signature are set (<c>***</c>), not their values.
/// </summary>
public sealed record SalesforceToken
{
    public SalesforceToken()
    {
    }

    // Reads a response without a token too: SalesforceTokenEndpoint says what's wrong with it.
    [JsonConstructor, SetsRequiredMembers]
    internal SalesforceToken(string? accessToken) => AccessToken = accessToken ?? "";

    [JsonPropertyName("access_token")]
    public required string AccessToken { get; init; }

    [JsonPropertyName("instance_url")]
    public string? InstanceUrl { get; init; }

    [JsonPropertyName("id")]
    public string? Id { get; init; }

    [JsonPropertyName("token_type")]
    public string? TokenType { get; init; }

    [JsonPropertyName("issued_at")]
    public string? IssuedAt { get; init; }

    [JsonPropertyName("signature")]
    public string? Signature { get; init; }

    // The generated one would write the token to any log it's printed in. Add new properties here.
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append($"AccessToken = {SalesforceSecret.Redact(AccessToken)}, InstanceUrl = {InstanceUrl}, Id = {Id}, TokenType = {TokenType}, ");
        builder.Append($"IssuedAt = {IssuedAt}, Signature = {SalesforceSecret.Redact(Signature)}");
        return true;
    }
}
