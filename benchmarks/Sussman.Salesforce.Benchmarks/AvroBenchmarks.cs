using Avro;
using BenchmarkDotNet.Attributes;
using Sussman.Salesforce.PubSub;

namespace Sussman.Salesforce.Benchmarks;

/// <summary>Decoding and encoding Pub/Sub events (Avro), as subscriptions and publishing do for each event.</summary>
[MemoryDiagnoser]
public class AvroBenchmarks
{
    private static readonly RecordSchema Schema = (RecordSchema)Avro.Schema.Parse("""
        {"type":"record","name":"Order_Shipped__e","fields":[
          {"name":"CreatedDate","type":"long"},
          {"name":"CreatedById","type":"string"},
          {"name":"Order_Number__c","type":["null","string"],"default":null},
          {"name":"Carrier__c","type":["null","string"],"default":null},
          {"name":"Amount__c","type":["null","double"],"default":null},
          {"name":"Shipped__c","type":["null","boolean"],"default":null}]}
        """);

    private readonly Dictionary<string, object?> _fields = new()
    {
        ["CreatedDate"] = 1_765_000_000_000L, ["CreatedById"] = "005000000000001", ["Order_Number__c"] = "42",
        ["Carrier__c"] = "Acme Freight", ["Amount__c"] = 125.5, ["Shipped__c"] = true
    };

    private byte[] _payload = null!;

    [GlobalSetup]
    public void Setup() => _payload = SalesforceAvro.Encode(Schema, _fields);

    [Benchmark]
    public IReadOnlyDictionary<string, object?> Decode() => SalesforceAvro.Decode(Schema, _payload);

    [Benchmark]
    public byte[] Encode() => SalesforceAvro.Encode(Schema, _fields);
}
