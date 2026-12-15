# Trimming and Native AOT

The API clients (`Sussman.Salesforce.*`: Core, REST, Bulk, SOAP, Pub/Sub, Tooling, GraphQL, Analytics) are trimming- and Native AOT-compatible (`IsAotCompatible`). Their JSON comes from source-generated metadata, so a trimmed or AOT app (a worker, a function) can use them without reflection. The EF Core provider isn't, as EF Core itself isn't.

- **Your own types:** where the clients take or return your types, they use reflection only where it's enabled (not in a trimmed or AOT app). This covers:
  - an Apex REST body or result (`CallApexAsync<T>`)
  - an action's output (`GetOutput<T>`)
  - GraphQL variables
  - a Tooling record
  - a composite subrequest's body
  - a report's metadata (`CreateReportAsync(object)`)

  In a trimmed or AOT app, pass and read JSON instead:

  ```csharp
  var body = JsonContent.Create(order, MyJsonContext.Default.Order);          // your source-generated metadata
  var result = await client.CallApexAsync<JsonElement>(HttpMethod.Post, "orders", body);
  var created = result.Deserialize(MyJsonContext.Default.OrderResult);
  ```

  `JsonElement` and `JsonNode` work everywhere, as do report rows (`RowsAs<T>` keeps `T`'s properties). So do dictionaries of values, for record fields, inputs and variables, where the values are:
  - strings, numbers, booleans, dates and times, `Guid`, `Uri` or byte arrays
  - lists and arrays of these, or nested dictionaries

  An enum, or a type of your own, needs converting first (e.g. `ToString()`).
- **Build warnings:** HybridCache, which caches tokens, reports trim and AOT warnings (IL2026, IL2070, IL3050) of its own default serializer. The clients register a source-generated one for their tokens, so those warnings don't affect them.
- **Pub/Sub:** its client depends on gRPC (Grpc.Net.Client, Google.Protobuf) and Apache Avro. Avro parses event schemas with Newtonsoft.Json, which reports trim and AOT warnings (IL2xxx, IL3050) of its own reflection-based serialization. In CI, the trimmed and Native AOT apps publish and subscribe over a stub gRPC server, with Avro payloads encoded and decoded against a schema, and that works. There are no warnings from gRPC, Protobuf or Avro themselves. The live Pub/Sub API (TLS, long-lived streams, Salesforce's schemas) isn't run this way, so test your own app's use.
- **CI:** the client tests also run with reflection-based JSON off, as these apps run them. An app over every client package (`eng/TrimSmoke`) is published trimmed and as a Native AOT binary (linux-x64). Both must publish without trim or AOT warnings in the clients. Then each runs one call per client against a stub org and must print the expected results. The calls are a REST query, save, composite request and limits; a Bulk query job; a SOAP undelete; Tooling and GraphQL queries; listing reports; and publishing and subscribing to a Platform Event. The other libraries' warnings are listed in the log.
