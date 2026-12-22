# REST API: org data and actions

The `context` methods below come with `using Microsoft.EntityFrameworkCore;`. The client is an `ISalesforceClient` of `Sussman.Salesforce.Rest`, from the container or `context.Database.GetSalesforceClient()`: its methods for event logs, Flows and Apex actions, and types such as `SalesforceApprovalRequest` and `SalesforcePicklistField`, need `using Sussman.Salesforce.Rest;`.

## Picklist values

Read a picklist's values from the org, for a dropdown or for validation. They come with the labels users see (in the API user's language), the default, and the dependencies:

```csharp
var industries = await context.Accounts.GetPicklistAsync(a => a.Industry);
foreach (var value in industries.Values)
    Console.WriteLine($"{value.Value}: {value.Label}");

// A dependent picklist: the values its controlling field's value allows.
var picklists = await context.Accounts.GetPicklistsAsync();          // every picklist of the object, in one request
var texasAndCo = picklists["BillingStateCode"].ValuesFor("US");
```

- **Record type:** the values are the entity type's record type's (`HasSalesforceRecordType`), or pass a `recordTypeId`. Otherwise they're the master record type's.
- **Source:** values are read through the UI API (`GetPicklistValuesAsync` on the client) on each call, unless the context caches them.
- **Caching:** for forms that read them on every request, keep them in memory for a while (off by default):

  ```csharp
  services.AddDbContext<CrmContext>(o => o.UseSalesforce(s => s.CachePicklists(TimeSpan.FromMinutes(10))));
  ```

  - **Keys:** the cache is the connection's (`SalesforcePicklistCache`, one per connection, so tenants never share entries), by org and API version, user, object and record type.
  - **Users:** the user is the client's `ISalesforceUserContext` (its own token, else its username), read once per call, or the configured user without one. A client passed to `UseSalesforce(client)` whose `HttpClient` authenticates per user some other way (its own handler) must not cache, or must have a cache per user (`SalesforceClient.PicklistCache`). A client built by hand with neither a user context nor a cache set reads each time.
  - **Lifetime:** values older than the lifetime are read again. Concurrent reads of the same values make one request, and failed reads aren't kept. Expired entries are swept at most once a minute. Past 10,000 entries, values are read without being kept until some expire.
  - **Clearing:** after an admin edits a picklist, call `Clear()` on the connection's `SalesforcePicklistCache` (`GetRequiredService`, or `GetRequiredKeyedService(key)` for a keyed connection), or wait for the lifetime.
  - **Record types:** the Id of an entity type's record type (`HasSalesforceRecordType`) is still looked up once per context.
  - **Without EF:** `client.GetPicklistValuesAsync(object, recordTypeId, maxAge)`.
- **Read-only results:** `GetPicklistValuesAsync` returns read-only values (a frozen dictionary, read-only lists), cached or not, so they can be shared. Code that cast them to `Dictionary<,>` or `List<>` to change them must copy them instead. This is a breaking change in 0.1.0-preview.2.
- **Testing:** with an in-memory org, set them with `SetPicklist`. A plain picklist takes its values, which are their own labels. For labels, a default value or a dependent picklist, pass a `SalesforcePicklistField`: each value has its API value, its label and the indexes of the controlling values it's valid for (`[]` if the picklist isn't dependent); then come the default value and the controlling values' indexes (an empty dictionary if it isn't dependent):

  ```csharp
  org.SetPicklist("Account", "Industry", "Banking", "Energy");
  org.SetPicklist("Account", new SalesforcePicklistField("BillingStateCode",
      [new("TX", "Texas", [0]), new("ON", "Ontario", [1])], null, new Dictionary<string, int> { ["US"] = 0, ["CA"] = 1 }));
  ```

## Recently viewed records and record counts

```csharp
var recent = await context.Accounts.GetRecentlyViewedAsync(10);        // the API user's, last viewed first (tracked)
var counts = await client.GetRecordCountsAsync(["Account", "Contact"]); // approximate counts, by object
```

- **Recently viewed:** the records come from Salesforce's `RecentlyViewed` (the user's recent items). A record counts as viewed when a user opens it, or when a query marks it (`FOR VIEW` in `FromSoql`). The client's `GetRecentlyViewedAsync(objectName?)` returns the items themselves (Id, name, object, when).
- **Record counts:** they come from `limits/recordCount`. Salesforce refreshes them periodically, so use them for storage and limits planning, not logic.
- **Testing:** an in-memory org lists records that have a `LastViewedDate`, and counts its records.

## Event Monitoring log files

Event Monitoring writes a CSV file of each event type's events (logins, API calls, report exports, ...) per day, or per hour. `GetEventLogFilesAsync` lists them (the `EventLogFile` object), and `ReadEventLogFileAsync` reads one's events as it downloads:

```csharp
var logins = await client.GetEventLogFilesAsync("Login", from: DateTimeOffset.UtcNow.AddDays(-7), interval: "Daily");   // latest first
foreach (var file in logins)
{
    await foreach (var row in client.ReadEventLogFileAsync(file))   // streamed: one row per event
        Console.WriteLine($"{row.Timestamp:u} {row.UserId} {row["LOGIN_STATUS"]} {row["SOURCE_IP"]}");
}
```

- **Rows:** each row reads as an `IReadOnlyDictionary<string, string>` of the file's columns (each event type has its own; `file.EventType`'s are documented in Salesforce's EventLogFile reference). `EventType`, `UserId` and `Timestamp` read the common ones. Empty values are empty strings.
- **Licensing:** most event types need the Event Monitoring add-on (Salesforce Shield). Every org, Developer Edition included, gets a few (e.g. `Login`, `Logout`, `ApiTotalUsage`) as daily logs, kept for a day. The API user needs the View Event Log Files permission. Without access, listing fails with `INVALID_TYPE`, and the exception's message says what to check.
- **When logs appear:** Salesforce writes a day's log in the hours after it ends (UTC), and only for event types that had events. A new org, or one with no activity, lists none.
- **Testing:** an in-memory org lists the `EventLogFile` records you add (with the CSV base64-encoded in `LogFile`), and reads them.

## Apex REST, Flows and invocable actions

What LINQ doesn't cover goes through the REST client: the context's own (same org, same user) with `context.Database.GetSalesforceClient()`, or `ISalesforceClient` from the container.

```csharp
var client = context.Database.GetSalesforceClient();

// An Apex REST class (@RestResource(urlMapping='/orders/*')): /services/apexrest/orders/42
var order = await client.CallApexAsync<OrderDto>(HttpMethod.Get, "orders/42");
await client.CallApexAsync(HttpMethod.Post, "orders", new { accountId, amount = 120m });

// An autolaunched Flow, once per input (up to 200); outputs by variable name.
var results = await client.InvokeFlowAsync("Approve_Order", [new Dictionary<string, object?> { ["orderId"] = id }]);
if (!results[0].IsSuccess) { /* results[0].Errors */ }
var approved = results[0].GetOutput<bool>("approved");

// An @InvocableMethod, or any invocable action.
await client.InvokeApexActionAsync("OrderActions", inputs);
await client.InvokeActionAsync("standard/chatterPost", inputs);
```

Apex REST errors throw `SalesforceApiException`; invocable actions report each input's success or errors in its result, so one bad input doesn't fail the others.

## Approval processes

Submit a record for approval, then approve or reject its pending step, as the API user:

```csharp
await context.SubmitForApprovalAsync(opportunity, "Discount over 20%");      // the first process whose criteria it meets
await context.SubmitForApprovalAsync(opportunity, process: "Discounts", skipEntryCriteria: true);

await context.ApproveAsync(opportunity, "Approved by finance");               // its oldest pending work item
await context.RejectAsync(opportunity, "Too much");
```

- **Who can act:** the API user must be able to approve (an assigned approver, or an administrator).
- **Several approvers:** when a step has several approvers, each has a work item. Pass the one to act on (`workitemId`), from `GetPendingApprovalsAsync(entity)`.
- **Errors:** a request Salesforce refuses fails with its error (a `SalesforceApiException`, e.g. `NO_APPLICABLE_PROCESS`). A record with nothing pending fails before any request.
- **After acting:** submitting may lock the record or run field updates. Reload the entity to see them.
- **On the client:** `GetApprovalProcessesAsync()` lists the active processes by object. Each one's `Name` is its label, which submissions don't accept: pass its developer name or its `Id`. `ProcessApprovalsAsync(requests)` sends several requests at once (Submit, Approve, Reject):

  ```csharp
  await client.ProcessApprovalsAsync(
  [
      new SalesforceApprovalRequest { Action = SalesforceApprovalAction.Submit, ContextId = opportunityId, Comments = "Discount over 20%" },
      new SalesforceApprovalRequest { Action = SalesforceApprovalAction.Approve, ContextId = workitemId }
  ]);
  ```

## Quick actions and page layouts

Run a quick action on a record, as a user would from its page, and read what its page layout shows:

```csharp
// A global action (LogACall, NewTask) or one of the object's (Account.Update_Rating), on the entity's record.
var call = await context.InvokeQuickActionAsync(account, "LogACall", new Dictionary<string, object?> { ["Subject"] = "Intro call" });
// call.Id: the new Task's Id, call.SuccessMessage: "Call logged."

var client = context.Database.GetSalesforceClient();
var actions = await client.GetQuickActionsAsync("Account");                 // name, label, type (Create, LogACall, Flow, ...)
var logACall = await client.DescribeQuickActionAsync("LogACall");            // its target object (Task) and form fields
var defaults = await client.GetQuickActionDefaultsAsync("LogACall", account.Id); // e.g. WhatId = the account

var layout = await client.DescribeLayoutAsync("Account");                    // or for a record type: ("Account", recordTypeId)
foreach (var section in layout.EditSections)
{
    Console.WriteLine($"{section.Heading}: {string.Join(", ", section.Items.Select(i => i.Required ? i.Label + "*" : i.Label))}");
}
```

- **Action names:** as `GetQuickActionsAsync` lists them: a global action by its name, an object's prefixed by the object (`Account.runtime_appointmentbooking__Flow`). The client finds each one's resource (`quickActions/{name}` or `sobjects/{object}/quickActions/{name}`). An object's action runs only on a record of that object. The Chatter publisher's actions (`FeedItem.TextPost`, ...) have no REST resource, so they aren't listed. To post to a feed, use the `standard/chatterPost` action (`InvokeActionAsync`).
- **Defaults:** running an action doesn't fill in its default values. Pass the fields you want, e.g. from `GetQuickActionDefaultsAsync`.
- **Errors:** an action Salesforce refuses fails with its error (a `SalesforceApiException`, e.g. `INVALID_CROSS_REFERENCE_KEY`). An entity that isn't saved yet fails before any request.
- **After running:** an action that updates the entity's record changes it in Salesforce only. Reload the entity to see the change.
- **Layouts:** each item has its label, its fields' API names (an address is its compound field, e.g. `BillingAddress`), and whether it's required or read-only. Without a record type, you get the layout of the API user's default record type. Blank spaces and custom links are left out.
- **In-memory org:** layouts and quick actions aren't emulated. They throw `NotSupportedException`.
