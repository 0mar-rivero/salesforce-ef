# Roadmap

Planned work, roughly in priority order.

Done so far: benchmarks (`benchmarks/Salesforce.Benchmarks`); an events sample (Change Data Capture, managed subscriptions, Platform Events); SOSL highlights (`EF.Functions.Highlight`); geolocation fields as `SalesforceGeolocation`, `EF.Functions.Distance`, and scaffolding them; parallel downloads of Bulk API query results (`QueryParallelDownloads`, `MaxParallelDownloads`); a Reports API package (`Sussman.Salesforce.Analytics`: run reports with filters, synchronously or asynchronously, rows as classes); `ExecuteUpdate` values computed from each record's fields; mapping attributes (`[SalesforceObject]`, `[SalesforceField]`, `[SalesforceExternalId]`) and scaffolding with data annotations, API names and singular sets; `dotnet ef dbcontext scaffold` (the Design package's scaffolder, behind the EF Core tools); managed Pub/Sub subscriptions (`SubscribeManagedAsync`, typed `SubscribeManagedAsync("name")`/`SubscribeManagedChangesAsync("name")`, `CreateManagedEventSubscriptionAsync`); large `SaveChanges` through Bulk API jobs (`UseBulkApi(n)`); typed Platform Events (`DbSet.SubscribeAsync()`, `PublishAsync` through Pub/Sub) and Metadata API deployments (`DeployMetadataAsync`); a Tooling API package (`Sussman.Salesforce.Tooling`: Change Data Capture setup, custom fields, field access, anonymous Apex; the live tests set up the org with it); a source generator for `[SalesforcePolymorphic]` partial structs; scaffolding polish (addresses as an `Address` complex type, object patterns and `--all-custom`, regenerating without losing edits, scaffolded against the org in the live tests); Apex REST, Flows and invocable actions (`CallApexAsync`, `InvokeFlowAsync`, `InvokeActionAsync`, `context.Database.GetSalesforceClient()`); several queries in one Composite request (`context.QueryBatchAsync(...)`); bulk queries (`WithBulkApi()` reads through Bulk API query jobs, `ISalesforceBulkClient.QueryAsync`) and `BulkUpsertAsync`; Change Data Capture and Platform Events over the Pub/Sub API (`Sussman.Salesforce.PubSub`; typed entity changes with `SubscribeChangesAsync` in `Sussman.EntityFrameworkCore.Salesforce.PubSub`); API clients split into Core, Rest and Bulk packages; Bulk API 2.0 (`WithBulkApi()`/`UseBulkApi(n)` for `ExecuteUpdate`/`ExecuteDelete`, `BulkInsertAsync`, `ISalesforceBulkClient`); compiled models (`dotnet ef dbcontext optimize`), explicit and lazy loading checked; streamed binary content (`OpenBinaryAsync`, multipart `AddWithBinaryAsync`); SOSL over several objects in one request (`context.SearchAsync(...)`); a health check (`AddHealthChecks().AddSalesforce()`); acting as the signed-in user (`ISalesforceUserContext`: JWT bearer per user, or the user's own token); record types as inheritance (TPH on `RecordType.DeveloperName`, scaffolded with `--record-types`); multi-select picklists (string collections and `[Flags]` enums, `INCLUDES`/`EXCLUDES`); SOSL search (`Search`) composed with LINQ; record types (`HasSalesforceRecordType`); OpenTelemetry tracing and metrics for API calls; release workflow (tag → NuGet.org + GitHub release) and weekly live tests in CI; polymorphic lookups as union properties (C# 15 unions on .NET 11); builds for .NET 10 (EF Core 10) and .NET 11 (EF Core 11); `WithUserMode()`; queries split by fields for very wide objects; a scaffolded model of 12 standard objects (70 relationships, polymorphic ones included) checked and queried against a developer org; live tests passing against a developer org (14 tests, including large saves, binary content, composed raw SOQL and guarded deletes); synchronous I/O for synchronous calls; `EF.Constant` and boolean/computed parameters; currency literals in filters (`EF.Functions.Currency`); child aggregates in projections; composing LINQ onto `FromSoql`; binary fields (`byte[]`); large saves through sObject Collections; scaffolding entities and a `DbContext` from the org (`salesforce-ef` tool); opt-in atomic large saves (Composite Graph); polymorphic lookups (`TYPEOF`); `ConvertTimezone`; NuGet packages built in CI; samples under `samples/`; compound fields as complex types; `ConvertCurrency`; counting groups and distinct values; `ExecuteUpdate`/`ExecuteDelete`; `Distinct`; checking the model against the org (`ValidateSalesforceModelAsync`); upsert by external Id; raw SOQL (`FromSoql`); specification tests checked against Northwind data with a failure baseline in CI; configuration and validation; client credentials and JWT bearer authentication; LINQ→SOQL for objects and their parent/child relationships (includes, relationship paths, semi-joins); aggregates and `GroupBy`; date functions and literals; `queryAll`; automatic splitting of long `IN` lists; change tracking; atomic composite saves (including new parents with children); optimistic concurrency; logging; model validation; retries, timeouts and API-limit tracking; deadlock-safe sync calls; and opt-in live tests.

## Gaps users will hit quickly

### Bulk operations
- `ExecuteUpdate` values computed from a parent's fields (`c => c.Account.Name`): EF Core joins the parent into the query, which the update's translation doesn't handle yet.

### Binary fields
`byte[]` fields are downloaded per record and uploaded as base64 in JSON; `OpenBinaryAsync`/`AddWithBinaryAsync` stream large files. Possible: streamed updates of existing records' content (a new ContentVersion is the usual way), and multipart inserts inside `SaveChanges`.

### Bulk query memory
Bulk API query results are read a page at a time as one string, then parsed: reading 100,000 rows allocates about 85 MB (`BulkQueryBenchmarks`). Parsing the CSV as it streams would keep memory flat.

### Bulk save throughput
Large saves use sObject Collections (200 records per request), or Bulk API jobs with `UseBulkApi(n)`; `BulkInsertAsync` and bulk `ExecuteUpdate`/`ExecuteDelete` cover loading and set-based changes. Concurrency-checked updates and deletes stay on composite requests (25 per request), since collections don't support `If-Unmodified-Since`.

## Usability and project maturity

### Polymorphic lookup follow-ups
Polymorphic lookups are union properties (`[SalesforcePolymorphic]` structs, C# 15 unions on .NET 11). Possible additions:
- projecting a polymorphic parent's fields (`Select(t => ((Account)t.What.Value).Name)`)
- configuring the foreign key property when it isn't named after the property plus `Id`

### Search, record type and multi-select follow-ups
- SOSL's `WITH SNIPPET` (article snippets): Salesforce returns them for Knowledge articles and similar objects only, which the test org doesn't have to verify the response against. Highlights are done (`EF.Functions.Highlight`).
- `values.Any(v => c.Interests.Contains(v))` as one `INCLUDES ('a', 'b')`; today each `Contains` is its own `INCLUDES`, ORed.

### Reports follow-ups
- Dashboards (`analytics/dashboards`: list, refresh, read components).
- Matrix reports' cells by row and column group (`groupingsAcross`, `factMap` keys like `0!1`); today the groups down and their rows and totals are read.
- Typed report metadata for `CreateReportAsync` (today an object serialized as written).

### Pub/Sub follow-ups

### Scaffolding follow-ups
The scaffolder (`salesforce-ef scaffold`) covers objects, fields, relationships, addresses and safe regeneration. Possible additions: merging regenerated members into edited classes (today edited files are kept as they are).

### Publishing
A tag (`v0.1.0-preview.2`) runs the Release workflow, which publishes to NuGet.org once the `NUGET_API_KEY` secret is set. The live tests run weekly in CI once the org secrets are set. Possible later: NuGet trusted publishing (OIDC) instead of an API key, and package signing.

## Follow-ups from the save/concurrency work

- **Make Composite Graph saves the default?** The live tests pass against a developer org (commit and all-or-nothing rollback). Consider making it the default for large saves once it has seen more use; collections are faster but not atomic across requests.
- **Concurrency precision is one second.** `If-Unmodified-Since` can't detect a competing change within the same second as the loaded version. Investigated: Salesforce's strong validation (ETag with `If-Match`) is documented only for Account records on the single-record resource, and SOQL results don't carry ETags, so it would cost an extra GET per record. Not worth it for one object; revisit if Salesforce extends it.

