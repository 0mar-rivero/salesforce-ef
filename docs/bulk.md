# Bulk API 2.0

For thousands to millions of records, use Bulk API 2.0 jobs instead: a few asynchronous jobs instead of one API call per 200 records.

```csharp
// This operation, whatever its size:
await context.Contacts.Where(c => c.LeadSource == "Old campaign").WithBulkApi().ExecuteDeleteAsync();

// Or every ExecuteUpdate/ExecuteDelete, and SaveChanges of an object, of at least 10,000 records:
options.UseSalesforce(sf => { ... }, o => o.UseBulkApi(minimumRecords: 10_000));

// Loading data: each entity gets its new Id (they aren't tracked).
await context.Contacts.BulkInsertAsync(contacts);

// Or upserting by external Id (IsSalesforceExternalId()): updates the matching records, creates the others.
await context.Contacts.BulkUpsertAsync(contacts);

// Reading millions of records: a query job, its results read page by page.
await foreach (var contact in context.Contacts.Where(c => c.IsActive__c).WithBulkApi().AsAsyncEnumerable()) { ... }
```

With `UseBulkApi(n)`, `SaveChanges` sends at least `n` inserts, updates or deletes of one object as one Bulk API job instead of sObject Collections requests: new parents' job runs before their children's (which then reference the new Ids), and each saved entity gets its Id and becomes `Unchanged` as usual. Concurrency-checked updates and deletes, upserts and binary content stay on REST requests. Since jobs aren't atomic, a record that fails doesn't undo the others: the saved ones are accepted, and the `DbUpdateException` lists every entry that failed, with the counts (still pending, so `SaveChanges` retries only them). When a job's outcome is unknown (it was started, and then timed out, was canceled, or its state or results couldn't be read), its entries aren't sent again: `SaveChanges` refuses them until they're reloaded or detached, so a retry can't insert duplicates. With `UseCompositeGraphs(SalesforceCompositeGraphUsage.Always)` as well, large saves use composite graphs (atomic) instead.

Bulk jobs are queued by Salesforce and take seconds to minutes, so they're only worth it for large operations. They aren't atomic: each record succeeds or fails on its own. If some fail (or a job fails), a `DbUpdateException` says how many and why, and what was already applied (inserted entities have their Ids); at the client level, a failure after some jobs completed is a `SalesforceBulkException` carrying their results. Updates send `null` as a cleared field. `BulkInsertAsync` creates the records immediately (not in `SaveChanges`); parents must already be saved, and store-generated fields aren't read back. With `BulkInsertAsync` and `BulkUpsertAsync`, each entity's Id comes from the job's results, matched to it by the fields it sent (by its external Id for an upsert; numbers, date/times and checkboxes by value, as Salesforce echoes them in its own form); if saved records can't be matched, the `DbUpdateException` says how many (the records exist, those entities have no Id), also when other records failed. `SalesforceBulkOptions` sets how often jobs are checked and how long to wait (1 hour by default), and how many of a query job's result pages are downloaded at once (`MaxParallelDownloads`; Salesforce splits large results into pages of its own size, which then download in parallel and are still read in order, with at most that many pages in memory). A `WithBulkApi()` query (`ToListAsync`, `AsAsyncEnumerable`, `First`...) runs as a query job, which supports filters, ordering, `Take`, parents' fields and `IncludeDeleted()`, but not counts, aggregates or `GroupBy`, `Skip`, collection includes, polymorphic parents, binary fields or `WithUserMode()`: those fail with a `NotSupportedException` (`FromSoql` text is sent as written). `BulkUpsertAsync` takes each external Id once per call. The client exposes the jobs directly through `ISalesforceBulkClient.RunBulkJobAsync` (insert, update, upsert, delete, hard delete) and `QueryAsync` (rows as field name → text). The provider uses the bulk client registered with `AddSalesforce().AddBulkClient()` (or the one `UseSalesforce(config)` creates); with `UseSalesforce(client)`, pass the same connection's bulk client with `UseBulkClient(...)`, since an application-wide one may be another org's.
