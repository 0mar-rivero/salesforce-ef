# Lead conversion, merges, restores and duplicate rules (SOAP API)

The REST API can't convert leads, merge records, restore them from the Recycle Bin or run duplicate rules on demand. The SOAP API can, with the same sign-in and nothing deployed to the org. `UseSalesforce(config)` and the Aspire methods include its client (`Sussman.Salesforce.Soap`):

```csharp
var converted = await context.ConvertLeadAsync(lead);              // a new account, contact and opportunity
await context.ConvertLeadAsync(other, accountId: existing.Id, createOpportunity: false);

await context.MergeAsync(account, duplicate);                      // deleted, its related records moved ([first, second] merges two)

var restored = await context.Accounts.UndeleteAsync([deletedId]);  // from the Recycle Bin, all or nothing; returned tracked

var duplicates = await context.FindDuplicatesAsync(new Lead { LastName = "Doe", Company = "Acme" });
foreach (var match in duplicates.Matches)                          // the existing records the org's duplicate rules match
    Console.WriteLine($"{match.Id} ({match.MatchingRule}, {match.Confidence}%)");
```

- **Who it runs as:** the API user. A refusal (a converted lead, a locked record, a record no longer in the Recycle Bin) fails with Salesforce's error.
- **Converted status:** by default the org's first converted Lead Status. Name another with `convertedStatus:` by its API name (`LeadStatus.ApiName`), not its label: Salesforce refuses a label that differs from the API name (`INVALID_STATUS`). The default is read by API name from API version 36.0, and by label before it (`LeadStatus` has no `ApiName` there).
- **Duplicate checks:** a saved entity is checked as it is in Salesforce. An unsaved one is checked by its fields, as an insert would send them.
- **On the client:** `ISalesforceSoapClient` (`services.AddSalesforce().AddSoapClient()`) takes batches with a result per record: `ConvertLeadsAsync`, `MergeAsync`, `UndeleteAsync` (all or none, unless `allOrNone: false`) and `FindDuplicatesAsync` (or `...ByIdsAsync`). With a client passed to `UseSalesforce(client)`, pass its SOAP client with `UseSoapClient(...)`.
- **Testing:** an in-memory org runs these as Salesforce does: a merge moves related records to the master, and a restore brings back what was deleted with the record. Set its duplicate rules with `org.AddDuplicateRule(...)`.
