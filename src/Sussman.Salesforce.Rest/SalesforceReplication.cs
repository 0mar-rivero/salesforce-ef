using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sussman.Salesforce.Rest;

/// <summary>The records of an object created or updated in a time window (<c>sobjects/{object}/updated</c>).</summary>
public sealed record SalesforceUpdatedRecords(
    [property: JsonPropertyName("ids")] IReadOnlyList<string> Ids,
    [property: JsonPropertyName("latestDateCovered"), JsonConverter(typeof(SalesforceTimestampConverter))] DateTimeOffset LatestDateCovered);

/// <summary>The records of an object deleted in a time window (<c>sobjects/{object}/deleted</c>).</summary>
public sealed record SalesforceDeletedRecords(
    [property: JsonPropertyName("deletedRecords")] IReadOnlyList<SalesforceDeletedRecord> Records,
    [property: JsonPropertyName("earliestDateAvailable"), JsonConverter(typeof(SalesforceTimestampConverter))] DateTimeOffset? EarliestDateAvailable,
    [property: JsonPropertyName("latestDateCovered"), JsonConverter(typeof(SalesforceTimestampConverter))] DateTimeOffset LatestDateCovered);

/// <summary>A deleted record: its Id, and when it was deleted.</summary>
public sealed record SalesforceDeletedRecord(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("deletedDate"), JsonConverter(typeof(SalesforceTimestampConverter))] DateTimeOffset DeletedDate);

/// <summary>Salesforce's timestamps, e.g. <c>2026-12-13T20:37:00.000+0000</c> (an offset without a colon).</summary>
internal sealed class SalesforceTimestampConverter : JsonConverter<DateTimeOffset>
{
    public override bool HandleNull => false;

    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => DateTimeOffset.Parse(reader.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options)
        => writer.WriteStringValue(value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'+0000'", CultureInfo.InvariantCulture));
}
