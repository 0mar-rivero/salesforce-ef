using System.Diagnostics.CodeAnalysis;

namespace Sussman.Salesforce.PubSub;

/// <summary>Where a subscription starts.</summary>
public enum SalesforceReplayPreset
{
    /// <summary>Only events published after the subscription starts.</summary>
    Latest,

    /// <summary>The oldest retained events (Salesforce keeps events for up to 72 hours).</summary>
    Earliest
}

/// <summary>How to subscribe to a topic.</summary>
public sealed record SalesforceSubscribeOptions
{
    /// <summary>
    /// Resume after this event (its <see cref="SalesforceEvent.ReplayId"/>, e.g. stored after processing it). Takes
    /// precedence over <see cref="ReplayPreset"/>.
    /// </summary>
    public string? ReplayAfter { get; init; }

    /// <summary>Where to start without <see cref="ReplayAfter"/>.</summary>
    public SalesforceReplayPreset ReplayPreset { get; init; } = SalesforceReplayPreset.Latest;

    /// <summary>How many events to ask Salesforce for at a time (at most 100).</summary>
    public int BatchSize { get; init; } = 100;

    /// <summary>
    /// Consecutive failed reconnections (after a dropped connection or an expired session) before giving up. The
    /// subscription resumes after the last event it delivered.
    /// </summary>
    public int MaxReconnectAttempts { get; init; } = 5;
}

/// <summary>Options of a managed subscription (<c>SubscribeManagedAsync</c>).</summary>
[Experimental(SalesforceExperimental.ManagedSubscriptions, UrlFormat = SalesforceExperimental.UrlFormat)]
public sealed record SalesforceManagedSubscribeOptions
{
    /// <summary>How many events to ask Salesforce for at a time (at most 100).</summary>
    public int BatchSize { get; init; } = 100;

    /// <summary>Consecutive failed reconnections before giving up; each resumes after the last committed event.</summary>
    public int MaxReconnectAttempts { get; init; } = 5;
}

/// <summary>An event received from a topic, with its fields decoded from Avro.</summary>
/// <param name="Topic">The topic it was received on, e.g. <c>/data/AccountChangeEvent</c>.</param>
/// <param name="EventId">The event's id (unique per event).</param>
/// <param name="ReplayId">Where the event is in the stream (base64): store it to resume after it.</param>
/// <param name="SchemaId">The Avro schema the event was encoded with.</param>
/// <param name="Fields">
/// The event's fields by name: strings, numbers (<c>long</c> for dates, in milliseconds since 1970), booleans, nested
/// dictionaries for compound fields, lists. For change events, unchanged fields are null.
/// </param>
/// <param name="ChangeEventHeader">For a Change Data Capture event, what changed; otherwise null.</param>
public sealed record SalesforceEvent(
    string Topic,
    string EventId,
    string ReplayId,
    string SchemaId,
    IReadOnlyDictionary<string, object?> Fields,
    SalesforceChangeEventHeader? ChangeEventHeader)
{
    /// <summary>
    /// The event type its schema names: the Platform Event (<c>Order_Shipped__e</c>) or change event
    /// (<c>AccountChangeEvent</c>). Through a managed subscription, this tells which topic it's on.
    /// </summary>
    public string? EventName { get; init; }
}

/// <summary>The header of a Change Data Capture event.</summary>
/// <param name="EntityName">The object, e.g. <c>Account</c>.</param>
/// <param name="ChangeType"><c>CREATE</c>, <c>UPDATE</c>, <c>DELETE</c>, <c>UNDELETE</c>, or a <c>GAP_</c>/<c>GAP_OVERFLOW</c> type.</param>
/// <param name="RecordIds">The records the change applies to (several for changes made together).</param>
/// <param name="ChangedFields">The fields changed (or set, for a create), e.g. <c>Name</c> or <c>BillingAddress.City</c>.</param>
/// <param name="NulledFields">The fields set to null.</param>
/// <param name="DiffFields">Long text fields sent as a diff.</param>
/// <param name="CommitTimestamp">When the change was committed.</param>
/// <param name="CommitUser">The Id of the user who made the change.</param>
/// <param name="TransactionKey">Identifies the transaction.</param>
/// <param name="SequenceNumber">The change's order within the transaction.</param>
/// <param name="ChangeOrigin">What made the change, e.g. <c>com/salesforce/api/rest/67.0</c>.</param>
public sealed record SalesforceChangeEventHeader(
    string EntityName,
    string ChangeType,
    IReadOnlyList<string> RecordIds,
    IReadOnlyList<string> ChangedFields,
    IReadOnlyList<string> NulledFields,
    IReadOnlyList<string> DiffFields,
    DateTimeOffset CommitTimestamp,
    string? CommitUser,
    string? TransactionKey,
    int SequenceNumber,
    string? ChangeOrigin);

/// <summary>A topic's information.</summary>
public sealed record SalesforceTopicInfo(string TopicName, string SchemaId, bool CanPublish, bool CanSubscribe);

/// <summary>The outcome of publishing one event.</summary>
/// <param name="ReplayId">The published event's replay id (base64), or null if it failed.</param>
/// <param name="Error">Why it failed, or null.</param>
public sealed record SalesforcePublishResult(string? ReplayId, string? Error)
{
    public bool IsSuccess => Error == null;
}

/// <summary>Pub/Sub API settings.</summary>
public sealed record SalesforcePubSubOptions
{
    /// <summary>The Pub/Sub API endpoint (another region, e.g. <c>https://api.deu.pubsub.salesforce.com:7443</c>, if needed).</summary>
    public Uri Endpoint { get; set; } = new("https://api.pubsub.salesforce.com:7443");

    /// <summary>
    /// The org Id sent with each call. Read from the access token's identity URL by default; set it when tokens don't
    /// carry one (e.g. tokens supplied through <c>ISalesforceUserContext.GetAccessTokenAsync</c>).
    /// </summary>
    public string? TenantId { get; set; }
}
