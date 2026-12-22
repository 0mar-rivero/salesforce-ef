using Avro;
using Eventbus.V1;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.Extensions.Options;
using NSubstitute;
using Sussman.Salesforce.Authentication;
using Sussman.Salesforce.Configuration;
using Sussman.Salesforce.PubSub;

namespace Sussman.Salesforce.Tests;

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
            .Returns(new SalesforceToken { AccessToken = "token", InstanceUrl = "https://acme.my.salesforce.com", Id = "https://login.salesforce.com/id/00DORG/005USER" });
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

    private readonly List<ManagedFetchRequest> _managedRequests = [];

    /// <summary>A ManagedSubscribe call: responses step by step (null ends the stream; <paramref name="hangAfter"/> reads never complete).</summary>
    private AsyncDuplexStreamingCall<ManagedFetchRequest, ManagedFetchResponse> ManagedCall(Func<int, ManagedFetchResponse?> responses, int hangAfter = int.MaxValue)
    {
        var writer = Substitute.For<IClientStreamWriter<ManagedFetchRequest>>();
        writer.WriteAsync(Arg.Any<ManagedFetchRequest>()).Returns(ci =>
        {
            _managedRequests.Add(ci.Arg<ManagedFetchRequest>());
            return Task.CompletedTask;
        });
        writer.WriteAsync(Arg.Any<ManagedFetchRequest>(), Arg.Any<CancellationToken>()).Returns(ci => writer.WriteAsync(ci.Arg<ManagedFetchRequest>()));

        var reader = Substitute.For<IAsyncStreamReader<ManagedFetchResponse>>();
        var reads = 0;
        ManagedFetchResponse? current = null;
        reader.MoveNext(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (reads >= hangAfter)
            {
                return new TaskCompletionSource<bool>().Task;
            }

            current = responses(reads++);
            return Task.FromResult(current != null);
        });
        reader.Current.Returns(_ => current!);
        return new AsyncDuplexStreamingCall<ManagedFetchRequest, ManagedFetchResponse>(
            writer, reader, Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => [], () => { });
    }

#pragma warning disable SFEXP001 // Managed subscriptions are experimental.
    [Fact]
    public async Task Managed_subscriptions_commit_each_batch_once_it_was_delivered()
    {
        var latest = ByteString.CopyFrom(BitConverter.GetBytes(9L));
        var call = ManagedCall(i => i switch
        {
            0 => new ManagedFetchResponse { Events = { Event("a", 1), Event("b", 2) }, PendingNumRequested = 0 },
            // The commit's acknowledgment, with a latest replay id ahead of events still to come: not a batch, not committed.
            1 => new ManagedFetchResponse
            {
                CommitResponse = new CommitReplayResponse { ReplayId = ByteString.CopyFrom(BitConverter.GetBytes(2L)) },
                LatestReplayId = ByteString.CopyFrom(BitConverter.GetBytes(500L))
            },
            // A quiet topic: an empty batch with Salesforce's latest replay id.
            2 => new ManagedFetchResponse { LatestReplayId = latest, PendingNumRequested = 5 },
            3 => new ManagedFetchResponse { Events = { Event("c", 10) }, PendingNumRequested = 4 },
            _ => throw new InvalidOperationException("done")
        });
        _grpc.ManagedSubscribe(Arg.Any<Metadata>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>()).Returns(call);

        var received = new List<string?>();
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var e in CreateClient().SubscribeManagedAsync("Order_Sync", new SalesforceManagedSubscribeOptions { BatchSize = 5 }))
            {
                received.Add((string?)e.Fields["Name"]);
            }
        });

        Assert.Equal("done", exception.Message);
        Assert.Equal(["a", "b", "c"], received);
        Assert.Equal("Order_Sync", _managedRequests[0].DeveloperName);
        Assert.Equal(5, _managedRequests[0].NumRequested);

        // After "a" and "b" were delivered: commit 2, then ask for more. After the empty batch: commit the latest (9).
        var commits = _managedRequests.Where(r => r.CommitReplayIdRequest != null).Select(r => BitConverter.ToInt64(r.CommitReplayIdRequest.ReplayId.ToByteArray())).ToList();
        Assert.Equal([2L, 9L, 10L], commits);
        Assert.Equal(5, _managedRequests[2].NumRequested);
    }

    [Fact]
    public async Task Stopping_a_managed_subscription_commits_what_was_processed_and_closes_it()
    {
        var call = ManagedCall(i => i == 0
            ? new ManagedFetchResponse { Events = { Event("a", 1), Event("b", 2), Event("c", 3) }, PendingNumRequested = 0 }
            : null);
        _grpc.ManagedSubscribe(Arg.Any<Metadata>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>()).Returns(call);

        await foreach (var e in CreateClient().SubscribeManagedAsync("Order_Sync"))
        {
            if ((string?)e.Fields["Name"] == "b")
            {
                break; // "b" may not be finished: "a" is
            }
        }

        var commit = Assert.Single(_managedRequests, r => r.CommitReplayIdRequest != null);
        Assert.Equal(1L, BitConverter.ToInt64(commit.CommitReplayIdRequest.ReplayId.ToByteArray()));
        await call.RequestStream.Received(1).CompleteAsync();
    }

    [Fact]
    public async Task Managed_subscriptions_by_Id_and_rejected_commits_reconnect()
    {
        var call = ManagedCall(i => i == 0
            ? new ManagedFetchResponse { Events = { Event("a", 1) }, PendingNumRequested = 9 }
            : new ManagedFetchResponse { CommitResponse = new CommitReplayResponse { Error = new Error { Code = ErrorCode.Unknown, Msg = "commit rejected" } } });
        _grpc.ManagedSubscribe(Arg.Any<Metadata>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>()).Returns(call);

        // Reconnected rather than ended: with no reconnection allowed, the transient error surfaces.
        var exception = await Assert.ThrowsAsync<SalesforcePubSubException>(async () =>
        {
            await foreach (var _ in CreateClient().SubscribeManagedAsync("18xg80000017nEjAAI", new SalesforceManagedSubscribeOptions { MaxReconnectAttempts = 0 }))
            {
            }
        });

        Assert.Equal(("Aborted", true), (exception.StatusCode, exception.IsTransient));
        Assert.Contains("commit rejected", exception.Message);
        Assert.IsType<RpcException>(exception.InnerException);
        Assert.Equal("18xg80000017nEjAAI", _managedRequests[0].SubscriptionId);

        // A name that merely starts like an Id is a developer name.
        _managedRequests.Clear();
        var other = ManagedCall(_ => null);
        _grpc.ManagedSubscribe(Arg.Any<Metadata>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>()).Returns(other);
        await Assert.ThrowsAsync<SalesforcePubSubException>(async () =>
        {
            await foreach (var _ in CreateClient().SubscribeManagedAsync("18xOrders_Sync1", new SalesforceManagedSubscribeOptions { MaxReconnectAttempts = 0 }))
            {
            }
        });
        Assert.Equal("18xOrders_Sync1", _managedRequests[0].DeveloperName);
    }

    [Fact]
    public async Task A_canceled_managed_subscription_still_commits_what_was_processed()
    {
        var call = ManagedCall(i => new ManagedFetchResponse { Events = { Event("a", 1), Event("b", 2) }, PendingNumRequested = 8 }, hangAfter: 1);
        _grpc.ManagedSubscribe(Arg.Any<Metadata>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>()).Returns(call);
        using var cancel = new CancellationTokenSource();

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var e in CreateClient().SubscribeManagedAsync("Order_Sync", cancellationToken: cancel.Token))
            {
                if ((string?)e.Fields["Name"] == "b")
                {
                    // Processed: shutting down while waiting for more.
                    cancel.CancelAfter(50);
                }
            }
        });

        // Both were processed (the consumer asked for more): committed, on the call that wasn't canceled.
        var commit = Assert.Single(_managedRequests, r => r.CommitReplayIdRequest != null);
        Assert.Equal(2L, BitConverter.ToInt64(commit.CommitReplayIdRequest.ReplayId.ToByteArray()));
        await call.RequestStream.Received(1).CompleteAsync();
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(3), "Stopping without a commit to acknowledge doesn't wait.");
    }
#pragma warning restore SFEXP001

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

        var exception = await Assert.ThrowsAsync<SalesforcePubSubException>(async () =>
        {
            await foreach (var _ in CreateClient().SubscribeAsync("/event/E__e", new SalesforceSubscribeOptions { MaxReconnectAttempts = 0 }))
            {
            }
        });

        Assert.Equal((null, true), (exception.StatusCode, exception.IsTransient));
        Assert.Contains("closed the subscription", exception.Message);
        _grpc.Received(1).Subscribe(Arg.Any<Metadata>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>());
    }

    private static AsyncUnaryCall<T> FailedCall<T>(Exception exception)
        => new(Task.FromException<T>(exception), Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => [], () => { });

    private async Task<Exception> SubscriptionFailureAsync(SalesforceSubscribeOptions? options = null, CancellationToken cancellationToken = default)
        => (await Record.ExceptionAsync(async () =>
        {
            await foreach (var _ in CreateClient().SubscribeAsync("/event/E__e", options, cancellationToken))
            {
            }
        }))!;

    [Fact]
    public async Task A_gRPC_failure_is_a_SalesforcePubSubException()
    {
        var notFound = new RpcException(new Status(StatusCode.NotFound, "no such topic"));
        _grpc.GetTopicAsync(Arg.Any<TopicRequest>(), Arg.Any<Metadata>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>()).Returns(_ => FailedCall<TopicInfo>(notFound));
        var failed = Call(_ => throw notFound);
        _grpc.Subscribe(Arg.Any<Metadata>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>()).Returns(failed);

        foreach (var exception in new[]
                 {
                     await Record.ExceptionAsync(() => CreateClient().GetTopicAsync("/event/E__e")),
                     await Record.ExceptionAsync(() => CreateClient().PublishAsync("/event/E__e", [new Dictionary<string, object?> { ["Name"] = "a" }])),
                     await SubscriptionFailureAsync()
                 })
        {
            var failure = Assert.IsType<SalesforcePubSubException>(exception);
            Assert.Equal(("NotFound", false), (failure.StatusCode, failure.IsTransient));
            Assert.Contains("/event/E__e", failure.Message);
            Assert.Contains("no such topic", failure.Message);
            Assert.DoesNotContain("token", failure.ToString());
            Assert.Same(notFound, failure.InnerException);
        }

        // Not transient: not reconnected.
        _grpc.Received(1).Subscribe(Arg.Any<Metadata>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_transient_gRPC_failure_is_reconnected_before_it_surfaces()
    {
        var down = Call(_ => throw new RpcException(new Status(StatusCode.Unauthenticated, "expired")));
        _grpc.Subscribe(Arg.Any<Metadata>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>()).Returns(down);

        var failure = Assert.IsType<SalesforcePubSubException>(await SubscriptionFailureAsync(new SalesforceSubscribeOptions { MaxReconnectAttempts = 2 }));

        Assert.Equal("Unauthenticated", failure.StatusCode);
        _grpc.Received(3).Subscribe(Arg.Any<Metadata>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_canceled_subscription_is_an_OperationCanceledException_with_the_caller_s_token()
    {
        using var cancellation = new CancellationTokenSource();
        var canceled = Call(_ =>
        {
            cancellation.Cancel();
            throw new RpcException(new Status(StatusCode.Cancelled, "Call canceled by the client."));
        });
        _grpc.Subscribe(Arg.Any<Metadata>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>()).Returns(canceled);

        var exception = Assert.IsAssignableFrom<OperationCanceledException>(await SubscriptionFailureAsync(cancellationToken: cancellation.Token));

        Assert.Equal(cancellation.Token, exception.CancellationToken);
    }

    [Fact]
    public async Task Events_and_schemas_that_can_t_be_read_are_SalesforceExceptions()
    {
        var truncated = Event("a", 1);
        truncated.Event.Payload = ByteString.CopyFrom(2, 200);
        var call = Call(_ => new FetchResponse { Events = { truncated } });
        _grpc.Subscribe(Arg.Any<Metadata>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>()).Returns(call);
        Assert.Contains("couldn't be decoded", Assert.IsType<SalesforceException>(await SubscriptionFailureAsync()).Message);

        _grpc.GetSchemaAsync(Arg.Any<SchemaRequest>(), Arg.Any<Metadata>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>())
            .Returns(Unary(new SchemaInfo { SchemaJson = "{}", SchemaId = "bad-schema" }));
        var unknown = Event("a", 1);
        unknown.Event.SchemaId = "bad-schema";
        var other = Call(_ => new FetchResponse { Events = { unknown } });
        _grpc.Subscribe(Arg.Any<Metadata>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>()).Returns(other);
        Assert.Contains("bad-schema", Assert.IsType<SalesforceException>(await SubscriptionFailureAsync()).Message);
    }

    [Fact]
    public async Task A_canceled_publish_is_an_OperationCanceledException()
    {
        using var cancellation = new CancellationTokenSource();
        _grpc.GetTopicAsync(Arg.Any<TopicRequest>(), Arg.Any<Metadata>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                // Canceled while the call runs: gRPC reports it as a Cancelled status.
                cancellation.Cancel();
                return new AsyncUnaryCall<TopicInfo>(
                    Task.FromException<TopicInfo>(new RpcException(new Status(StatusCode.Cancelled, "Call canceled by the client."))),
                    Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => [], () => { });
            });

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CreateClient().PublishAsync("/event/E__e", [new Dictionary<string, object?> { ["Name"] = "a" }], cancellation.Token));

        Assert.Equal(cancellation.Token, exception.CancellationToken);
        Assert.IsType<RpcException>(exception.InnerException);
    }

    private static AsyncUnaryCall<T> CanceledCall<T>(CancellationTokenSource cancellation)
    {
        // Canceled while the call runs: gRPC reports it as a Cancelled status.
        cancellation.Cancel();
        return new AsyncUnaryCall<T>(
            Task.FromException<T>(new RpcException(new Status(StatusCode.Cancelled, "Call canceled by the client."))),
            Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => [], () => { });
    }

    [Fact]
    public async Task Canceled_topic_reads_and_publish_calls_are_OperationCanceledExceptions()
    {
        using var topicCancellation = new CancellationTokenSource();
        _grpc.GetTopicAsync(Arg.Any<TopicRequest>(), Arg.Any<Metadata>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>())
            .Returns(_ => CanceledCall<TopicInfo>(topicCancellation));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateClient().GetTopicAsync("/event/E__e", topicCancellation.Token));

        // Canceled during the Publish call itself, after the topic and schema were read.
        using var publishCancellation = new CancellationTokenSource();
        _grpc.GetTopicAsync(Arg.Any<TopicRequest>(), Arg.Any<Metadata>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>())
            .Returns(Unary(new TopicInfo { TopicName = "/event/E__e", SchemaId = "s1" }));
        _grpc.PublishAsync(Arg.Any<PublishRequest>(), Arg.Any<Metadata>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>())
            .Returns(_ => CanceledCall<PublishResponse>(publishCancellation));
        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CreateClient().PublishAsync("/event/E__e", [new Dictionary<string, object?> { ["Name"] = "a" }], publishCancellation.Token));
        Assert.Equal(publishCancellation.Token, exception.CancellationToken);
    }

    /// <summary>A rejected token: nothing was done, so the call is made once more after signing in again.</summary>
    [Theory]
    [InlineData("topic", StatusCode.Unauthenticated, 1, true)]
    [InlineData("topic", StatusCode.Unauthenticated, 2, false)]
    [InlineData("publish's topic", StatusCode.Unauthenticated, 1, true)]
    [InlineData("publish", StatusCode.Unauthenticated, 1, true)]
    [InlineData("publish", StatusCode.Unauthenticated, 2, false)]
    [InlineData("publish", StatusCode.Unavailable, 1, false)]
    [InlineData("publish", StatusCode.DeadlineExceeded, 1, false)]
    [InlineData("publish", StatusCode.Internal, 1, false)]
    public async Task Only_a_rejected_token_makes_a_call_again(string fails, StatusCode status, int times, bool succeeds)
    {
        _tokens.GetTokenAsync(Arg.Any<ISalesforceUserContext?>(), true, Arg.Any<CancellationToken>())
            .Returns(new SalesforceToken { AccessToken = "new", InstanceUrl = "https://x.my.salesforce.com", Id = "https://login.salesforce.com/id/00D/005" });
        var tokens = new List<string>();
        AsyncUnaryCall<T> Answer<T>(NSubstitute.Core.CallInfo call, bool failing, T value)
        {
            if (!failing)
            {
                return Unary(value);
            }

            tokens.Add(call.Arg<Metadata>().Single(e => e.Key == "accesstoken").Value);
            return tokens.Count <= times ? FailedCall<T>(new RpcException(new Status(status, "no"))) : Unary(value);
        }

        _grpc.GetTopicAsync(Arg.Any<TopicRequest>(), Arg.Any<Metadata>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>())
            .Returns(call => Answer(call, fails != "publish", new TopicInfo { TopicName = "/event/E__e", SchemaId = "s1" }));
        _grpc.PublishAsync(Arg.Any<PublishRequest>(), Arg.Any<Metadata>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>())
            .Returns(call => Answer(call, fails == "publish", new PublishResponse()));

        Task CallAsync() => fails == "topic"
            ? CreateClient().GetTopicAsync("/event/E__e")
            : CreateClient().PublishAsync("/event/E__e", [new Dictionary<string, object?> { ["Name"] = "a" }]);

        if (succeeds)
        {
            await CallAsync();
        }
        else
        {
            Assert.Equal(status.ToString(), (await Assert.ThrowsAsync<SalesforcePubSubException>(CallAsync)).StatusCode?.ToString());
        }

        Assert.Equal(status == StatusCode.Unauthenticated ? 2 : 1, tokens.Count);
        Assert.Equal(status == StatusCode.Unauthenticated ? "new" : tokens[0], tokens[^1]);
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
