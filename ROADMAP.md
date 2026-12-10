# Roadmap

Planned work, roughly in priority order.

Done so far: synchronous I/O for synchronous calls; `EF.Constant` and boolean/computed parameters; currency literals in filters (`EF.Functions.Currency`); child aggregates in projections; composing LINQ onto `FromSoql`; binary fields (`byte[]`); large saves through sObject Collections; scaffolding entities and a `DbContext` from the org (`salesforce-ef` tool); opt-in atomic large saves (Composite Graph); polymorphic lookups (`TYPEOF`); `ConvertTimezone`; NuGet packages built in CI; samples under `samples/`; compound fields as complex types; `ConvertCurrency`; counting groups and distinct values; `ExecuteUpdate`/`ExecuteDelete`; `Distinct`; checking the model against the org (`ValidateSalesforceModelAsync`); upsert by external Id; raw SOQL (`FromSoql`); specification tests checked against Northwind data with a failure baseline in CI; configuration and validation; client credentials and JWT bearer authentication; LINQ→SOQL for objects and their parent/child relationships (includes, relationship paths, semi-joins); aggregates and `GroupBy`; date functions and literals; `queryAll`; automatic splitting of long `IN` lists; change tracking; atomic composite saves (including new parents with children); optimistic concurrency; logging; model validation; retries, timeouts and API-limit tracking; deadlock-safe sync calls; and opt-in live tests.

## Gaps users will hit quickly

### Bulk operations
- `ExecuteUpdate`/`ExecuteDelete` use sObject Collections (200 records per call); Bulk API 2.0 would suit millions of records.
- `ExecuteUpdate` with values computed from each record (`o => o.Amount * 2`): would need to fetch the inputs and compute on the client.

### Binary fields
`byte[]` fields are downloaded per record and uploaded as base64 in JSON. Multipart uploads would lift the JSON size limit for large files, and lazy or streamed downloads would avoid loading every blob of a query.

### Bulk save throughput
Large saves use sObject Collections (200 records per request). Bulk API 2.0 would suit hundreds of thousands of records. Concurrency-checked updates and deletes stay on composite requests (25 per request), since collections don't support `If-Unmodified-Since`.

## Usability and project maturity

### Scaffolding follow-ups
The scaffolder (`salesforce-ef scaffold`) covers objects, fields and relationships. Possible additions: compound fields as complex types (`BillingAddress`), a `--all-custom` / pattern selection instead of listing objects, run against a live org in the live tests, and updating existing classes instead of overwriting.

### Publishing
Packages are built by CI (version `0.1.0-preview.1`); a release workflow that publishes to NuGet on tags, with versioning, remains.

## Follow-ups from the save/concurrency work

- **Verify Composite Graph saves against an org.** `UseCompositeGraphForLargeSaves()` is opt-in because the Graph API's behavior (subrequest headers such as `If-Unmodified-Since`, response format) couldn't be confirmed from the docs. Once the live test passes, consider making it the default.
- **Concurrency precision is one second.** `If-Unmodified-Since` can't detect a competing change within the same second as the loaded version. Investigated: Salesforce's strong validation (ETag with `If-Match`) is documented only for Account records on the single-record resource, and SOQL results don't carry ETags, so it would cost an extra GET per record. Not worth it for one object; revisit if Salesforce extends it.
- **Check conditional deletes against an org.** Salesforce documents that DELETE requests don't support the conditional headers. Concurrency-checked deletes send `If-Unmodified-Since`; the live tests should confirm whether Salesforce honors it, ignores it (the delete isn't checked), or rejects it. If it's ignored or rejected, check `LastModifiedDate` with a query in the same composite request, or document that deletes aren't concurrency-checked.
