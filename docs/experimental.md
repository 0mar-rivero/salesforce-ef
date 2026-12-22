# Experimental APIs

Some APIs are marked `[Experimental]`: the compiler reports their use as an error with one of the ids below, until the project says it accepts that they may change or be removed in any release, minor ones included. Suppress the id where the API is used (`#pragma warning disable SFEXP001`), or for a project (`<NoWarn>$(NoWarn);SFEXP001</NoWarn>`).

## SFEXP001

<a id="SFEXP001"></a>

**Managed Pub/Sub subscriptions:** `SubscribeManagedAsync` and `SalesforceManagedSubscribeOptions` (`Sussman.Salesforce.PubSub`), `SubscribeManagedAsync` and `SubscribeManagedChangesAsync` on a `DbSet` (`Sussman.EntityFrameworkCore.Salesforce.PubSub`), and `CreateManagedEventSubscriptionAsync` and `FindManagedEventSubscriptionAsync` (`Sussman.Salesforce.Tooling`).

Managed subscriptions are a beta feature of Salesforce's Pub/Sub API, so Salesforce may change how they work. For a consumer whose API won't change, use `SubscribeAsync` or `SubscribeChangesAsync` and store each event's `ReplayId` yourself. See [Change Data Capture and Platform Events](events.md).
