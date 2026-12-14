using Avro;
using Sussman.Salesforce.PubSub;

namespace Sussman.Salesforce.Tests;

/// <summary>Avro payloads and Change Data Capture field bitmaps of the Pub/Sub API.</summary>
public class PubSubAvroTests
{
    // The shape of a change event: a header, plain fields, and a compound field (an address).
    private static readonly RecordSchema ChangeEvent = (RecordSchema)Schema.Parse("""
        {"type":"record","name":"AccountChangeEvent","namespace":"com.sforce.eventbus","fields":[
          {"name":"ChangeEventHeader","type":{"type":"record","name":"ChangeEventHeader","fields":[
            {"name":"entityName","type":"string"},{"name":"recordIds","type":{"type":"array","items":"string"}},
            {"name":"changeType","type":"string"},{"name":"changedFields","type":{"type":"array","items":"string"}}]}},
          {"name":"Name","type":["null","string"],"default":null},
          {"name":"Industry","type":["null","string"],"default":null},
          {"name":"BillingAddress","type":["null",{"type":"record","name":"Address","fields":[
            {"name":"Street","type":["null","string"],"default":null},{"name":"City","type":["null","string"],"default":null}]}],"default":null},
          {"name":"NumberOfEmployees","type":["null","int"],"default":null},
          {"name":"LastModifiedDate","type":["null","long"],"default":null}]}
        """);

    [Fact]
    public void Payloads_round_trip_with_nested_records_arrays_and_nulls()
    {
        var fields = new Dictionary<string, object?>
        {
            ["ChangeEventHeader"] = new Dictionary<string, object?>
            {
                ["entityName"] = "Account", ["recordIds"] = new[] { "001A", "001B" }, ["changeType"] = "UPDATE", ["changedFields"] = new[] { "0x6", "3-0x2" }
            },
            ["Name"] = "Acme",
            ["Industry"] = null,
            ["BillingAddress"] = new Dictionary<string, object?> { ["Street"] = null, ["City"] = "Paris" },
            ["NumberOfEmployees"] = 12,
            ["LastModifiedDate"] = new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero)
        };

        var decoded = SalesforceAvro.Decode(ChangeEvent, SalesforceAvro.Encode(ChangeEvent, fields));

        Assert.Equal("Acme", decoded["Name"]);
        Assert.Null(decoded["Industry"]);
        Assert.Equal("Paris", ((IReadOnlyDictionary<string, object?>)decoded["BillingAddress"]!)["City"]);
        Assert.Equal(12, decoded["NumberOfEmployees"]);
        Assert.Equal(new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(), decoded["LastModifiedDate"]);
        var header = (IReadOnlyDictionary<string, object?>)decoded["ChangeEventHeader"]!;
        Assert.Equal(["001A", "001B"], (IEnumerable<object?>)header["recordIds"]!);
    }

    [Fact]
    public void Changed_field_bitmaps_name_top_level_and_compound_fields()
    {
        // 0x6: positions 1 (Name) and 2 (Industry); 3-0x2: component 1 (City) of field 3 (BillingAddress).
        Assert.Equal(["Name", "Industry", "BillingAddress.City"], SalesforceAvro.FieldNames(ChangeEvent, new object?[] { "0x6", "3-0x2" }));
        Assert.Equal(["NumberOfEmployees", "LastModifiedDate"], SalesforceAvro.FieldNames(ChangeEvent, new object?[] { "0x30" }));
        Assert.Empty(SalesforceAvro.FieldNames(ChangeEvent, null));
    }

    [Fact]
    public void Dates_and_date_times_are_encoded_as_days_and_milliseconds()
    {
        var schema = (RecordSchema)Schema.Parse("""
            {"type":"record","name":"E","fields":[{"name":"Due__c","type":["null","int"],"default":null},{"name":"At__c","type":["null","long"],"default":null}]}
            """);
        var at = new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero);
        var days = new DateOnly(2026, 12, 11).DayNumber - DateOnly.FromDateTime(DateTime.UnixEpoch).DayNumber;

        foreach (var (due, atValue) in new (object, object)[] { (new DateOnly(2026, 12, 11), at), ("2026-12-11", "2026-12-11T10:00:00.000Z") })
        {
            var decoded = SalesforceAvro.Decode(schema, SalesforceAvro.Encode(schema, new Dictionary<string, object?> { ["Due__c"] = due, ["At__c"] = atValue }));
            Assert.Equal(days, decoded["Due__c"]);
            Assert.Equal(at.ToUnixTimeMilliseconds(), decoded["At__c"]);
        }

        // Platform Events declare dates as long: midnight UTC, in milliseconds (as Salesforce publishes them).
        var midnight = new DateTimeOffset(2026, 12, 24, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        Assert.Equal(midnight, SalesforceAvro.Decode(schema, SalesforceAvro.Encode(schema, new Dictionary<string, object?> { ["At__c"] = "2026-12-24" }))["At__c"]);
        Assert.Equal(midnight, SalesforceAvro.Decode(schema, SalesforceAvro.Encode(schema, new Dictionary<string, object?> { ["At__c"] = new DateOnly(2026, 12, 24) }))["At__c"]);
    }

    [Fact]
    public void Required_fields_must_be_given()
    {
        var exception = Assert.Throws<ArgumentException>(() => SalesforceAvro.Encode(ChangeEvent, new Dictionary<string, object?>()));

        Assert.Contains("ChangeEventHeader", exception.Message);
    }
}
