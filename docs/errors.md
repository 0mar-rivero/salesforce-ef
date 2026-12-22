# Errors

What the packages throw, how to tell a failure that may pass from one that won't, and what to catch.

## What each layer throws

```
Exception
├─ SalesforceException                      Sussman.Salesforce: Salesforce refused, failed, or answered something unreadable
│  ├─ SalesforceApiException                an error Salesforce returned (ErrorCode, Errors, StatusCode)
│  ├─ SalesforceBulkException               a bulk job failed after it was created (PartialResult: what was already applied)
│  ├─ SalesforceGraphQLException            GraphQL errors (Errors)
│  └─ SalesforcePubSubException             a Pub/Sub API call or subscription failed (StatusCode: gRPC's name for it)
├─ TimeoutException                         no answer in time (SalesforceConfig.Resilience)
│  └─ SalesforceOperationTimeoutException   work that goes on in Salesforce (OperationId)
├─ HttpRequestException                     Salesforce couldn't be reached, or its response broke off
├─ OperationCanceledException               the caller's token was canceled
└─ DbUpdateException                        EF Core: a write failed; the cause is the InnerException
   ├─ DbUpdateConcurrencyException          the record was changed or deleted since it was read
   └─ SalesforcePartialSaveException        a request of a partial save failed after records were refused (Failures)
```

| Call | Failures |
|---|---|
| The API clients (`ISalesforceClient`, `ISalesforceToolingClient`, `ISalesforceReportsClient`, ...), and queries of a context | the exceptions as they are: `SalesforceException`, `TimeoutException`, `HttpRequestException` |
| `SaveChanges` | `DbUpdateException`, with one of those inside |
| `ExecuteUpdate`/`ExecuteDelete` | `DbUpdateException`, with one of those inside, also when reading the matching records fails (they're all read before anything is written) |
| `BulkInsertAsync`, `BulkUpsertAsync` | `DbUpdateException`, with one of those inside |
| `SaveChangesPartialAsync` | what Salesforce refuses is in the result, not thrown; a request that fails throws `DbUpdateException`, or `SalesforcePartialSaveException` if records were refused before it |
| `ISalesforceBulkClient.RunBulkJobAsync` | `SalesforceBulkException` once a job was created; before that, the exceptions as they are |
| `ISalesforcePubSubClient`, a context's subscriptions and `PublishAsync` | `SalesforcePubSubException` (after a subscription's own reconnects), or `SalesforceException` for an event that can't be decoded |
| Any of them, called wrongly (a missing setting, an entity that isn't saved, LINQ without a translation) | `ArgumentException`, `InvalidOperationException` or `NotSupportedException`: the code's to fix, so don't catch them |

- **`SalesforceApiException.StatusCode` is null** when the error didn't come as an HTTP error: a record refused inside a successful response, or a request the client didn't send because of the API budget (`ErrorCode` is `SalesforceErrorCodes.ApiBudgetExceeded`, see [Connections](connections.md#retries-timeouts-and-api-limits)).
- **Streams you read yourself** (`OpenBinaryAsync`, `OpenFileAsync`, `OpenBlobAsync`) throw what streams do: an `IOException` when the connection breaks off. When nothing arrives for `Resilience.AttemptTimeout`, they throw a `TimeoutException`. Neither can be read further: open the content again.
- **Other libraries' exceptions** (Polly's `TimeoutRejectedException`, gRPC's `RpcException`, `JsonException`) are only inner exceptions, for diagnosis. Exceptions of resilience strategies an app adds itself, such as a circuit breaker, aren't translated, except for timeouts.
- **Secrets:** the exceptions this library makes don't include tokens, client secrets or a request's URL. Salesforce's own messages, and `SalesforceApiException.RawBody`, can quote the values that were sent: think of that before showing them to users.

## Transient or permanent

`SalesforceException.IsTransient` says whether the same call may work later: Salesforce was unavailable or overloaded (5xx, 408, 429), a record was locked (`UNABLE_TO_LOCK_ROW`), too many long requests ran at once. It's false for a refused record, a wrong query, missing permissions, and the org's daily API limit, which frees up over hours.

```csharp
using Microsoft.EntityFrameworkCore;   // DbUpdateException
using Sussman.Salesforce;              // SalesforceException, SalesforceApiException, SalesforceOperationTimeoutException

static bool IsTransient(Exception? exception) => exception switch
{
    SalesforceException e => e.IsTransient,
    SalesforceOperationTimeoutException => false,      // the work goes on: wait for it, don't start it again
    TimeoutException or HttpRequestException => true,
    DbUpdateException e => IsTransient(e.InnerException),
    _ => false
};
```

**Transient doesn't mean safe to repeat.** Queries were already retried by the HTTP pipeline when they fail. Writes never are: a write without an answer may have been applied, and sending an insert again would create a second record.

## When a save times out

`SaveChanges` throws a `DbUpdateException` with the `TimeoutException` inside, as other EF Core providers do for a command timeout: the relational ones and Cosmos wrap every failure of a save but a cancellation. Unlike with a database, no transaction is rolled back, so Salesforce may have applied the request, or may still be applying it. The message says so ("may or may not have been saved"), also when the connection broke while waiting for the answer, or the answer was a gateway's error or unreadable. It doesn't when the request wasn't sent, because signing in failed or Salesforce couldn't be reached.

- `Entries` are the entities of that request. They keep their state (`Added`, `Modified`, `Deleted`). Entities saved by earlier requests of the same `SaveChanges` are already accepted.
- Updates can be saved again; with a [concurrency token](saving.md#optimistic-concurrency), one that was applied then fails as a conflict: reload the entity. For new records, look in Salesforce first, or save them as [upserts by an external Id](saving.md#upsert-by-external-id), which can be repeated without duplicates.
- **Bulk API jobs** (`UseBulkApi`): when a job was started and its state or results can't be read, whatever the failure, `SaveChanges` refuses to send its entities again until they're reloaded or detached (see [Bulk API 2.0](bulk.md)). Those whose results were read are saved or failed as usual, and those of a job that never started can be saved again.
- **A canceled save** throws the `OperationCanceledException` with the caller's token, and its outcome isn't known either. During a Bulk API job, it's inside a `DbUpdateException`, and the entities are refused as after the job's timeout.

```csharp
using Microsoft.EntityFrameworkCore;
using Sussman.Salesforce;
using Sussman.Salesforce.Bulk;   // SalesforceBulkException

try
{
    await context.SaveChangesAsync();
}
catch (DbUpdateConcurrencyException)
{
    // Someone else changed the record: reload it.
}
catch (DbUpdateException e) when (e.InnerException is SalesforceApiException { ErrorCode: "FIELD_CUSTOM_VALIDATION_EXCEPTION" } refused)
{
    // A validation rule: show refused.Errors.
}
catch (DbUpdateException e) when (e.InnerException is TimeoutException or HttpRequestException
                                      or SalesforceBulkException)
{
    // No answer, or a failed bulk job. If e.Message says that the outcome isn't known, check e.Entries in Salesforce before saving again.
}
```

The last filter is the same for every write: `SaveChanges`, a partial save (whose `SalesforcePartialSaveException` has the cause in its `InnerException` too), `ExecuteUpdate`/`ExecuteDelete` and the bulk methods. A Bulk API job's cause is inside its `SalesforceBulkException`, which has what was already applied. Don't use `GetBaseException()`: it returns the innermost exception, such as Polly's.

## Work that goes on after a timeout

Bulk jobs, asynchronous reports, dashboard refreshes, deployments, metadata retrieves and Apex test runs go on in Salesforce when the client stops waiting (the options' `Timeout`, or a status check without an answer). They throw a `SalesforceOperationTimeoutException`, whose `OperationId` is the job's, run's or deployment's Id to look it up with; a dashboard refresh has no Id of its own, so it's the dashboard's.

`RunBulkJobAsync` puts it inside its `SalesforceBulkException` when the job isn't done within `Timeout`. If one of its requests fails, or the call is canceled, before the job's data is closed, it aborts the job. Later the job may be running, and it's left to finish: aborting it would leave some of its records applied.

Salesforce processes a job's records once its data is uploaded and the job closed. When a later request fails, after the retries of a read, the `SalesforceBulkException`'s message says that it isn't known whether the job processed its records: check it in Setup > Bulk Data Load Jobs, by the last Id in `PartialResult.JobIds`, before sending them again. When the job was never started, the message says that none of its records were processed.

## In tests

The exceptions have public constructors, to make a mocked client fail: `new SalesforceApiException(HttpStatusCode.BadRequest, [new SalesforceError("DUPLICATE_VALUE", "...")])`, `new SalesforceOperationTimeoutException("...", "750...")`.
