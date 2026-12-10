# Roadmap

Planned work, roughly in priority order.

Done so far: configuration and validation; client credentials and JWT bearer authentication; LINQ→SOQL for objects and their parent/child relationships (includes, relationship paths, semi-joins); aggregates and `GroupBy`; date functions and literals; `queryAll`; automatic splitting of long `IN` lists; change tracking; atomic composite saves (including new parents with children); optimistic concurrency; logging; model validation; retries, timeouts and API-limit tracking; deadlock-safe sync calls; and opt-in live tests.

## Gaps users will hit quickly

### Raw SOQL and bulk operations
- `FromSoql(...)` escape hatch for queries LINQ can't express.
- `ExecuteUpdate`/`ExecuteDelete`, likely through Bulk API 2.0.

### Query follow-ups
- Polymorphic lookups (`WhoId`, `WhatId`, `Owner` on some objects) and `TYPEOF`.
- `Distinct` (as `GROUP BY`) and counting groups (`GroupBy(...).Count()`).
- Aggregates over child collections in projections (`a.Contacts.Count()`); SOQL can't select them, so this needs a second query.
- Date functions are evaluated in UTC; support `convertTimezone()` for the user's time zone.

### Upsert by external Id
The most common integration pattern: `PATCH sobjects/{Object}/{ExternalId__c}/{value}` creates or updates a record matched on an external Id field. Needs a way to mark the external Id property, an API to request an upsert (EF Core has no upsert state), and client support. It also works as a composite subrequest.

### Compound and binary fields
- Compound fields (`BillingAddress`, `MailingAddress`, geolocation) can't be mapped; only their components (`BillingCity`, ...) can. Mapping them to complex types would need reading the nested JSON (and they're read-only).
- Binary fields (`byte[]`, e.g. `ContentVersion.VersionData`, `Attachment.Body`) aren't supported. Queries return a URL to the blob rather than its content, so this needs a separate download (and multipart upload for writes).

### Multi-currency
In multi-currency orgs, currency fields are in each record's `CurrencyIsoCode`. Support `convertCurrency()` in queries and document mapping `CurrencyIsoCode`.

### Checking the model against the org
A wrong object or field name only surfaces as `INVALID_FIELD` on the first query that uses it. An optional startup check against the describe API (`sobjects/{Object}/describe`) could report every mismatch at once: unknown fields, type mismatches, non-nullable properties for nillable fields, writes to read-only fields.

### Bulk save throughput
Each composite request holds 25 operations, so inserting thousands of records takes hundreds of requests. sObject Collections (`composite/sobjects`, 200 records per call, `allOrNone`) or Bulk API 2.0 would cut that substantially; they don't support per-record `If-Unmodified-Since`, so concurrency-checked updates would stay on the composite path.

## Usability and project maturity

### Scaffolding
`SalesforceEFCore.Design`: generate entities, mappings and relationships from the org's describe API.

### Samples
An EF sample under `samples/`. `Salesforce.Client.Sample` only exercises the raw client and lives at the repo root.

### Spec tests
The Northwind fixture's mock returns no rows, so the suite only shows which query shapes translate. It also still ignores navigations, which are now supported. Seed the mock with Northwind data and stop ignoring navigations, or replace the suite with targeted SOQL-generation tests.

### Packaging and CI
NuGet metadata, versioning and a build pipeline.

### True synchronous I/O
Sync calls currently run their async HTTP calls on the thread pool and block. A sync HTTP path (`HttpClient.Send`) would avoid the extra thread, but every handler (auth, resilience, limits) would need sync support.

## Follow-ups from the save/concurrency work

- **Saves over 25 operations aren't fully atomic.** They're split into several composite requests. The Composite Graph API (up to 500 nodes per all-or-nothing graph) could make them atomic. Confirm that it supports per-node `httpHeaders` for `If-Unmodified-Since`.
- **Concurrency precision is one second.** `If-Unmodified-Since` can't detect a competing change within the same second as the loaded version. ETag/`If-Match` might be an option where Salesforce supports it.
- **Partially applied multi-request saves.** When a later request fails, EF Core keeps the entities saved by earlier requests in the Added state, so retrying would insert them again.
