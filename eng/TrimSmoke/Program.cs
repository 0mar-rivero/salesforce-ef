using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Eventbus.V1;
using Google.Protobuf;
using Grpc.Net.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Sussman.Salesforce.Analytics;
using Sussman.Salesforce.Authentication;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Configuration;
using Sussman.Salesforce.GraphQL;
using Sussman.Salesforce.PubSub;
using Sussman.Salesforce.Rest;
using Sussman.Salesforce.Soap;
using Sussman.Salesforce.Tooling;

// A trimmed (and Native AOT) app over every client package, against a stub org, with reflection-based JSON off (as in
// trimmed and Native AOT apps). REST: signs in, queries, saves, runs a composite request and reads the limits; Bulk: a
// query job; SOAP: an undelete; Tooling and GraphQL: a query each; Reports: lists them; Pub/Sub: publishes an event and
// subscribes to it, over gRPC (protobuf) with Avro payloads. Prints one line ending in OK, or fails.
var services = new ServiceCollection();
services.AddSalesforce(c =>
    {
        c.DomainUrl = "https://example.my.salesforce.com";
        c.Authentication = new SalesforceAuthenticationConfig { ClientId = "id", ClientSecret = "secret" };
    })
    .AddRestClient()
    .AddBulkClient()
    .AddPubSubClient()
    .AddSoapClient()
    .AddToolingClient()
    .AddGraphQLClient()
    .AddReportsClient()
    .Services.ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => new Stub()));
await using var provider = services.BuildServiceProvider();
await using var scope = provider.CreateAsyncScope();
var sp = scope.ServiceProvider;

var client = sp.GetRequiredService<ISalesforceClient>();
var result = await client.ExecuteSoqlAsync("SELECT Id, Name FROM Account");
var id = await client.CreateAsync("Account", new Dictionary<string, object?> { ["Name"] = "Acme", ["NumberOfEmployees"] = 12, ["AnnualRevenue"] = 1.5m });
var composite = await client.ExecuteCompositeAsync([new SalesforceCompositeSubrequest("PATCH", "sobjects/Account/" + id, "u", new Dictionary<string, object?> { ["Name"] = "Acme 2" })]);
var limits = await client.GetLimitsAsync();

var bulkRows = new List<IReadOnlyDictionary<string, string?>>();
await foreach (var row in sp.GetRequiredService<ISalesforceBulkClient>().QueryAsync("SELECT Id, Name FROM Account"))
{
    bulkRows.Add(row);
}

var undeleted = await sp.GetRequiredService<ISalesforceSoapClient>().UndeleteAsync(["001000000000002AAA"]);
var toolingRecords = await sp.GetRequiredService<ISalesforceToolingClient>().QueryAsync("SELECT Id, Name FROM ApexClass");
var graphQL = await sp.GetRequiredService<ISalesforceGraphQLClient>().ExecuteAsync(
    "query($n: Int) { uiapi { query { Account(first: $n) { edges { node { Id } } } } } }", new Dictionary<string, object?> { ["n"] = 1 });
var reports = await sp.GetRequiredService<ISalesforceReportsClient>().ListReportsAsync();

// The registered Pub/Sub client opens a gRPC channel to Salesforce; this one is the same client over a stub server.
_ = sp.GetRequiredService<ISalesforcePubSubClient>();
var pubSub = new SalesforcePubSubClient(
    sp.GetRequiredService<SalesforcePubSubChannel>(), sp.GetRequiredService<ISalesforceTokenProvider>(),
    sp.GetRequiredService<IOptions<SalesforceConfig>>(), sp.GetRequiredService<IOptions<SalesforcePubSubOptions>>())
{
    GrpcClient = new(GrpcChannel.ForAddress("https://api.pubsub.salesforce.com", new GrpcChannelOptions { HttpHandler = new GrpcStub() }))
};
var published = await pubSub.PublishAsync("/event/Order__e", [new Dictionary<string, object?> { ["Name__c"] = "Order 1", ["Amount__c"] = 9.5 }]);
SalesforceEvent? received = null;
await foreach (var e in pubSub.SubscribeAsync("/event/Order__e"))
{
    received = e;
    break;
}

Console.WriteLine(string.Join(' ',
    result.Records[0].GetProperty("Name").GetString(), id, composite[0].HttpStatusCode, limits["DailyApiRequests"].Remaining,
    bulkRows[0]["Name"], undeleted[0].IsSuccess ? "undeleted" : "not undeleted", toolingRecords[0].GetProperty("Name").GetString(),
    graphQL.Data.GetProperty("uiapi").GetProperty("query").GetProperty("Account").GetProperty("edges")[0].GetProperty("node").GetProperty("Id").GetString(),
    reports[0].Name, published[0].Error ?? "published", received!.EventName, received.Fields["Name__c"], received.Fields["Amount__c"], received.Fields["CreatedById"],
    "OK"));

// The org's REST, Bulk, SOAP, Tooling, GraphQL and Reports endpoints; anything else is a 404.
sealed partial class Stub : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath.TrimEnd('/');
        var data = DataPath().Match(path) is { Success: true } m ? m.Groups[1].Value : null;
        (HttpStatusCode, string, string)? response = (path, data) switch
        {
            ("/services/oauth2/token", _) => Json("""{"access_token":"t","instance_url":"https://example.my.salesforce.com","id":"https://login.salesforce.com/id/00D000000000001AAA/005000000000001AAA","token_type":"Bearer","issued_at":"0","signature":"s"}"""),
            (_, _) when path.StartsWith("/services/Soap/u/") => (HttpStatusCode.OK, "text/xml",
                """<?xml version="1.0" encoding="UTF-8"?><soapenv:Envelope xmlns:soapenv="http://schemas.xmlsoap.org/soap/envelope/" xmlns="urn:partner.soap.sforce.com"><soapenv:Body><undeleteResponse><result><id>001000000000002AAA</id><success>true</success></result></undeleteResponse></soapenv:Body></soapenv:Envelope>"""),
            (_, "query") => Json("""{"totalSize":1,"done":true,"records":[{"Id":"001A","Name":"Acme"}]}"""),
            (_, "sobjects/Account") => (HttpStatusCode.Created, "application/json", """{"id":"001B","success":true,"errors":[]}"""),
            (_, "composite") => Json("""{"compositeResponse":[{"referenceId":"u","httpStatusCode":204,"body":null}]}"""),
            (_, "limits") => Json("""{"DailyApiRequests":{"Max":15000,"Remaining":14999}}"""),
            (_, "jobs/query") => Json("""{"id":"750Q","state":"UploadComplete"}"""),
            (_, "jobs/query/750Q") => Json("""{"id":"750Q","state":"JobComplete"}"""),
            (_, "jobs/query/750Q/results") => (HttpStatusCode.OK, "text/csv", "\"Id\",\"Name\"\n\"001A\",\"Bulk Acme\"\n"),
            (_, "tooling/query") => Json("""{"size":1,"totalSize":1,"done":true,"records":[{"Id":"01p1","Name":"OrderService"}]}"""),
            (_, "graphql") => Json("""{"data":{"uiapi":{"query":{"Account":{"edges":[{"node":{"Id":"001G"}}]}}}},"errors":[]}"""),
            (_, "analytics/reports") => Json("""[{"id":"00O1","name":"Pipeline","url":"/services/data/v66.0/analytics/reports/00O1"}]"""),
            _ => null
        };
        var (status, type, body) = response
            ?? (HttpStatusCode.NotFound, "application/json", """[{"errorCode":"NOT_FOUND","message":"The requested resource does not exist"}]""");
        return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, type) });
    }

    private static (HttpStatusCode, string, string) Json(string body) => (HttpStatusCode.OK, "application/json", body);

    [GeneratedRegex(@"^/services/data/v[0-9.]+/(.*)$")]
    private static partial Regex DataPath();
}

// The Pub/Sub API's gRPC methods, over HTTP/2 frames: a topic, its Avro schema, and the published event delivered back.
sealed class GrpcStub : HttpMessageHandler
{
    private const string Schema = """
        {"type":"record","name":"Order__e","namespace":"com.sforce.eventbus","fields":[
          {"name":"CreatedDate","type":"long"},
          {"name":"CreatedById","type":"string"},
          {"name":"Name__c","type":["null","string"],"default":null},
          {"name":"Amount__c","type":["null","double"],"default":null}]}
        """;

    private ProducerEvent? _published;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        IMessage reply;
        switch (request.RequestUri!.AbsolutePath)
        {
            case "/eventbus.v1.PubSub/GetTopic":
                reply = new TopicInfo { TopicName = TopicRequest.Parser.ParseFrom(await ReadAsync(request, cancellationToken)).TopicName, SchemaId = "s1", CanPublish = true, CanSubscribe = true };
                break;
            case "/eventbus.v1.PubSub/GetSchema":
                reply = new SchemaInfo { SchemaId = SchemaRequest.Parser.ParseFrom(await ReadAsync(request, cancellationToken)).SchemaId, SchemaJson = Schema };
                break;
            case "/eventbus.v1.PubSub/Publish":
                _published = PublishRequest.Parser.ParseFrom(await ReadAsync(request, cancellationToken)).Events[0];
                reply = new PublishResponse { Results = { new PublishResult { ReplayId = ByteString.CopyFrom(1, 2, 3), CorrelationKey = _published.Id } } };
                break;
            case "/eventbus.v1.PubSub/Subscribe":
                // A bidirectional stream: its requests are read (and ignored) while it lasts.
                _ = request.Content!.CopyToAsync(Stream.Null, cancellationToken).ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
                reply = new FetchResponse { Events = { new ConsumerEvent { Event = _published, ReplayId = ByteString.CopyFrom(1, 2, 3) } }, PendingNumRequested = 0 };
                break;
            default:
                return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        var message = reply.ToByteArray();
        var frame = new byte[5 + message.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(1), (uint)message.Length);
        message.CopyTo(frame, 5);
        var content = new ByteArrayContent(frame);
        content.Headers.ContentType = new("application/grpc");
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Version = HttpVersion.Version20, Content = content };
        response.TrailingHeaders.Add("grpc-status", "0");
        return response;
    }

    // A unary request: one length-prefixed message.
    private static async Task<byte[]> ReadAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => (await request.Content!.ReadAsByteArrayAsync(cancellationToken))[5..];
}
