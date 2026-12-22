using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sussman.Salesforce.Rest;

public sealed record SalesforceQueryResult(
    [property: JsonPropertyName("totalSize")] int TotalSize,
    [property: JsonPropertyName("done")] bool Done,
    [property: JsonPropertyName("nextRecordsUrl")] string? NextRecordsUrl,
    [property: JsonPropertyName("records")] IReadOnlyList<JsonElement> Records);
