# Scaffolding a model

## The `salesforce-ef` tool

To start from the org's metadata, scaffold the classes with the `salesforce-ef` tool (or call `SalesforceScaffolder` from the `Sussman.EntityFrameworkCore.Salesforce.Design` package):

```powershell
dotnet tool install --global Sussman.EntityFrameworkCore.Salesforce.Tool --prerelease
$env:SALESFORCE_DOMAIN_URL = "https://acme.my.salesforce.com"
$env:SALESFORCE_CLIENT_ID = "..."
$env:SALESFORCE_CLIENT_SECRET = "..."   # or --username and --private-key-file for the JWT bearer flow
salesforce-ef scaffold --objects Account,Contact,Opportunity,Task,Invoice__c --output Models --namespace Crm.Models --context CrmContext

# Patterns over the org's objects (a leading ! excludes), and every custom object:
salesforce-ef scaffold --objects "Account,Billing_*__c,!*__Share" --all-custom --output Models
```

## With the EF Core tools

Or with the EF Core tools, in a project that references `Sussman.EntityFrameworkCore.Salesforce.Design` and `Microsoft.EntityFrameworkCore.Design`: the provider is the assembly `Sussman.EntityFrameworkCore.Salesforce`, the objects are the `--table` values (patterns too), and the connection string names the org (the secret is still read from `SALESFORCE_CLIENT_SECRET`):

```powershell
dotnet ef dbcontext scaffold "DomainUrl=https://acme.my.salesforce.com;ClientId=..." Sussman.EntityFrameworkCore.Salesforce `
    --table Account --table Contact --table "Invoice*__c" -o Models -c CrmContext --namespace Crm.Models
```

The connection string also takes `Username` and `PrivateKeyFile` (JWT bearer flow), `ApiVersion`, and `AllCustom`, `Enums`, `RecordTypes`, `FlatAddresses`, `ConcurrencyTokens` (`true`/`false`). `--context-dir` puts the context in its own folder and `--context-namespace` in its own namespace; `--force` overwrites edited files, as with the tool, and generated files no longer produced are listed as warnings. `--data-annotations` maps names and generated values with attributes on the classes (`[SalesforceField]`, `[SalesforceObject]`, `[SalesforceExternalId]`, `[SalesforcePicklist]`, `[ConcurrencyCheck]`, `[DatabaseGenerated]`; relationships, insert/update behaviors and address members stay in the context), `--use-database-names` keeps the API names (`Due_Date__c`, `Parent__r`) as C# names, and `--no-pluralize` names the sets after their classes. The tool takes the same as `--data-annotations`, `--api-names` and `--no-pluralize`. The connection string can also be a named one (`Name=ConnectionStrings:Salesforce`, from user secrets). The Design package depends on the current patch of `Microsoft.EntityFrameworkCore.Design`: reference that version or later.

## What it generates

It writes one class per object and a `DbContext` with the mappings: field types and nullability, `__c` names, read-only fields as store-generated, `LastModifiedDate` as a concurrency token, the external Id (when there's only one), and relationships between the scaffolded objects, polymorphic lookups included, with `OnDelete(DeleteBehavior.Cascade)` where Salesforce cascades deletes (picklists are strings marked with `IsSalesforcePicklist()`, or `[SalesforcePicklist]` with `--data-annotations`, which refuses their text ranges; multi-select picklists are `string[]`; `--enums` makes picklists enums and multi-select picklists `[Flags]` enums; `--record-types` adds a derived class per record type). Fields the describe says Salesforce can't group by (date/times, numbers with decimals, currencies, percents, long text areas, an address's coordinates) are marked with `IsSalesforceGroupable(false)` (`[SalesforceGroupable(false)]` with `--data-annotations`), so that their `GroupBy` and `Distinct` are refused before they're sent; `CreatedDate`, `LastModifiedDate` and `SystemModstamp` are marked by convention. Fields it says can't be filtered on or sorted by (long text areas such as `Description`, `Opportunity.HasOpenActivity`; `Case.Comments` only can't be filtered) are marked with `IsSalesforceFilterable(false)` and `IsSalesforceSortable(false)` (`[SalesforceFilterable(false)]`, `[SalesforceSortable(false)]`), so that their `Where` and `OrderBy` are refused before they're sent. A lookup to an object that isn't scaffolded, whose name doesn't end in `Id` (`Partner__c`), is marked with `IsSalesforceReference()` (`[SalesforceReference]`), and a text field whose name does (`JigsawContactId`) with `IsSalesforceReference(false)`, so that `CompareTextOnClient()` compares them as Salesforce does. Fields that can be updated but not set on insert aren't sent on inserts. Compound address fields become properties of a generated `Address` complex type (`account.BillingAddress.City`, mapped to `BillingCity`; custom addresses' `__s` components too; its members are strings, picklists such as `CountryCode` included, and decimals for coordinates; `--address-type` names it); `--flat-addresses` keeps them as their component fields. Unsupported fields (`base64`) are listed in a comment. The secret is only read from the environment, never from arguments.

## Regenerating

Regenerate whenever the org changes: each generated file records a hash of its content, so the tool replaces the files that are still as generated and leaves unchanged ones alone. If a file it would replace was edited, or wasn't generated, it lists it and writes nothing, since regenerating only part of the model may not compile: `--force` overwrites such files, `--keep-edited` writes the others. It also lists generated files of the same context whose objects it no longer scaffolds, without deleting them. Files from earlier versions of the tool (without a hash) are replaced. Customize the model in partial classes and the context's `OnModelCreatingPartial`, which regenerating never touches.

`--merge` (`Merge=true` in the `dotnet ef` connection string) merges the new code into edited files instead: what the generated code has and the file doesn't is added (new properties and navigations, enum values, types, `DbSet`s, a new object's configuration, and an entity's configuration lines for what its block doesn't configure yet), and everything in the file is kept as it is, your edits included (a configuration line you changed stays the only one for its member). New `[Flags]` values get bits the enum doesn't use yet, so they never collide with kept ones. Members you moved to a partial class in another file of the output directory aren't added back; members you deleted from a generated file are (ignore a field with `b.Ignore(...)` in `OnModelCreatingPartial` instead). Nothing is removed: members the new code no longer has (a field deleted in the org) are listed, so you can remove them. A file that doesn't parse is kept as it is. A class or member you renamed counts as yours, and the generated one is added next to it.
