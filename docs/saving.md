# Saving

`SaveChanges` sends all changes in one [Composite API](https://developer.salesforce.com/docs/atlas.en-us.api_rest.meta/api_rest/resources_composite_composite.htm) request with `allOrNone`, so **either every change is saved or none is**:

- Added → `POST sobjects/{Object}` (null properties are omitted so Salesforce applies defaults)
- Modified → `PATCH sobjects/{Object}/{Id}` with only the modified properties
- Deleted → `DELETE sobjects/{Object}/{Id}`

Store-generated fields such as `LastModifiedDate` are read back within the same request, so tracked entities stay current.

The Composite API allows 25 operations per request (an insert or update with store-generated fields counts as two). A larger save that fits one Composite Graph (up to 500 operations) is sent as one, which Salesforce applies all-or-nothing: the graph holds the writes, and store-generated values (`LastModifiedDate`, ...) are read back after it commits, in separate requests. Verified against a developer org by the live tests: inserts of new parents with children, updates and deletes in one graph, and that a failing graph saves nothing.

Saves over 500 operations are split into several requests instead, and so are large saves that Salesforce doesn't take in one graph: updates or deletes of entities with a concurrency token (conditional requests aren't allowed in graphs), chains of more than 15 new records referencing each other (verified: 16 fail), and binary content. Each request is atomic, but a failure in a later request does not roll back earlier ones. With `UseBulkApi(n)` ([Bulk API 2.0](bulk.md)), its jobs take precedence when one would run. A `SalesforceEventId.SaveSpansMultipleRequests` warning is logged when this happens. To keep them fast, they send what they can through sObject Collections, 200 records per request:
- inserts, by dependency level: parents in one request, then their children with the parents' new Ids
- updates and deletes of entities without a concurrency token

Store-generated values are read back afterwards, 200 records per request. Upserts, concurrency-checked changes and replaced records go through composite requests. Turn collections off with `o => o.UseSObjectCollections(false)`.

`o => o.UseCompositeGraphs(SalesforceCompositeGraphUsage.Always)` sends saves over 500 operations as several graphs too (each atomic, not together), and fails a large save checked for concurrency up front, before sending anything; `UseCompositeGraphs(SalesforceCompositeGraphUsage.Never)` never uses graphs. If a later request fails, the entities saved by earlier requests are marked as saved (with their new Ids), so calling `SaveChanges` again only retries the rest.

Removing an entity and adding a new instance with the same `Id` updates the record, replacing every writable field.

## What Salesforce changes in saved values

Salesforce stores some values differently from how they were sent. The provider reads back only store-generated fields (`LastModifiedDate`, ...), so a tracked entity keeps the values as you set them: reload it (`context.Entry(entity).ReloadAsync()`) to see the stored ones. Checked in a developer org (API v67) by the [differential tests of saves](testing.md#differential-tests-of-saves), through REST requests and the Bulk API alike:

- **Text** loses its leading and trailing whitespace (spaces, tabs, line breaks), in long text areas too. Line breaks inside a long text area stay as sent (`\r\n` included, except through the Bulk API, which saves it as `\n`); in a single-line text field (`Site`, `Title`, `NextStep`) each becomes a space. Blank text (`""`, `"   "`) is saved as null.
- **Date/times** are stored to the second: milliseconds are dropped, not rounded (`23:59:59.999` is `23:59:59`). They read back in UTC (`DateTime` of kind `Utc`, `DateTimeOffset` with offset zero); a `DateTime` of kind `Local` is sent converted to UTC, and one of kind `Unspecified` as UTC. Dates round-trip across Salesforce's range (1700-01-01 to 4000-12-31).
- **Numbers** are stored as sent, also beyond the field's decimal places (`AnnualRevenue`, with none, keeps `1000.505`; `Amount`, with two, keeps `-0.001`); Salesforce rounds them only for display. Doubles round-trip as doubles.
- **Multi-select picklists** read back in the order of the field's values in its definition, duplicates kept: `["Phone", "Email", "Phone"]` reads as `["Email", "Phone", "Phone"]`. An empty collection is saved as null, so an insert leaves it out and the field's default applies; to save it blank over a default, update it to empty after the insert.
- **Ids** read back in 18 characters, also a lookup set to a 15-character Id.
- **Other fields** may change with a save, by Salesforce's own logic or the org's automation (an opportunity's `Probability` follows its `StageName`), and children may be deleted with their parent ([model](model.md)): they aren't read back.

- **Defaults:** a property left null is omitted from an insert, and Salesforce fills it (a case's `OwnerId`, `Status` and `Priority`), but the tracked entity keeps null, also when a later tracking query returns the record: reload it, or read it with `AsNoTracking()`.
- **Read-only fields:** a change to a field that can't be updated (`IsClosed`, `CaseNumber`, a comment's `ParentId`) isn't sent, and `SaveChanges` doesn't fail, as EF Core does for store-generated and `AfterSaveBehavior.Ignore` properties.

## Partial saves

`SaveChanges` is all or nothing for each request. For imports and sync jobs, where one bad record shouldn't hold back the rest, save what Salesforce accepts and get the rest back:

```csharp
var result = await context.SaveChangesPartialAsync();
foreach (var failure in result.Failures)
    logger.LogWarning("{Entity} wasn't saved: {Errors}", failure.Entry.Entity, failure.Message);   // e.g. a validation rule's message
```

- **The saved records** are accepted (Unchanged, with their new Ids).
- **Refused records** keep their state (Added, Modified or Deleted), with Salesforce's errors. Fix them and call `SaveChanges` again, or detach them.
- **Dependent records** aren't saved either, and are reported too:
  - a new record whose new parent was refused
  - a parent whose delete would also delete a refused record (a child moved off it, or one changed elsewhere)
  - the records a refused delete would have deleted with it
- **Concurrency conflicts** are reported per record (`IsConcurrencyConflict`): reload the record before saving it again.
- **How it's sent:** requests go out with `allOrNone: false` (Composite and sObject Collections, not Composite Graphs or Bulk API jobs). Only this context's save is partial; other contexts saved meanwhile save as usual.
- **Request failures:** a failure of a whole request (signing in, the org's limits, the network) still throws a `DbUpdateException`. If records were refused before it, it's a `SalesforcePartialSaveException` with them in `Failures`, and the request's own exception inside.

## Upsert by external Id

Mark the property mapped to a Salesforce External ID field, then upsert instead of add:

```csharp
modelBuilder.Entity<Product>().Property(p => p.Sku).HasSalesforceFieldName("Sku__c").IsSalesforceExternalId();

context.Products.Upsert(new Product { Sku = "ABC-1", Name = "Widget" });   // or UpsertRange
await context.SaveChangesAsync();   // PATCH sobjects/Product2/Sku__c/ABC-1
```

The record with that external Id is updated, or created if there's none; the entity gets its Salesforce Id either way. Null properties aren't sent, so on update they leave existing values unchanged. Upserts aren't concurrency-checked, and are part of the same all-or-nothing composite request as other changes (children can reference an upserted parent). `ISalesforceClient.UpsertAsync` does the same outside EF Core.

Salesforce errors surface as `DbUpdateException` whose inner exception is a `SalesforceApiException` carrying the error code (e.g. `REQUIRED_FIELD_MISSING`). After a timeout it's a `TimeoutException`, and whether the changes were saved isn't known: see [Errors](errors.md#when-a-save-times-out). Transactions (`BeginTransaction`) are not supported, since the REST API has none that span requests: make changes that belong together in one `SaveChanges`.

## Optimistic concurrency

Mark a `DateTime`/`DateTimeOffset` property mapped to `LastModifiedDate` (or `SystemModstamp`) with `IsConcurrencyToken()`. Updates and deletes then send `If-Unmodified-Since`, and a record changed or deleted by someone else since it was loaded fails with `DbUpdateConcurrencyException`. Without a token, saves are last-write-wins.

The header has one-second precision: a competing change within the same second as the version you loaded is not detected.

An entity attached without being loaded has no version to send: `Attach(new Account { Id = id })` with a property set, `Remove(new Contact { Id = id })`, or `Update` of an object built from a request that doesn't carry the token. Salesforce would refuse its `If-Unmodified-Since` (year 1) as a conflict (checked in an org), so the save fails before anything is sent, naming the token (also for a child Salesforce would delete with its parent; a partial save reports such an entity as `CONCURRENCY_TOKEN_UNSET`, with the parent whose delete would delete it, and saves the rest): load the record first, set the version it was read with (`context.Entry(account).Property(a => a.LastModifiedDate).OriginalValue = version`, e.g. round-tripped through a web form), or, for last-write-wins, remove the token in `OnModelCreatingPartial` (`modelBuilder.Entity<Account>().Property(a => a.LastModifiedDate).IsConcurrencyToken(false)`). The scaffolder marks `LastModifiedDate` as the token on every object (`--no-concurrency`, or `ConcurrencyTokens=false` with `dotnet ef`, leaves it out).

## Bulk updates and deletes

`ExecuteUpdate` and `ExecuteDelete` change matching records without loading them into the context:

```csharp
await context.Opportunities
    .Where(o => o.CloseDate < cutoff && !o.IsClosed)
    .ExecuteUpdateAsync(s => s.SetProperty(o => o.StageName, "Closed Lost"));

await context.Contacts.Where(c => c.Account!.Name == "Defunct Inc").ExecuteDeleteAsync();
```

The provider queries the matching Ids (any translatable `Where`, `OrderBy` and `Take` work), then updates or deletes them through sObject Collections, 200 records per call. Each call is all-or-nothing, but a failure in a later call doesn't undo earlier ones; the exception says how many records were already changed. New values can be constants, variables, or computed from the record's fields and its parents' (`SetProperty(o => o.Amount, o => o.Amount * 1.1m)`, `c => c.FirstName + " " + c.LastName`, `c => c.Account.Name`): Salesforce can't compute them, so the provider queries those fields with the Ids, computes each record's value on the client, and sends the records their own values. All values are computed before anything is sent, so a failing computation (e.g. on a blank field) changes nothing. They're computed as .NET computes them, not as a formula field would: `null + " x"` is `" x"`, and formatting (`ToString()`, interpolation) uses the invariant culture. A missing parent's fields read as null (a non-nullable property's default), and a parent mapped to a record type is read only when it's of that record type. As with other providers, tracked entities aren't updated.
