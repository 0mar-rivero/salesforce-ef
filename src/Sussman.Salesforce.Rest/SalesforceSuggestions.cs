using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sussman.Salesforce.Rest;

/// <summary>
/// Records whose name matches what a user is typing (<c>search/suggestions</c>), as Salesforce's own type-ahead
/// suggests them: <see cref="Records"/> with their Id and name fields.
/// </summary>
public sealed record SalesforceSuggestions(
    [property: JsonPropertyName("autoSuggestResults")] IReadOnlyList<JsonElement> Records,
    [property: JsonPropertyName("hasMoreResults")] bool HasMoreResults)
{
    /// <summary>The suggested records' Ids, in Salesforce's order.</summary>
    public IReadOnlyList<string> Ids => Records
        .Select(r => r.ValueKind == JsonValueKind.Object && r.TryGetProperty("Id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null)
        .OfType<string>()
        .Distinct(StringComparer.Ordinal)
        .ToList();
}
