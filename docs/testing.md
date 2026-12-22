# Testing

## Testing without an org

`Sussman.EntityFrameworkCore.Salesforce.Testing` gives tests an in-memory org: the context runs the same LINQ queries and saves against its records, with Salesforce's semantics (text compared ignoring case as Salesforce compares it, [with full case mapping](querying.md#how-salesforce-compares-text), and grouped ignoring the case of ASCII letters, null rules, nulls sorted first ascending and last descending, as the provider sends orderings, picklists mapped to enums sorted in the enum's order, as Salesforce sorts a picklist in its values' order (a `string` picklist, and an enum stored with `HasConversion<string>()`, sort as text; an enum mapped to a text field and marked with `IsSalesforcePicklist(false)` as text, unmarked in the enum's order, as the model can't tell it from a picklist then), Ids such as `001...`, `CreatedDate`/`LastModifiedDate`, all-or-nothing requests, `If-Unmodified-Since` concurrency checks):

```csharp
using Microsoft.EntityFrameworkCore;
using Sussman.EntityFrameworkCore.Salesforce.Testing;

var org = new InMemorySalesforceOrg();
var acme = org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Acme", ["Industry"] = "Energy" });   // as the REST API stores it
org.AddValidationRule("Contact", c => c["Email"] is string e && !e.Contains('@') ? "Email isn't valid" : null);

await using var context = new CrmContext(new DbContextOptionsBuilder<CrmContext>().UseSalesforceInMemory(org).Options);
// ... the code under test: queries, SaveChanges, ExecuteUpdate/ExecuteDelete, upserts ...
Assert.Single(org.Records("Contact"));
```

Queries cover filters, ordering and paging, projections (parent paths, child collections, aggregates and grouping, with `ROLLUP`/`CUBE` subtotals), `Include`, semi-joins, multi-select picklists, date literals (on the org's clock), record types and polymorphic parents. Saves cover composite requests (new parents with children), Composite Graphs, sObject Collections, upserts by external Id and binary content. The org's clock moves a second per write (from a fixed start, if you give one), so a record changed after it was read always fails a concurrency check. What needs an org (raw SOQL with `FromSoql`, SOSL search, the Bulk API, describe and `ValidateSalesforceModelAsync`, Apex, Flows) fails with a `NotSupportedException` saying so: test those against a sandbox. A few functions are approximated, since they depend on the org's settings: `EF.Functions.ToLabel` reads the API value (no translations), `ConvertCurrency` doesn't convert, `ConvertTimezone` stays in UTC, fiscal date parts are calendar ones, and validation rules are only those added with `AddValidationRule`.

Code that reads picklist values (`GetPicklistAsync`) gets those the test sets:

```csharp
org.SetPicklist("Account", "Industry", "Banking", "Energy");   // each value is its label too

// With labels, a default value, controlling values or a record type's own values (using Sussman.Salesforce.Rest):
var partner = org.AddRecordType("Account", "Partner");
org.SetPicklist("Account", new SalesforcePicklistField(
    "Industry", [new("Energy", "Energy (partners)", [])], DefaultValue: "Energy", new Dictionary<string, int>()), partner);
```

## Live tests

Tests in `tests/Sussman.EntityFrameworkCore.Salesforce.Tests/Live` run against a real org and are skipped unless enabled. They create, update and delete `Account`, `Contact`, `Opportunity` (and other) records named `efcore-live-*` and clean them up afterwards. **Use a sandbox or developer org.**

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

The Run As user needs create/edit/delete permission on Account and Contact, can create files (ContentVersion), and needs the permissions to change setup (Customize Application, Author Apex): the tests set up what they need through the Tooling API. They create the Account field `EfLiveExternalId__c` (External ID) and the permission set `EfCore_Live_Tests` that grants access to it, enable Change Data Capture for Account, turn it on and back off for Contact, create the Account field `EfLiveLocation__c` (geolocation, with access through the same permission set), create and remove an Apex REST class (`EfCoreLiveEcho`), deploy and remove an Apex class and its test (`SussmanLiveCode`, `SussmanLiveTest`), turn on debug logs for the Run As user and off again (its debug level, `Sussman_Debug_...`, stays), add a converted Lead Status (`EfLive_Converted`) and remove it, deploy the Platform Event `EfLive_Event__e`, create the managed subscriptions `EfLive_Managed_10` and `EfLive_Managed_11` on it, and deploy the Account approval process `EfLive_Approval` (activated for its test and deactivated after; Salesforce can't delete an approval process that records were submitted to, so it stays, inactive). The fields, the permission set, the Platform Event, its managed subscriptions and Account's Change Data Capture stay, and are reused by later runs; `SALESFORCE_LIVE_ORG_SETUP=0` skips the tests that change setup (the Change Data Capture test then needs it enabled already).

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

Without the first three, the workflow is skipped with a notice. Two optional repository variables (Settings → Secrets and variables → Actions → Variables): `SALESFORCE_LIVE_ORG_SETUP` set to `0` skips the tests that change the org's setup, and `SALESFORCE_LIVE_EXTERNAL_ID_FIELD` changes the upsert test's field. A run takes about an hour. In a public repository the job log is public too: secrets are masked in it, but a failed test's message can name the org's records.

### Scenario tests

`LiveScenarioTests` is what a small CRM app writes, over a model mapped as the scaffolder maps Account, Contact, Opportunity, Case, Lead, Task and User (concurrency tokens, picklists, the fields Salesforce can't group, filter or sort by): the model checked against the org, dashboards (`GroupBy` with `Count`/`Sum`, by a date's year and month and by a parent's field), paged, searched and filtered lists, details pages with filtered and ordered includes, DTO projections with children's counts, sums and lists, nullable values, date filters, `Any`/`All`, compiled queries; and the saves: a graph of new records in one `SaveChanges`, tracked and detached updates, an entity attached without its concurrency token, a conflict, a refused record (also in a partial save), children added and moved, deletes, `ExecuteUpdate` and `ExecuteDelete`. Each query is compared with LINQ to objects over the records it creates (`efcore-live-scenario-<random>-`), which it deletes even when it fails.

### Differential tests

`LiveDifferentialTests` (in `Live/Differential`) compares the provider with LINQ against the org. It seeds a fixed set of accounts, contacts and opportunities (`DifferentialData`): nulls in every field type it uses, mixed case, accents and punctuation in text, negative, zero and fractional numbers, dates, checkboxes, missing parents, accounts without children and repeated values to group by. Their names start with a marker of the run (`efcore-live-diff-<random>-`), which every query filters by, so parallel runs and leftovers don't interfere. It reads them once, plainly and without tracking, and links them in memory. Then it runs each query of the catalogue (`DifferentialCatalogue`) through the provider and as LINQ to objects over those rows, and compares the results. The records are deleted at the end, and records of runs that crashed (over an hour old) at the start. A run takes about 30 seconds per framework.

LINQ to objects runs with the semantics the provider documents (`SalesforceSemanticsQueryable`): a member of a null (a missing parent) is null, and text compares ignoring case as Salesforce compares it ([with full case mapping](querying.md#how-salesforce-compares-text): `==`, `Equals`, `StartsWith`/`EndsWith`/`Contains`, `Contains` of a list, `EF.Functions.Like`; `GroupBy` and `Distinct` of text ignoring the case of ASCII letters only, as `GROUP BY` does; a case conversion compared, `c.FirstName.ToLower() == "ana"`, as LINQ compares the converted text, ordinally), and orders text as Salesforce does (`string.Compare`, orderings: [ASCII first, its letters ignoring case, then other characters by code point](querying.md#how-salesforce-orders-text), checked in an `en_US` org; an org with another locale may order differently). Picklists sort in their values' order in the field's definition: `StageName` is mapped to an enum declared in that order, which LINQ (and the in-memory org) sorts the same way, while `Industry`, a `string` picklist whose order the model doesn't know, is a known difference. Keep the enum's members in the org's order (regenerate rather than merge), and map only picklists to enums: the in-memory org can't tell an enum mapped to a text field from a picklist.

The report (in the test output, and the failure message) counts the cases by outcome and lists those that didn't pass: `Mismatch` (the SOQL sent, LINQ's result and the org's), `UnexpectedRefusal` (the translation error), `Error` (the provider threw something else, such as an API error, or an exception LINQ doesn't throw), `RefusedAsDocumented`, and `KnownDifference` (both results; it doesn't fail the test). Mismatches, unexpected refusals and errors fail it. A known-difference case that passes is listed with the org's result, as data. Both sides throwing the same exception (`First` of no rows) is a match.

To add a case, append it to `DifferentialCatalogue.Build()`:

```csharp
yield return new("Contacts: Title == \"abe\"", s => s.Contacts.Where(c => c.Title == "abe").Select(c => c.LastName));
yield return new("Contacts: OrderBy Birthdate, LastName", s => s.Contacts.OrderBy(c => c.Birthdate).ThenBy(c => c.LastName).Select(c => c.LastName))
{
    Ordered = true // the order matters: order totally, with a tie-breaker
};
```

- **The query** runs over `s.Accounts`, `s.Contacts` and `s.Opportunities` (the run's records; `s.Marker` is the names' prefix). It returns rows (read synchronously) or a value (`Count()`, `First()`). Project the fields to compare (an entity's own fields are compared, not its navigations).
- **`Expected`**: the LINQ to objects result, when the query can't run as LINQ to objects (`EF.Functions.Rollup`).
- **`Ordered`**: compare the rows in order. Otherwise rows, and collections in them, are compared sorted.
- **`IgnoreCase`**: compare text ignoring case, for a group's key, which Salesforce takes from one of the group's rows.
- **`KnownDifference`**: a documented difference, with why: reported, not failed.
- **`Refused`**: the documented reason the provider refuses the query; the test fails if it translates.
- **`CompareTextOnClient`**: run the query through a context with `CompareTextOnClient()`, which compares text on the client where the provider otherwise refuses to.

`DifferentialInMemoryTests` runs the same catalogue against the in-memory org in the unit tests, which checks the cases and the harness without an org. To seed more data, add rows to `DifferentialData` (and keep the in-memory test passing).

### Differential tests of saves

`LiveDifferentialSaveTests` (in `Live/Differential`) does the same for writes: each case of `DifferentialSaveCatalogue` saves through the provider, then reads the records back through a fresh context and compares them, field by field, with the state the save intends: the tracked entities after `SaveChanges`, or LINQ to objects over the records read before an `ExecuteUpdate`/`ExecuteDelete` (the new values computed from the same expressions, as the provider documents: .NET's semantics, the invariant culture, a missing parent's fields as null). It also compares what the save reports (counts, a partial save's failures and states, `DbUpdateConcurrencyException`) with what's documented, and records the API calls each save made (`composite`, `composite.graph`, `composite.sobjects`, Bulk API `jobs`), to check which path it took.

Before comparing, the expected values get the changes Salesforce makes to saved values, each checked in the test org ([Saving](saving.md#what-salesforce-changes-in-saved-values)): text trimmed, line breaks in single-line text as spaces, blank text as null, Ids in 18 characters, date/times in UTC to the second, multi-select values in the field's order (`SaveNormalization`). A change the test didn't expect is a mismatch.

- **`Saves_leave_the_org_in_the_state_they_intend`**: inserts (one record, 30 in a Composite Graph, parents and children through sObject Collections, a new parent with 27 children in a graph), updates (only changed fields sent, fields set to null, dates, date/times in other time zones and every `DateTimeKind`, decimals, doubles, checkboxes, picklists, a multi-select changed in place, a lookup set to a 15-character Id, 30 records in a graph or through collections), deletes (Salesforce deleting an account's children, `OnDelete(Cascade)` with them loaded), replacing a record (remove and add with its Id), concurrency (a change and a delete after a competing change throw `DbUpdateConcurrencyException`; the competing change is saved again until it's in a later second than the loaded version, as `If-Unmodified-Since` has one-second precision, so the conflict is always detected), partial saves (refused records, a dependent, a stale concurrency-checked update), `ExecuteUpdate`/`ExecuteDelete` (constants, nulls, values computed from the record's and its parent's fields, `OrderBy`/`Take`), and an upsert by external Id. About 55 seconds per framework.
- **`Bulk_API_saves_and_reads_match_the_REST_ones`** (trait `Live=Bulk`): `WithBulkApi()` reads compared with the same REST queries (nulls, dates, date/times, numbers, multi-selects, parents' fields), `SaveChanges` with `UseBulkApi(5)`, `BulkInsertAsync`, `BulkUpsertAsync`, and `WithBulkApi()` `ExecuteUpdate`/`ExecuteDelete`. Bulk jobs take seconds each: 4 to 6 minutes per framework. Leave it out with `--filter "Category=Live&Live!=Bulk"`.

Upserts use the Account External ID field `SALESFORCE_LIVE_EXTERNAL_ID_FIELD` (`EfLiveExternalId__c`, which the setup tests create); without it in the org, those cases are skipped and reported as such. The multi-select cases use `QuickText.Channel`, the only multi-select picklist a developer org's standard objects have that the API user can write. Records are named with a marker of the run (`efcore-live-dsave-<random>-`) and deleted at the end, and those of crashed runs (over an hour old) at the start.

The report lists every case with its outcome, time and API calls, and the checks that differ with both sides: `Mismatch` and `Error` fail the test; `KnownDifference` (a documented difference in the checks the case names in `KnownDifferenceChecks`, such as an empty multi-select taking the field's default on insert; a mismatch of another check of the case is a `Mismatch`) and `Skipped` don't. To add a case, append a `SaveCase` to `DifferentialSaveCatalogue.Rest` or `.Bulk`: save through `s.Context()`, then `s.CheckStateAsync("what", expected)` and `s.Check("what", expected, actual)`; an `ExecuteUpdate` is `Update<T>(name, bulk, filter, DiffSetter<T>.Of(property, value), ...)`.
