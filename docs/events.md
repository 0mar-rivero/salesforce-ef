# Change Data Capture and Platform Events

`Sussman.Salesforce.PubSub` talks to the [Pub/Sub API](https://developer.salesforce.com/docs/platform/pub-sub-api/overview) over gRPC, with the same connection and authentication as the other clients. Events arrive decoded (Avro) as fields by name; Change Data Capture events also carry their header, with the changed, nulled and diff fields named (including compound components such as `BillingAddress.City`). Get the client with `services.GetRequiredService<ISalesforcePubSubClient>()`, registered with `AddSalesforce().AddPubSubClient()`:

```csharp
using Sussman.Salesforce.PubSub;

string? lastReplayId = null;   // null: only new events; or the one you stored
await foreach (var e in pubSub.SubscribeAsync("/data/AccountChangeEvent", new SalesforceSubscribeOptions { ReplayAfter = lastReplayId }, ct))
{
    Console.WriteLine($"{e.ChangeEventHeader!.ChangeType} {string.Join(", ", e.ChangeEventHeader.RecordIds)}");
    lastReplayId = e.ReplayId; // store it to resume after this event
}

await pubSub.PublishAsync("/event/Order_Shipped__e", [new Dictionary<string, object?> { ["Order_Number__c"] = "42" }]);
```

A subscription asks for events in batches of `BatchSize`, and resumes after the last event delivered when the connection drops or the session expires (up to `MaxReconnectAttempts` in a row). The org Id the API needs comes from the access token; set `SalesforcePubSubOptions.TenantId` if yours doesn't carry it. `PublishAsync` and `GetTopicAsync` sign in again and repeat the call once when their token is rejected; a publish that fails otherwise isn't repeated, as its events may have been published.

With `Sussman.EntityFrameworkCore.Salesforce.PubSub`, an entity's changes arrive typed, mapped through the model (field names, converters, enums, compound fields mapped flat):

```csharp
await foreach (var change in context.Accounts.SubscribeChangesAsync(cancellationToken: ct))
{
    // Create, Update (only the changed properties are set), Delete, Undelete, or Gap (re-read the records).
    Console.WriteLine($"{change.ChangeType} {change.Entity.Id}: {string.Join(", ", change.ChangedProperties)}");
}
```

Long text fields that Salesforce sends as a diff aren't set on the entity; they're listed in `StaleProperties`, to re-read. Entities need a parameterless constructor (it can be private). Platform Events mapped as entities (`ToSalesforceObject("Order_Shipped__e")`) are received and published the same way:

```csharp
await foreach (var message in context.Shipments.SubscribeAsync(new SalesforceSubscribeOptions { ReplayAfter = lastReplayId }, ct))
{
    Console.WriteLine($"{message.Entity.OrderNumber} shipped by {message.Entity.Carrier}");
    lastReplayId = message.ReplayId;
}

// Through the Pub/Sub API: faster than SaveChanges for many events; one result per event.
var results = await context.Shipments.PublishAsync(shipments);
```

With a managed subscription, Salesforce stores how far each consumer got, so a restarted app (or another server) resumes there, without storing replay ids. Create one once (a `ManagedEventSubscription`, e.g. with `CreateManagedEventSubscriptionAsync` from `Sussman.Salesforce.Tooling`), then subscribe by its name:

```csharp
#pragma warning disable SFEXP001 // experimental: a beta feature of Salesforce
await tooling.CreateManagedEventSubscriptionAsync("Shipments_Sync", "/event/Order_Shipped__e");

await foreach (var message in context.Shipments.SubscribeManagedAsync("Shipments_Sync", cancellationToken: ct)) { ... }
await foreach (var change in context.Accounts.SubscribeManagedChangesAsync("Account_Sync", cancellationToken: ct)) { ... }
// or, without EF Core: pubSub.SubscribeManagedAsync("Shipments_Sync")
```

An event is committed once the next one is asked for: delivery is at-least-once, and stopping right after receiving an event (a `break`) leaves it to be delivered again. A subscription that never committed starts at its default replay (the latest event, unless created `fromEarliest`). A managed subscription has one consumer at a time: while another one is connected, or one that just stopped hasn't been released yet (about 10 seconds), connecting is retried with backoff. A newly created managed subscription takes about a minute to reach the Pub/Sub API; until then, subscribing fails with a `SalesforcePubSubException` whose `StatusCode` is `"NotFound"`. Managed subscriptions are a beta feature of the Pub/Sub API, so their methods are marked `[Experimental]`: suppress `SFEXP001` to use them (see [Experimental APIs](experimental.md#sfexp001)).

Change Data Capture must be enabled for the object (Setup → Change Data Capture, or `EnableChangeDataCaptureAsync` from `Sussman.Salesforce.Tooling`), and the context registered with `AddDbContext` (or `AddDbContextPool`) in an app that calls `AddPubSubClient()`. Publishing a Platform Event also works by mapping an entity to `My_Event__e` and saving it.

## Syncing changes (replication)

To keep a copy of an object up to date without a streaming subscription, read what changed since the last sync. This uses Salesforce's replication resources:

```csharp
var changes = await context.Accounts.GetChangesAsync(lastSync);
foreach (var account in changes.Updated) Upsert(account);       // created or updated, queried as entities
foreach (var deleted in changes.Deleted) Remove(deleted.Id);    // Ids and deletion times
lastSync = changes.LatestDateCovered;                           // resume from here next time
```

- **Where to resume:** from `LatestDateCovered`, not from now. Salesforce may cover updates only up to an earlier time, hours behind in some orgs. It's never before the time you passed, but may be equal to it: the same changes are then listed again until Salesforce catches up.
- **Objects that aren't replicable** (`ContentDocumentLink`) fail with `INVALID_TYPE`: query them by `SystemModstamp` instead.
- **Granularity:** Salesforce counts whole minutes, so a record changed in the minute a sync resumes from is listed again. Apply changes idempotently.
- **How far back:** at most 30 days for updates. Deletions are listed while the records are in the Recycle Bin, about 15 days.
- **Without EF:** `ISalesforceClient.GetUpdatedAsync`/`GetDeletedAsync(object, start, end)` return the Ids.
- **In-memory org:** it answers both from its records.
