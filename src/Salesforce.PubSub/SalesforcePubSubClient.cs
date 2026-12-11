using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Avro;
using Eventbus.V1;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Salesforce.Authentication;
using Salesforce.Configuration;

namespace Salesforce.PubSub;

/// <summary>
/// The Salesforce Pub/Sub API (gRPC): subscribe to Change Data Capture events (<c>/data/AccountChangeEvent</c>,
/// <c>/data/ChangeEvents</c>) and Platform Events (<c>/event/Order_Shipped__e</c>), and publish Platform Events.
/// </summary>
public interface ISalesforcePubSubClient
{
    /// <summary>
    /// Subscribes to a topic and yields its events as they arrive, until <paramref name="cancellationToken"/> is canceled.
    /// A dropped connection or an expired session is resumed after the last event delivered.
    /// </summary>
    IAsyncEnumerable<SalesforceEvent> SubscribeAsync(
        string topicName, SalesforceSubscribeOptions? options = null, CancellationToken cancellationToken = default);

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
public sealed class SalesforcePubSubChannel(IOptions<SalesforcePubSubOptions> options) : IDisposable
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

/// <summary><see cref="ISalesforcePubSubClient"/> over the gRPC API, authenticated like the other Salesforce clients.</summary>
public sealed class SalesforcePubSubClient(
    SalesforcePubSubChannel channel,
    ISalesforceTokenProvider tokens,
    IOptions<SalesforceConfig> config,
    IOptions<SalesforcePubSubOptions> options,
    ISalesforceUserContext? userContext = null) : ISalesforcePubSubClient
{
    // Schemas are immutable per id: shared by every client of the process.
    private static readonly ConcurrentDictionary<string, RecordSchema> Schemas = new();

    private Eventbus.V1.PubSub.PubSubClient Grpc => GrpcClient ?? new(channel.Channel);

    /// <summary>For tests: the gRPC client to use instead of one over the channel.</summary>
    internal Eventbus.V1.PubSub.PubSubClient? GrpcClient { get; init; }

    public async IAsyncEnumerable<SalesforceEvent> SubscribeAsync(
        string topicName, SalesforceSubscribeOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topicName);
        options ??= new SalesforceSubscribeOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(options.BatchSize, 1, nameof(options));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.BatchSize, 100, nameof(options));

        var replayAfter = options.ReplayAfter is { } stored ? ByteString.FromBase64(stored) : null;
        var failures = 0;
        var refreshToken = false;

        while (true)
        {
            Subscription? subscription = null;
            try
            {
                // Every step of a connection (opening it, asking for events, receiving and decoding them) can fail
                // with a dropped connection or an expired session: each resumes after the last event delivered.
                while (true)
                {
                    IReadOnlyList<SalesforceEvent>? batch;
                    try
                    {
                        subscription ??= await SubscribeOnceAsync(topicName, options, replayAfter, refreshToken, cancellationToken)
                            .ConfigureAwait(false);
                        refreshToken = false;
                        batch = await subscription.NextAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (RpcException e) when (e.StatusCode == StatusCode.Cancelled && cancellationToken.IsCancellationRequested)
                    {
                        throw new OperationCanceledException("The subscription was canceled.", e, cancellationToken);
                    }
                    catch (RpcException e) when (IsTransient(e.StatusCode) && !cancellationToken.IsCancellationRequested)
                    {
                        if (++failures > options.MaxReconnectAttempts)
                        {
                            throw;
                        }

                        refreshToken = e.StatusCode == StatusCode.Unauthenticated;
                        if (!refreshToken)
                        {
                            await Task.Delay(Backoff(failures), cancellationToken).ConfigureAwait(false);
                        }

                        break;
                    }

                    if (batch == null)
                    {
                        // The server closed the stream: resubscribe, but not in a tight loop if it keeps doing so.
                        if (++failures > options.MaxReconnectAttempts)
                        {
                            throw new InvalidOperationException(
                                $"The Pub/Sub API closed the subscription to '{topicName}' {failures} times in a row.");
                        }

                        await Task.Delay(Backoff(failures), cancellationToken).ConfigureAwait(false);
                        break;
                    }

                    failures = 0;
                    foreach (var e in batch)
                    {
                        replayAfter = ByteString.FromBase64(e.ReplayId);
                        yield return e;
                    }
                }
            }
            finally
            {
                subscription?.Dispose();
            }
        }
    }

    internal static bool IsTransient(StatusCode code)
        => code is StatusCode.Unauthenticated or StatusCode.Unavailable or StatusCode.Internal or StatusCode.DeadlineExceeded
            or StatusCode.ResourceExhausted or StatusCode.Aborted;

    private static TimeSpan Backoff(int failures) => TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, failures)));

    private async Task<Subscription> SubscribeOnceAsync(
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
        : IDisposable
    {
        private bool _needsRequest;

        /// <summary>The next batch (empty for a keepalive), or null when the server closed the stream.</summary>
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

        public void Dispose() => call.Dispose();
    }

    public async Task<SalesforceTopicInfo> GetTopicAsync(string topicName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topicName);
        var topic = await Grpc.GetTopicAsync(
            new TopicRequest { TopicName = topicName }, await HeadersAsync(false, cancellationToken).ConfigureAwait(false),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return new SalesforceTopicInfo(topic.TopicName, topic.SchemaId, topic.CanPublish, topic.CanSubscribe);
    }

    public async Task<IReadOnlyList<SalesforcePublishResult>> PublishAsync(
        string topicName, IReadOnlyList<IReadOnlyDictionary<string, object?>> events, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topicName);
        ArgumentNullException.ThrowIfNull(events);
        if (events.Count == 0)
        {
            return [];
        }

        var headers = await HeadersAsync(false, cancellationToken).ConfigureAwait(false);
        var topic = await Grpc.GetTopicAsync(new TopicRequest { TopicName = topicName }, headers, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var schema = await SchemaAsync(topic.SchemaId, headers, cancellationToken).ConfigureAwait(false);
        var userId = UserId(await tokens.GetTokenAsync(userContext, cancellationToken: cancellationToken).ConfigureAwait(false));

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
        var fields = SalesforceAvro.Decode(schema, producer.Payload.ToByteArray());
        return new SalesforceEvent(
            topicName, producer.Id, consumed.ReplayId.ToBase64(), producer.SchemaId, fields, ChangeEventHeader(schema, fields));
    }

    private static SalesforceChangeEventHeader? ChangeEventHeader(RecordSchema schema, IReadOnlyDictionary<string, object?> fields)
    {
        if (fields.GetValueOrDefault("ChangeEventHeader") is not IReadOnlyDictionary<string, object?> header)
        {
            return null;
        }

        static IReadOnlyList<string> Strings(object? value) => value is IEnumerable<object?> list ? list.OfType<string>().ToList() : [];

        return new SalesforceChangeEventHeader(
            header.GetValueOrDefault("entityName") as string ?? "",
            header.GetValueOrDefault("changeType") as string ?? "",
            Strings(header.GetValueOrDefault("recordIds")),
            SalesforceAvro.FieldNames(schema, header.GetValueOrDefault("changedFields")),
            SalesforceAvro.FieldNames(schema, header.GetValueOrDefault("nulledFields")),
            SalesforceAvro.FieldNames(schema, header.GetValueOrDefault("diffFields")),
            header.GetValueOrDefault("commitTimestamp") is long ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : default,
            header.GetValueOrDefault("commitUser") as string,
            header.GetValueOrDefault("transactionKey") as string,
            header.GetValueOrDefault("sequenceNumber") is int sequence ? sequence : 0,
            header.GetValueOrDefault("changeOrigin") as string);
    }

    private async Task<RecordSchema> SchemaAsync(string schemaId, Metadata headers, CancellationToken cancellationToken)
    {
        if (Schemas.TryGetValue(schemaId, out var schema))
        {
            return schema;
        }

        var info = await Grpc.GetSchemaAsync(new SchemaRequest { SchemaId = schemaId }, headers, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return Schemas.GetOrAdd(schemaId, (RecordSchema)Schema.Parse(info.SchemaJson));
    }

    /// <summary>The call metadata: the access token, the instance and the org (tenant).</summary>
    private async Task<Metadata> HeadersAsync(bool refresh, CancellationToken cancellationToken)
    {
        var token = await tokens.GetTokenAsync(userContext, refresh, cancellationToken).ConfigureAwait(false);
        var tenantId = options.Value.TenantId ?? OrgId(token)
                       ?? throw new InvalidOperationException(
                           "The Pub/Sub API needs the org Id, which this access token doesn't carry: set SalesforcePubSubOptions.TenantId.");
        return new Metadata
        {
            { "accesstoken", token.AccessToken },
            { "instanceurl", token.InstanceUrl ?? config.Value.DomainUrl },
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

/// <summary>Registers <see cref="ISalesforcePubSubClient"/>.</summary>
public static class SalesforcePubSubBuilderExtensions
{
    /// <summary>Adds <see cref="ISalesforcePubSubClient"/> (the Pub/Sub API) to the Salesforce connection.</summary>
    public static SalesforceBuilder AddPubSubClient(this SalesforceBuilder builder, Action<SalesforcePubSubOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var options = builder.Services.AddOptions<SalesforcePubSubOptions>();
        if (configure != null)
        {
            options.Configure(configure);
        }

        builder.Services.TryAddSingleton<SalesforcePubSubChannel>();
        builder.Services.TryAddScoped<ISalesforcePubSubClient>(sp => ActivatorUtilities.CreateInstance<SalesforcePubSubClient>(sp));
        return builder;
    }
}
