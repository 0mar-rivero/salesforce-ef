using Avro;
using Eventbus.V1;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.Extensions.Options;
using NSubstitute;
using Salesforce.Authentication;
using Salesforce.Configuration;
using Salesforce.PubSub;

namespace Salesforce.Tests;

/// <summary>Subscribing and publishing over a mocked gRPC client.</summary>
public class PubSubClientTests
{
    private const string SchemaJson = """{"type":"record","name":"E","fields":[{"name":"Name","type":["null","string"],"default":null}]}""";
    private static readonly RecordSchema Schema = (RecordSchema)Avro.Schema.Parse(SchemaJson);

    private readonly ISalesforceTokenProvider _tokens = Substitute.For<ISalesforceTokenProvider>();
    private readonly Eventbus.V1.PubSub.PubSubClient _grpc = Substitute.For<Eventbus.V1.PubSub.PubSubClient>();
    private readonly List<FetchRequest> _requests = [];

    public PubSubClientTests()
    {
        _tokens.GetTokenAsync(Arg.Any<ISalesforceUserContext?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new SalesforceToken("token", "https://acme.my.salesforce.com", "https://login.salesforce.com/id/00DORG/005USER"));
        _grpc.GetSchemaAsync(Arg.Any<SchemaRequest>(), Arg.Any<Metadata>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>())
            .Returns(Unary(new SchemaInfo { SchemaJson = SchemaJson, SchemaId = "s1" }));
    }

    private SalesforcePubSubClient CreateClient()
        => new(new SalesforcePubSubChannel(Options.Create(new SalesforcePubSubOptions())), _tokens,
            Options.Create(new SalesforceConfig { DomainUrl = "https://acme.my.salesforce.com", Authentication = new SalesforceAuthenticationConfig() }), Options.Create(new SalesforcePubSubOptions()))
        {
            GrpcClient = _grpc
        };

    private static AsyncUnaryCall<T> Unary<T>(T value)
        => new(Task.FromResult(value), Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => [], () => { });

    private static ConsumerEvent Event(string name, long replay)
        => new()
        {
            ReplayId = ByteString.CopyFrom(BitConverter.GetBytes(replay)),
            Event = new ProducerEvent
            {
                Id = name, SchemaId = "s1",
                Payload = ByteString.CopyFrom(SalesforceAvro.Encode(Schema, new Dictionary<string, object?> { ["Name"] = name }))
            }
        };

    /// <summary>A Subscribe call whose responses are given, step by step: a response, or an exception (thrown on read or on write).</summary>
    private AsyncDuplexStreamingCall<FetchRequest, FetchResponse> Call(Func<int, FetchResponse?> responses, Func<int, Exception?>? writeFailure = null)
    {
        var writer = Substitute.For<IClientStreamWriter<FetchRequest>>();
        var writes = 0;
        writer.WriteAsync(Arg.Any<FetchRequest>()).Returns(ci =>
        {
            _requests.Add(ci.Arg<FetchRequest>());
            return writeFailure?.Invoke(writes++) is { } e ? Task.FromException(e) : Task.CompletedTask;
        });
        writer.WriteAsync(Arg.Any<FetchRequest>(), Arg.Any<CancellationToken>()).Returns(ci => writer.WriteAsync(ci.Arg<FetchRequest>()));

        var reader = Substitute.For<IAsyncStreamReader<FetchResponse>>();
        var reads = 0;
        FetchResponse? current = null;
        reader.MoveNext(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            current = responses(reads++);
            return Task.FromResult(current != null);
        });
        reader.Current.Returns(_ => current!);
        return new AsyncDuplexStreamingCall<FetchRequest, FetchResponse>(
            writer, reader, Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => [], () => { });
    }

    [Fact]
    public async Task A_failed_request_for_the_next_batch_resumes_after_the_last_event()
    {
        // The first batch is delivered; asking for the next fails (an expired session).
        var first = Call(i => i == 0 ? new FetchResponse { Events = { Event("a", 1) }, PendingNumRequested = 0 } : null,
            i => i == 1 ? new RpcException(new Status(StatusCode.Unauthenticated, "expired")) : null);
        var second = Call(i => i == 0 ? new FetchResponse { Events = { Event("b", 2) }, PendingNumRequested = 99 } : throw new InvalidOperationException("done"));
        _grpc.Subscribe(Arg.Any<Metadata>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>()).Returns(first, second);

        var received = new List<SalesforceEvent>();
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var e in CreateClient().SubscribeAsync("/event/E__e"))
            {
                received.Add(e);
            }
        });

        Assert.Equal("done", exception.Message);
        Assert.Equal(["a", "b"], received.Select(e => (string?)e.Fields["Name"]));
        // Resubscribed after "a", with a new token.
        var resume = _requests.Last(r => r.ReplayPreset == ReplayPreset.Custom);
        Assert.Equal(BitConverter.GetBytes(1L), resume.ReplayId.ToByteArray());
        await _tokens.Received(1).GetTokenAsync(Arg.Any<ISalesforceUserContext?>(), true, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_stream_the_server_keeps_closing_ends_after_the_reconnect_limit()
    {
        var closing = Call(_ => null);
        _grpc.Subscribe(Arg.Any<Metadata>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>()).Returns(closing);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in CreateClient().SubscribeAsync("/event/E__e", new SalesforceSubscribeOptions { MaxReconnectAttempts = 0 }))
            {
            }
        });

        Assert.Contains("closed the subscription", exception.Message);
        _grpc.Received(1).Subscribe(Arg.Any<Metadata>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Published_events_get_their_creator_or_an_actionable_error()
    {
        var platformEvent = (RecordSchema)Avro.Schema.Parse("""
            {"type":"record","name":"P","fields":[{"name":"CreatedDate","type":"long"},{"name":"CreatedById","type":"string"}]}
            """);

        var complete = SalesforcePubSubClient.CompleteEvent(platformEvent, new Dictionary<string, object?>(), "005USER");
        Assert.Equal("005USER", complete["CreatedById"]);
        Assert.IsType<long>(complete["CreatedDate"]);

        var exception = Assert.Throws<ArgumentException>(() => SalesforcePubSubClient.CompleteEvent(platformEvent, new Dictionary<string, object?>(), null));
        Assert.Contains("give CreatedById", exception.Message);
        Assert.Equal("005X", SalesforcePubSubClient.CompleteEvent(platformEvent, new Dictionary<string, object?> { ["CreatedById"] = "005X" }, null)["CreatedById"]);
    }
}
