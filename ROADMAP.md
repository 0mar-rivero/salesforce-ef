# Roadmap

Planned work, roughly in priority order.

Done so far: scaffolding entities and a `DbContext` from the org (`salesforce-ef` tool); opt-in atomic large saves (Composite Graph); polymorphic lookups (`TYPEOF`); `ConvertTimezone`; NuGet packages built in CI; samples under `samples/`; compound fields as complex types; `ConvertCurrency`; counting groups and distinct values; `ExecuteUpdate`/`ExecuteDelete`; `Distinct`; checking the model against the org (`ValidateSalesforceModelAsync`); upsert by external Id; raw SOQL (`FromSoql`); specification tests checked against Northwind data with a failure baseline in CI; configuration and validation; client credentials and JWT bearer authentication; LINQ→SOQL for objects and their parent/child relationships (includes, relationship paths, semi-joins); aggregates and `GroupBy`; date functions and literals; `queryAll`; automatic splitting of long `IN` lists; change tracking; atomic composite saves (including new parents with children); optimistic concurrency; logging; model validation; retries, timeouts and API-limit tracking; deadlock-safe sync calls; and opt-in live tests.

## Gaps users will hit quickly

### Bulk operations
- `ExecuteUpdate`/`ExecuteDelete` use sObject Collections (200 records per call); Bulk API 2.0 would suit millions of records.
- `ExecuteUpdate` with values computed from each record (`o => o.Amount * 2`): would need to fetch the inputs and compute on the client.
- `FromSoql` queries can't be composed with further LINQ operators; parsing and extending the SOQL would allow `Where`/`OrderBy`/`Take` on them.

### Query follow-ups
- `EF.Constant(...)` isn't supported (6 specification tests).
- Aggregates over child collections in projections (`a.Contacts.Count()`); SOQL can't select them, so this needs a second query.

### Binary fields
Binary fields (`byte[]`, e.g. `ContentVersion.VersionData`, `Attachment.Body`) aren't supported. Queries return a URL to the blob rather than its content, so this needs a separate download (and multipart upload for writes).

### Multi-currency
`EF.Functions.ConvertCurrency` converts in projections. Filters still compare in the record's currency; support ISO-prefixed literals (`Amount > USD5000`) for currency-aware filters.

### Bulk save throughput
Each composite request holds 25 operations, so inserting thousands of records takes hundreds of requests. sObject Collections (`composite/sobjects`, 200 records per call, `allOrNone`) or Bulk API 2.0 would cut that substantially; they don't support per-record `If-Unmodified-Since`, so concurrency-checked updates would stay on the composite path.

## Usability and project maturity

### Scaffolding follow-ups
The scaffolder (`salesforce-ef scaffold`) covers objects, fields and relationships. Possible additions: compound fields as complex types (`BillingAddress`), a `--all-custom` / pattern selection instead of listing objects, run against a live org in the live tests, and updating existing classes instead of overwriting.

### Publishing
Packages are built by CI (version `0.1.0-preview.1`); a release workflow that publishes to NuGet on tags, with versioning, remains.

### True synchronous I/O
Sync calls currently run their async HTTP calls on the thread pool and block. A sync HTTP path (`HttpClient.Send`) would avoid the extra thread, but every handler (auth, resilience, limits) would need sync support.

## Follow-ups from the save/concurrency work

- **Verify Composite Graph saves against an org.** `UseCompositeGraphForLargeSaves()` is opt-in because the Graph API's behavior (subrequest headers such as `If-Unmodified-Since`, response format) couldn't be confirmed from the docs. Once the live test passes, consider making it the default.
- **Concurrency precision is one second.** `If-Unmodified-Since` can't detect a competing change within the same second as the loaded version. ETag/`If-Match` might be an option where Salesforce supports it.
