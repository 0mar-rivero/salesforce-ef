# Testing

## Testing without an org

`Sussman.EntityFrameworkCore.Salesforce.Testing` gives tests an in-memory org: the context runs the same LINQ queries and saves against its records, with Salesforce's semantics (case-insensitive text, null rules, nulls sorted first ascending and last descending, as the provider sends orderings, Ids such as `001...`, `CreatedDate`/`LastModifiedDate`, all-or-nothing requests, `If-Unmodified-Since` concurrency checks):

```csharp
var org = new InMemorySalesforceOrg();
var acme = org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Acme", ["Industry"] = "Energy" });   // as the REST API stores it
org.AddValidationRule("Contact", c => c["Email"] is string e && !e.Contains('@') ? "Email isn't valid" : null);

await using var context = new CrmContext(new DbContextOptionsBuilder<CrmContext>().UseSalesforceInMemory(org).Options);
// ... the code under test: queries, SaveChanges, ExecuteUpdate/ExecuteDelete, upserts ...
Assert.Single(org.Records("Contact"));
```

Queries cover filters, ordering and paging, projections (parent paths, child collections, aggregates and grouping, with `ROLLUP`/`CUBE` subtotals), `Include`, semi-joins, multi-select picklists, date literals (on the org's clock), record types and polymorphic parents. Saves cover composite requests (new parents with children), Composite Graphs, sObject Collections, upserts by external Id and binary content. The org's clock moves a second per write (from a fixed start, if you give one), so a record changed after it was read always fails a concurrency check. What needs an org (raw SOQL with `FromSoql`, SOSL search, the Bulk API, describe and `ValidateSalesforceModelAsync`, Apex, Flows) fails with a `NotSupportedException` saying so: test those against a sandbox. A few functions are approximated, since they depend on the org's settings: `EF.Functions.ToLabel` reads the API value (no translations), `ConvertCurrency` doesn't convert, `ConvertTimezone` stays in UTC, fiscal date parts are calendar ones, and validation rules are only those added with `AddValidationRule`.

## Live tests

Tests in `tests/Sussman.EntityFrameworkCore.Salesforce.Tests/Live` run against a real org and are skipped unless enabled. They create, update and delete `Account` and `Contact` records named `efcore-live-*` and clean them up afterwards. **Use a sandbox or developer org.**

| Variable | |
| --- | --- |
| `SALESFORCE_LIVE_TESTS` | `1` to enable |
| `SALESFORCE_DOMAIN_URL` | My Domain URL, e.g. `https://yourdomain.my.salesforce.com` |
| `SALESFORCE_CLIENT_ID` | Consumer key of an app with the client credentials flow enabled |
| `SALESFORCE_CLIENT_SECRET` | Consumer secret |
| `SALESFORCE_API_VERSION` | Optional, defaults to `67.0` |
| `SALESFORCE_JWT_USERNAME` | Optional: also test the JWT bearer flow as this user (same consumer key) |
| `SALESFORCE_JWT_PRIVATE_KEY_FILE` | Optional: PEM private key for the JWT bearer test |
| `SALESFORCE_LIVE_EXTERNAL_ID_FIELD` | Optional: the Account External ID field for the upsert test (default `EfLiveExternalId__c`) |
| `SALESFORCE_LIVE_ORG_SETUP` | Optional: `0` skips the tests that change the org's setup |

The Run As user needs create/edit/delete permission on Account and Contact, can create files (ContentVersion), and needs the permissions to change setup (Customize Application, Author Apex): the tests set up what they need through the Tooling API. They create the Account field `EfLiveExternalId__c` (External ID) and the permission set `EfCore_Live_Tests` that grants access to it, enable Change Data Capture for Account, turn it on and back off for Contact, deploy and remove an Apex REST class (`EfCoreLiveEcho`), deploy the Platform Event `EfLive_Event__e`, create the managed subscriptions `EfLive_Managed_10` and `EfLive_Managed_11` on it, and deploy the Account approval process `EfLive_Approval` (activated for its test and deactivated after; Salesforce can't delete an approval process that records were submitted to, so it stays, inactive). The field, the permission set, the Platform Event and Account's Change Data Capture stay, and are reused by later runs; `SALESFORCE_LIVE_ORG_SETUP=0` skips the tests that change setup (the Change Data Capture test then needs it enabled already).

```powershell
$env:SALESFORCE_LIVE_TESTS = "1"   # plus the connection variables
dotnet test salesforce-ef.slnx --filter "Category=Live"
```

In GitHub Actions, the **Live tests** workflow runs them on both frameworks every Monday and on demand (Actions → Live tests → Run workflow), one run at a time (its concurrency group). Runs against one org must not overlap, from CI or a local machine: they share its setup (the approval test activates and deactivates `EfLive_Approval`, the Change Data Capture test turns Contact's on and off). It reads the connection settings from repository secrets (Settings → Secrets and variables → Actions):

| Secret | |
| --- | --- |
| `SALESFORCE_DOMAIN_URL` | My Domain URL |
| `SALESFORCE_CLIENT_ID` | Consumer key |
| `SALESFORCE_CLIENT_SECRET` | Consumer secret |
| `SALESFORCE_JWT_USERNAME` | Optional, for the JWT bearer test |
| `SALESFORCE_JWT_PRIVATE_KEY` | Optional: the PEM private key's contents |

Without the first three, the workflow is skipped with a notice. The upsert test's field can be changed with the repository variable `SALESFORCE_LIVE_EXTERNAL_ID_FIELD` (Settings → Secrets and variables → Actions → Variables).
