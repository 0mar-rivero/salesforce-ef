using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Avro;
using Eventbus.V1;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Sussman.Salesforce.Authentication;
using Sussman.Salesforce.Configuration;

namespace Sussman.Salesforce.PubSub;

/// <summary>
/// The Salesforce Pub/Sub API (gRPC): subscribe to Change Data Capture events (<c>/data/AccountChangeEvent</c>,
/// <c>/data/ChangeEvents</c>) and Platform Events (<c>/event/Order_Shipped__e</c>), and publish Platform Events.
/// </summary>
/// <remarks>Implemented by this library. Minor versions may add members; mock it rather than implementing it.</remarks>
public interface ISalesforcePubSubClient
{
    /// <summary>
    /// Subscribes to a topic and yields its events as they arrive, until <paramref name="cancellationToken"/> is canceled.
    /// A dropped connection or an expired session is resumed after the last event delivered.
    /// </summary>
    IAsyncEnumerable<SalesforceEvent> SubscribeAsync(
        string topicName, SalesforceSubscribeOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes through a managed subscription (a <c>ManagedEventSubscription</c>, by developer name or Id): Salesforce
    /// stores how far it got, so a new subscription (after a restart, on another server) resumes there. Each batch is
    /// committed when the next is asked for, i.e. once its events were all delivered: at-least-once delivery. Stopping
    /// right after receiving an event (a <c>break</c>) doesn't commit that event, which is delivered again; a subscription
    /// that never committed starts at its configured default replay (usually the latest event). A managed
    /// subscription has one subscriber at a time: while another is active (or one that just stopped hasn't expired), the
    /// connection is retried with backoff, up to <see cref="SalesforceManagedSubscribeOptions.MaxReconnectAttempts"/>.
    /// </summary>
    [Experimental(SalesforceExperimental.ManagedSubscriptions, UrlFormat = SalesforceExperimental.UrlFormat)]
    IAsyncEnumerable<SalesforceEvent> SubscribeManagedAsync(
        string subscription, SalesforceManagedSubscribeOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>A topic's schema and permissions.</summary>
    Task<SalesforceTopicInfo> GetTopicAsync(string topicName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Publishes Platform Events to a topic (<c>/event/My_Event__e</c>), each given as its fields by name.
    /// <c>CreatedDate</c> and <c>CreatedById</c> are filled in when not given.
    /// </summary>
    Task<IReadOnlyList<SalesforcePublishResult>> PublishAsync(
        string topicName, IReadOnlyList<IReadOnlyDictionary<string, object?>> events, CancellationToken cancellationToken = default);
}

/// <summary>The gRPC channel to the Pub/Sub API, shared by the clients (registered as a singleton).</summary>
internal sealed class SalesforcePubSubChannel(IOptions<SalesforcePubSubOptions> options) : IDisposable
{
    private readonly Lazy<GrpcChannel> _channel = new(() => GrpcChannel.ForAddress(options.Value.Endpoint, new GrpcChannelOptions
    {
        // Event payloads can be large (up to 1 MB per event, 100 events per batch).
        MaxReceiveMessageSize = 128 * 1024 * 1024
    }));

    internal GrpcChannel Channel => _channel.Value;

    public void Dispose()
    {
        if (_channel.IsValueCreated)
        {
            _channel.Value.Dispose();
        }
    }
}

/// <summary>
/// <see cref="ISalesforcePubSubClient"/> over the gRPC API, authenticated like the other Salesforce clients. Register it with
/// <c>services.AddSalesforce().AddPubSubClient()</c>.
/// </summary>
public sealed class SalesforcePubSubClient : ISalesforcePubSubClient
{
    private readonly SalesforcePubSubChannel _channel;
    private readonly ISalesforceTokenProvider _tokens;
    private readonly IOptions<SalesforceConfig> _config;
    private readonly IOptions<SalesforcePubSubOptions> _options;
    private readonly ISalesforceUserContext? _userContext;

    internal SalesforcePubSubClient(
        SalesforcePubSubChannel channel,
        ISalesforceTokenProvider tokens,
        IOptions<SalesforceConfig> config,
        IOptions<SalesforcePubSubOptions> options,
        ISalesforceUserContext? userContext = null)
    {
        _channel = channel;
        _tokens = tokens;
        _config = config;
        _options = options;
        _userContext = userContext;
    }

    // Schemas are immutable per id: shared by every client of the process.
    private static readonly ConcurrentDictionary<string, RecordSchema> Schemas = new();

    private Eventbus.V1.PubSub.PubSubClient Grpc => GrpcClient ?? new(_channel.Channel);

    /// <summary>For tests: the gRPC client to use instead of one over the channel.</summary>
    internal Eventbus.V1.PubSub.PubSubClient? GrpcClient { get; init; }

    public IAsyncEnumerable<SalesforceEvent> SubscribeAsync(
        string topicName, SalesforceSubscribeOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topicName);
        options ??= new SalesforceSubscribeOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(options.BatchSize, 1, nameof(options));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.BatchSize, 100, nameof(options));

        // Each connection resumes after the last event delivered.
        var replayAfter = options.ReplayAfter is { } stored ? ByteString.FromBase64(stored) : null;
        return StreamAsync(
            $"the subscription to '{topicName}'",
            async (refresh, ct) => await SubscribeOnceAsync(topicName, options, replayAfter, refresh, ct).ConfigureAwait(false),
            options.MaxReconnectAttempts,
            e => replayAfter = ByteString.FromBase64(e.ReplayId),
            retryAlreadyExists: false,
            cancellationToken);
    }

    [Experimental(SalesforceExperimental.ManagedSubscriptions, UrlFormat = SalesforceExperimental.UrlFormat)]
    public IAsyncEnumerable<SalesforceEvent> SubscribeManagedAsync(
        string subscription, SalesforceManagedSubscribeOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subscription);
        options ??= new SalesforceManagedSubscribeOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(options.BatchSize, 1, nameof(options));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.BatchSize, 100, nameof(options));

        // Salesforce resumes each connection after the last committed event.
        return StreamAsync(
            $"the managed subscription '{subscription}'",
            async (refresh, ct) => await ManagedSubscribeOnceAsync(subscription, options, refresh, ct).ConfigureAwait(false),
            options.MaxReconnectAttempts,
            null,
            // One consumer at a time: a subscriber that just stopped (a restart) holds the subscription until it expires.
            retryAlreadyExists: true,
            cancellationToken);
    }

    /// <summary>
    /// Streams events over successive connections: every step of a connection (opening it, asking for events,
    /// receiving and decoding them) can fail with a dropped connection or an expired session, and is resumed.
    /// </summary>
    private static async IAsyncEnumerable<SalesforceEvent> StreamAsync(
        string description,
        Func<bool, CancellationToken, Task<IEventStream>> open,
        int maxReconnectAttempts,
        Action<SalesforceEvent>? delivered,
        bool retryAlreadyExists,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var failures = 0;
        var refreshToken = false;

        while (true)
        {
            IEventStream? stream = null;
            try
            {
                while (true)
                {
                    IReadOnlyList<SalesforceEvent>? batch;
                    try
                    {
                        stream ??= await open(refreshToken, cancellationToken).ConfigureAwait(false);
                        refreshToken = false;
                        batch = await stream.NextAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (RpcException e) when (e.StatusCode == StatusCode.Cancelled && cancellationToken.IsCancellationRequested)
                    {
                        throw new OperationCanceledException("The subscription was canceled.", e, cancellationToken);
                    }
                    catch (RpcException e) when ((IsTransient(e.StatusCode) || retryAlreadyExists && e.StatusCode == StatusCode.AlreadyExists)
                                                 && !cancellationToken.IsCancellationRequested)
                    {
                        if (++failures > maxReconnectAttempts)
                        {
                            throw SalesforcePubSubException.From($"Reading {description}", e);
                        }

                        refreshToken = e.StatusCode == StatusCode.Unauthenticated;
                        if (!refreshToken)
                        {
                            await Task.Delay(Backoff(failures), cancellationToken).ConfigureAwait(false);
                        }

                        break;
                    }
                    catch (RpcException e)
                    {
                        throw SalesforcePubSubException.From($"Reading {description}", e);
                    }

                    if (batch == null)
                    {
                        // The server closed the stream: resubscribe, but not in a tight loop if it keeps doing so.
                        if (++failures > maxReconnectAttempts)
                        {
                            throw new SalesforcePubSubException($"The Pub/Sub API closed {description} {failures} times in a row.", statusCode: null);
                        }

                        await Task.Delay(Backoff(failures), cancellationToken).ConfigureAwait(false);
                        break;
                    }

                    failures = 0;
                    foreach (var e in batch)
                    {
                        delivered?.Invoke(e);
                        yield return e;

                        // Asked for the next one: this one was processed.
                        stream.Processed(e);
                    }
                }
            }
            finally
            {
                if (stream != null)
                {
                    await stream.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>One subscribe call's stream of batches.</summary>
    private interface IEventStream : IAsyncDisposable
    {
        /// <summary>The next batch (empty for a keepalive), or null when the server closed the stream.</summary>
        Task<IReadOnlyList<SalesforceEvent>?> NextAsync(CancellationToken cancellationToken);

        /// <summary>The consumer asked for the event after this one: it's done with it.</summary>
        void Processed(SalesforceEvent e)
        {
        }
    }

    [Experimental(SalesforceExperimental.ManagedSubscriptions, UrlFormat = SalesforceExperimental.UrlFormat)]
    private async Task<IEventStream> ManagedSubscribeOnceAsync(
        string subscription, SalesforceManagedSubscribeOptions options, bool refreshToken, CancellationToken cancellationToken)
    {
        var headers = await HeadersAsync(refreshToken, cancellationToken).ConfigureAwait(false);

        // Not canceled with the consumer's token: stopping still commits what was processed, on this call.
        var call = Grpc.ManagedSubscribe(headers, cancellationToken: CancellationToken.None);
        try
        {
            // A ManagedEventSubscription Id (key prefix 18x; a developer name starts with a letter) or its developer name.
            var first = new ManagedFetchRequest { NumRequested = options.BatchSize };
            if (subscription.StartsWith("18x", StringComparison.Ordinal) && subscription.Length is 15 or 18 && subscription.All(char.IsAsciiLetterOrDigit))
            {
                first.SubscriptionId = subscription;
            }
            else
            {
                first.DeveloperName = subscription;
            }

            await call.RequestStream.WriteAsync(first).WaitAsync(cancellationToken).ConfigureAwait(false);
            return new ManagedSubscription(this, call, headers, subscription, options.BatchSize);
        }
        catch
        {
            call.Dispose();
            throw;
        }
    }

    /// <summary>
    /// One ManagedSubscribe call. Asking for the next batch first commits the batch before it, since its events were all
    /// delivered (at-least-once: a crash before then redelivers them); an empty batch commits Salesforce's latest replay
    /// id, so the position keeps up on quiet topics. The consumer's cancellation stops waiting, not the call, so stopping
    /// can still commit.
    /// </summary>
    private sealed class ManagedSubscription(
        SalesforcePubSubClient client, AsyncDuplexStreamingCall<ManagedFetchRequest, ManagedFetchResponse> call, Metadata headers,
        string subscription, int batchSize)
        : IEventStream
    {
        private bool _needsRequest;
        private ByteString? _toCommit;
        private ByteString? _processed;
        private bool _processedSinceCommit;
        private Task<bool>? _pendingRead;

        public void Processed(SalesforceEvent e)
        {
            _processed = ByteString.FromBase64(e.ReplayId);
            _processedSinceCommit = true;
        }

        private async Task CommitAsync(ByteString replayId, CancellationToken cancellationToken)
        {
            await call.RequestStream.WriteAsync(new ManagedFetchRequest
            {
                CommitReplayIdRequest = new CommitReplayRequest { CommitRequestId = Guid.NewGuid().ToString("N"), ReplayId = replayId }
            }).WaitAsync(cancellationToken).ConfigureAwait(false);
            _processedSinceCommit = false;
        }

        /// <summary>The next response; a cancellation stops waiting for it, and the read stays pending for later.</summary>
        private async Task<bool> ReadAsync(CancellationToken cancellationToken)
        {
            _pendingRead ??= call.ResponseStream.MoveNext(CancellationToken.None);
            var read = await _pendingRead.WaitAsync(cancellationToken).ConfigureAwait(false);
            _pendingRead = null;
            return read;
        }

        public async Task<IReadOnlyList<SalesforceEvent>?> NextAsync(CancellationToken cancellationToken)
        {
            if (_toCommit != null)
            {
                await CommitAsync(_toCommit, cancellationToken).ConfigureAwait(false);
                _toCommit = null;
            }

            if (_needsRequest)
            {
                await call.RequestStream.WriteAsync(new ManagedFetchRequest { NumRequested = batchSize }).WaitAsync(cancellationToken).ConfigureAwait(false);
                _needsRequest = false;
            }

            while (true)
            {
                if (!await ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    return null;
                }

                var response = call.ResponseStream.Current;
                if (response.CommitResponse is { Error: { } error })
                {
                    // Reconnects (with backoff) and resumes after the last committed event: those after it come again.
                    throw new RpcException(new Status(StatusCode.Aborted,
                        $"Salesforce couldn't commit the position of managed subscription '{subscription}': {error.Code}: {error.Msg}"));
                }

                // A commit acknowledgment isn't a batch (its latest replay id may be ahead of events still to come).
                if (response.Events.Count == 0 && response.CommitResponse != null)
                {
                    continue;
                }

                var events = new List<SalesforceEvent>(response.Events.Count);
                foreach (var consumed in response.Events)
                {
                    events.Add(await client.DecodeAsync("managed:" + subscription, consumed, headers, cancellationToken).ConfigureAwait(false));
                }

                _toCommit = response.Events.Count > 0 ? response.Events[^1].ReplayId : response.LatestReplayId.IsEmpty ? null : response.LatestReplayId;
                _needsRequest = response.PendingNumRequested == 0;
                return events;
            }
        }

        /// <summary>
        /// Stopping (a break, an exception, a cancellation): commits the events the consumer was done with since the last
        /// commit (not the last one it got, which it may not have finished: it's delivered again), then closes the stream,
        /// so Salesforce frees the subscription for the next subscriber right away.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var committed = false;
                if (_processedSinceCommit && _processed != null)
                {
                    await CommitAsync(_processed, timeout.Token).ConfigureAwait(false);
                    committed = true;
                }

                await call.RequestStream.CompleteAsync().WaitAsync(timeout.Token).ConfigureAwait(false);

                // Only a commit is waited for: its acknowledgment (or the end of the stream), briefly.
                while (committed && await ReadAsync(timeout.Token).ConfigureAwait(false) && call.ResponseStream.Current.CommitResponse == null)
                {
                }
            }
            catch (Exception e) when (e is RpcException or OperationCanceledException or InvalidOperationException or IOException or TimeoutException)
            {
                // Best effort: an uncommitted event is delivered again.
            }
            finally
            {
                call.Dispose();
            }
        }
    }

    internal static bool IsTransient(StatusCode code)
        => code is StatusCode.Unauthenticated or StatusCode.Unavailable or StatusCode.Internal or StatusCode.DeadlineExceeded
            or StatusCode.ResourceExhausted or StatusCode.Aborted;

    private static TimeSpan Backoff(int failures) => TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, failures)));

    private async Task<IEventStream> SubscribeOnceAsync(
        string topicName, SalesforceSubscribeOptions options, ByteString? replayAfter, bool refreshToken, CancellationToken cancellationToken)
    {
        var headers = await HeadersAsync(refreshToken, cancellationToken).ConfigureAwait(false);
        var call = Grpc.Subscribe(headers, cancellationToken: cancellationToken);
        try
        {
            var first = new FetchRequest { TopicName = topicName, NumRequested = options.BatchSize };
            if (replayAfter != null)
            {
                first.ReplayPreset = ReplayPreset.Custom;
                first.ReplayId = replayAfter;
            }
            else
            {
                first.ReplayPreset = options.ReplayPreset == SalesforceReplayPreset.Earliest ? ReplayPreset.Earliest : ReplayPreset.Latest;
            }

            await call.RequestStream.WriteAsync(first, cancellationToken).ConfigureAwait(false);
            return new Subscription(this, call, headers, topicName, options.BatchSize);
        }
        catch
        {
            call.Dispose();
            throw;
        }
    }

    /// <summary>One Subscribe call: asks for the next batch when the previous one is delivered.</summary>
    private sealed class Subscription(
        SalesforcePubSubClient client, AsyncDuplexStreamingCall<FetchRequest, FetchResponse> call, Metadata headers, string topicName, int batchSize)
        : IEventStream
    {
        private bool _needsRequest;

        public async Task<IReadOnlyList<SalesforceEvent>?> NextAsync(CancellationToken cancellationToken)
        {
            if (_needsRequest)
            {
                await call.RequestStream.WriteAsync(new FetchRequest { TopicName = topicName, NumRequested = batchSize }, cancellationToken)
                    .ConfigureAwait(false);
                _needsRequest = false;
            }

            if (!await call.ResponseStream.MoveNext(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            var response = call.ResponseStream.Current;
            var events = new List<SalesforceEvent>(response.Events.Count);
            foreach (var consumed in response.Events)
            {
                events.Add(await client.DecodeAsync(topicName, consumed, headers, cancellationToken).ConfigureAwait(false));
            }

            _needsRequest = response.PendingNumRequested == 0;
            return events;
        }

        public ValueTask DisposeAsync()
        {
            call.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// A gRPC call's failure as a <see cref="SalesforcePubSubException"/>; canceled by the caller's token, as an
    /// <see cref="OperationCanceledException"/>, like other APIs.
    /// </summary>
    /// <summary>
    /// Runs a call (true: with a new token). When its token is rejected, signs in and runs it once more: such a call did nothing.
    /// After any other failure a publish may have been applied, so it isn't repeated.
    /// </summary>
    private static async Task<T> TranslatedAsync<T>(string action, Func<bool, Task<T>> call, CancellationToken cancellationToken)
    {
        try
        {
            try
            {
                return await call(false).ConfigureAwait(false);
            }
            catch (RpcException e) when (e.StatusCode == StatusCode.Unauthenticated && !cancellationToken.IsCancellationRequested)
            {
                return await call(true).ConfigureAwait(false);
            }
        }
        catch (RpcException e) when (e.StatusCode == StatusCode.Cancelled && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException("The call was canceled.", e, cancellationToken);
        }
        catch (RpcException e)
        {
            throw SalesforcePubSubException.From(action, e);
        }
    }

    public Task<SalesforceTopicInfo> GetTopicAsync(string topicName, CancellationToken cancellationToken = default)
        => TranslatedAsync($"Reading the topic '{topicName}'", refresh => GetTopicCoreAsync(topicName, refresh, cancellationToken), cancellationToken);

    private async Task<SalesforceTopicInfo> GetTopicCoreAsync(string topicName, bool refreshToken, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topicName);
        var topic = await Grpc.GetTopicAsync(
            new TopicRequest { TopicName = topicName }, await HeadersAsync(refreshToken, cancellationToken).ConfigureAwait(false),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return new SalesforceTopicInfo(topic.TopicName, topic.SchemaId, topic.CanPublish, topic.CanSubscribe);
    }

    public Task<IReadOnlyList<SalesforcePublishResult>> PublishAsync(
        string topicName, IReadOnlyList<IReadOnlyDictionary<string, object?>> events, CancellationToken cancellationToken = default)
        => TranslatedAsync($"Publishing to '{topicName}'", refresh => PublishCoreAsync(topicName, events, refresh, cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<SalesforcePublishResult>> PublishCoreAsync(
        string topicName, IReadOnlyList<IReadOnlyDictionary<string, object?>> events, bool refreshToken, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topicName);
        ArgumentNullException.ThrowIfNull(events);
        if (events.Count == 0)
        {
            return [];
        }

        var headers = await HeadersAsync(refreshToken, cancellationToken).ConfigureAwait(false);
        var topic = await Grpc.GetTopicAsync(new TopicRequest { TopicName = topicName }, headers, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var schema = await SchemaAsync(topic.SchemaId, headers, cancellationToken).ConfigureAwait(false);
        var userId = UserId(await _tokens.GetTokenAsync(_userContext, cancellationToken: cancellationToken).ConfigureAwait(false));

        var request = new PublishRequest { TopicName = topicName };
        foreach (var fields in events)
        {
            var complete = CompleteEvent(schema, fields, userId);

            request.Events.Add(new ProducerEvent
            {
                Id = Guid.NewGuid().ToString(),
                SchemaId = topic.SchemaId,
                Payload = ByteString.CopyFrom(SalesforceAvro.Encode(schema, complete))
            });
        }

        var response = await Grpc.PublishAsync(request, headers, cancellationToken: cancellationToken).ConfigureAwait(false);
        return response.Results
            .Select(r => new SalesforcePublishResult(
                r.Error == null ? r.ReplayId.ToBase64() : null,
                r.Error == null ? null : $"{r.Error.Code}: {r.Error.Msg}"))
            .ToList();
    }

    /// <summary>
    /// Platform Events carry who published them and when, which the API leaves to the publisher: filled in when not given.
    /// </summary>
    internal static Dictionary<string, object?> CompleteEvent(RecordSchema schema, IReadOnlyDictionary<string, object?> fields, string? userId)
    {
        var complete = new Dictionary<string, object?>(fields, StringComparer.OrdinalIgnoreCase);
        if (schema.Fields.Any(f => f.Name == "CreatedDate") && complete.GetValueOrDefault("CreatedDate") == null)
        {
            complete["CreatedDate"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        if (schema.Fields.Any(f => f.Name == "CreatedById") && complete.GetValueOrDefault("CreatedById") == null)
        {
            complete["CreatedById"] = userId ?? throw new ArgumentException(
                "The event's CreatedById is required, and this access token doesn't identify its user: give CreatedById (the publishing user's Id).",
                nameof(fields));
        }

        return complete;
    }

    private async Task<SalesforceEvent> DecodeAsync(string topicName, ConsumerEvent consumed, Metadata headers, CancellationToken cancellationToken)
    {
        var producer = consumed.Event;
        var schema = await SchemaAsync(producer.SchemaId, headers, cancellationToken).ConfigureAwait(false);
        IReadOnlyDictionary<string, object?> fields;
        try
        {
            fields = SalesforceAvro.Decode(schema, producer.Payload.ToByteArray());
        }
        catch (Exception e) when (e is AvroException or IOException or OverflowException)
        {
            throw new SalesforceException($"An event of '{topicName}' (replay id {consumed.ReplayId.ToBase64()}) couldn't be decoded: {e.Message}", e);
        }

        return new SalesforceEvent
        {
            Topic = topicName,
            EventId = producer.Id,
            ReplayId = consumed.ReplayId.ToBase64(),
            SchemaId = producer.SchemaId,
            Fields = fields,
            ChangeEventHeader = ChangeEventHeader(schema, fields),
            EventName = schema.Name
        };
    }

    private static SalesforceChangeEventHeader? ChangeEventHeader(RecordSchema schema, IReadOnlyDictionary<string, object?> fields)
    {
        if (fields.GetValueOrDefault("ChangeEventHeader") is not IReadOnlyDictionary<string, object?> header)
        {
            return null;
        }

        static IReadOnlyList<string> Strings(object? value) => value is IEnumerable<object?> list ? list.OfType<string>().ToList() : [];

        return new SalesforceChangeEventHeader
        {
            EntityName = header.GetValueOrDefault("entityName") as string ?? "",
            ChangeType = header.GetValueOrDefault("changeType") as string ?? "",
            RecordIds = Strings(header.GetValueOrDefault("recordIds")),
            ChangedFields = SalesforceAvro.FieldNames(schema, header.GetValueOrDefault("changedFields")),
            NulledFields = SalesforceAvro.FieldNames(schema, header.GetValueOrDefault("nulledFields")),
            DiffFields = SalesforceAvro.FieldNames(schema, header.GetValueOrDefault("diffFields")),
            CommitTimestamp = header.GetValueOrDefault("commitTimestamp") is long ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : default,
            CommitUser = header.GetValueOrDefault("commitUser") as string,
            TransactionKey = header.GetValueOrDefault("transactionKey") as string,
            SequenceNumber = header.GetValueOrDefault("sequenceNumber") is int sequence ? sequence : 0,
            ChangeOrigin = header.GetValueOrDefault("changeOrigin") as string
        };
    }

    private async Task<RecordSchema> SchemaAsync(string schemaId, Metadata headers, CancellationToken cancellationToken)
    {
        if (Schemas.TryGetValue(schemaId, out var schema))
        {
            return schema;
        }

        var info = await Grpc.GetSchemaAsync(new SchemaRequest { SchemaId = schemaId }, headers, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        try
        {
            return Schemas.GetOrAdd(schemaId, (RecordSchema)Schema.Parse(info.SchemaJson));
        }
        catch (Exception e) when (e is AvroException or InvalidCastException)
        {
            throw new SalesforceException($"The event schema {schemaId} Salesforce returned couldn't be read: {e.Message}", e);
        }
    }

    /// <summary>The call metadata: the access token, the instance and the org (tenant).</summary>
    private async Task<Metadata> HeadersAsync(bool refresh, CancellationToken cancellationToken)
    {
        var token = await _tokens.GetTokenAsync(_userContext, refresh, cancellationToken).ConfigureAwait(false);
        var tenantId = _options.Value.TenantId ?? OrgId(token)
                       ?? throw new InvalidOperationException(
                           "The Pub/Sub API needs the org Id, which this access token doesn't carry: set SalesforcePubSubOptions.TenantId.");
        return new Metadata
        {
            { "accesstoken", token.AccessToken },
            { "instanceurl", token.InstanceUrl ?? _config.Value.DomainUrl },
            { "tenantid", tenantId }
        };
    }

    // The identity URL: https://login.salesforce.com/id/{orgId}/{userId}
    private static string? OrgId(SalesforceToken token) => IdentitySegment(token, 1);

    private static string? UserId(SalesforceToken token) => IdentitySegment(token, 0);

    private static string? IdentitySegment(SalesforceToken token, int fromEnd)
        => token.Id is { } id && Uri.TryCreate(id, UriKind.Absolute, out var uri) && uri.Segments.Length >= 3
            ? uri.Segments[^(fromEnd + 1)].TrimEnd('/')
            : null;
}

