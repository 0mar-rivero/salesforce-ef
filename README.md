# Salesforce Entity Framework Core Provider

[![CI](https://github.com/0mar-rivero/salesforce-ef/actions/workflows/ci.yml/badge.svg)](https://github.com/0mar-rivero/salesforce-ef/actions/workflows/ci.yml) [![NuGet](https://img.shields.io/nuget/vpre/Sussman.EntityFrameworkCore.Salesforce.svg)](https://www.nuget.org/packages/Sussman.EntityFrameworkCore.Salesforce) [![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

An Entity Framework Core provider for Salesforce, and .NET clients for its REST, Bulk, Pub/Sub, Tooling, GraphQL and Reports APIs: query the org with LINQ (translated to SOQL), save changes with change tracking, and scaffold a model from the org's objects. It's a preview (`0.1.0-preview.*`): the API may still change between versions ([changelog](https://github.com/0mar-rivero/salesforce-ef/blob/master/CHANGELOG.md)).

## Quick start

```powershell
dotnet add package Sussman.EntityFrameworkCore.Salesforce --prerelease
dotnet user-secrets init
dotnet user-secrets set "Salesforce:DomainUrl" "https://yourdomain.my.salesforce.com"
dotnet user-secrets set "Salesforce:Authentication:ClientId" "<consumer key>"
dotnet user-secrets set "Salesforce:Authentication:ClientSecret" "<consumer secret>"
```

The consumer key and secret come from a Connected App (or External Client App) with the client credentials flow and a Run As user: see [Getting started](#getting-started). Then map the objects (or scaffold them: `dotnet tool install -g Sussman.EntityFrameworkCore.Salesforce.Tool --prerelease`, then `salesforce-ef scaffold --objects Account,Contact` with the connection in `SALESFORCE_DOMAIN_URL`, `SALESFORCE_CLIENT_ID` and `SALESFORCE_CLIENT_SECRET`), register the context, and query and save as with any EF Core provider:

```csharp
// Program.cs
using Microsoft.EntityFrameworkCore;   // UseSalesforce; AddSalesforce is in Microsoft.Extensions.DependencyInjection

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSalesforce().AddRestClient();          // the "Salesforce" configuration section
builder.Services.AddDbContext<CrmContext>(o => o.UseSalesforce());
var app = builder.Build();

// SELECT Id, Industry, Name FROM Account WHERE (Industry = 'Energy') ORDER BY Name ASC LIMIT 10
app.MapGet("/accounts", (CrmContext context) =>
    context.Accounts.Where(a => a.Industry == "Energy").OrderBy(a => a.Name).Take(10).ToListAsync());

app.MapPost("/accounts", async (CrmContext context, Account account) =>
{
    context.Accounts.Add(account);
    await context.SaveChangesAsync();                      // POST sobjects/Account; the new Id is read back
    return Results.Created($"/accounts/{account.Id}", account);
});

app.Run();
```

```csharp
// CrmContext.cs
using Microsoft.EntityFrameworkCore;

public class CrmContext(DbContextOptions<CrmContext> options) : DbContext(options)
{
    public DbSet<Account> Accounts => Set<Account>();
}

public class Account
{
    public string Id { get; set; } = null!;
    public string? Name { get; set; }
    public string? Industry { get; set; }
}
```

Classes map to objects by name and properties to fields (`Industry`, or `HasSalesforceFieldName("Region__c")` for custom ones); `await context.Database.ValidateSalesforceModelAsync()` checks the model against the org. [`samples/`](https://github.com/0mar-rivero/salesforce-ef/tree/master/samples) has a console app, a web API and an events app.

## Packages

| Package | Namespace | Contents |
| --- | --- | --- |
| `Sussman.EntityFrameworkCore.Salesforce` | `Sussman.EntityFrameworkCore.Salesforce` | The EF Core provider: translates LINQ to SOQL and saves changes through the sObject REST API (and the Bulk API). |
| `Sussman.EntityFrameworkCore.Salesforce.Design` | `Sussman.EntityFrameworkCore.Salesforce.Design` | Scaffolding entities and a `DbContext` from the org's metadata. |
| `Sussman.EntityFrameworkCore.Salesforce.Tool` | | The `salesforce-ef` command-line tool for scaffolding. |
| `Sussman.Salesforce.Core` | `Sussman.Salesforce`, `Sussman.Salesforce.Authentication`, `Sussman.Salesforce.Configuration` | What every API client shares: configuration, authentication (client credentials, JWT bearer, the signed-in user), the HTTP pipeline (retries, timeouts, API limits, tracing and metrics) and errors. |
| `Sussman.Salesforce.Rest` | `Sussman.Salesforce.Rest` | The REST API client: SOQL and SOSL, records, Composite and Collections APIs, describe, limits and record counts, files, picklists (with an opt-in cache), list views, approvals, page layouts and quick actions, recently viewed records, Event Monitoring log files; and a health check. |
| `Sussman.Salesforce.Bulk` | `Sussman.Salesforce.Bulk` | The Bulk API 2.0 client: ingest jobs for millions of records. |
| `Sussman.Salesforce.Soap` | `Sussman.Salesforce.Soap` | The SOAP API's record operations the REST API lacks: lead conversion, merges, restores, duplicate rules. |
| `Sussman.Salesforce.Tooling` | `Sussman.Salesforce.Tooling` | The Tooling API client: tooling queries and records (custom fields, Apex classes), enabling Change Data Capture, field access through permission sets, anonymous Apex, Metadata API deployments and retrieves, running Apex tests, debug logs. |
| `Sussman.Salesforce.GraphQL` | `Sussman.Salesforce.GraphQL` | The GraphQL API client: queries of several objects with parents, children, filters, paging and aggregates in one request, with the records flattened. |
| `Sussman.Salesforce.Analytics` | `Sussman.Salesforce.Analytics` | The Reports and Dashboards API client: list, create and run reports (with filters, synchronously or asynchronously), and read their rows, groups and totals, or map rows onto your own classes; refresh and read dashboards. |
| `Sussman.Salesforce.PubSub` | `Sussman.Salesforce.PubSub` | The Pub/Sub API client (gRPC): subscribe to Change Data Capture and Platform Events, publish Platform Events. |
| `Sussman.EntityFrameworkCore.Salesforce.PubSub` | `Sussman.EntityFrameworkCore.Salesforce` | Change Data Capture as typed entity changes: `context.Accounts.SubscribeChangesAsync()`. |
| `Sussman.EntityFrameworkCore.Salesforce.Testing` | `Sussman.EntityFrameworkCore.Salesforce.Testing` | An in-memory org for tests: `options.UseSalesforceInMemory(org)` runs the same queries and saves against seeded records. |
| `Sussman.Aspire.Salesforce` | `Sussman.Aspire.Salesforce` | The .NET Aspire client integration: `builder.AddSalesforceClient("salesforce")` registers the API clients from the connection string, with a health check, tracing and metrics. |
| `Sussman.Aspire.EntityFrameworkCore.Salesforce` | `Sussman.Aspire.EntityFrameworkCore.Salesforce` | The same for the provider: `builder.AddSalesforceDbContext<CrmContext>("salesforce")`, `AddKeyedSalesforceDbContext<T>(name)` for a context over another connection, and `EnrichSalesforceDbContext<T>()` for a context the app registered itself. |
| `Sussman.Aspire.Hosting.Salesforce` | `Sussman.Aspire.Hosting.Salesforce` | The AppHost resource: `builder.AddSalesforce("salesforce")`, the org's connection as parameters, for projects to reference. |

Package IDs, assemblies and namespaces match (`Sussman.*`). As is usual for EF Core providers and Aspire integrations, the entry points are in the namespaces you already import:
- **`Microsoft.EntityFrameworkCore`:** `UseSalesforce`, the model configuration (`ToSalesforceObject`, `HasSalesforceFieldName`, ...), `EF.Functions`, and the query and `DatabaseFacade` extensions.
- **`Microsoft.Extensions.DependencyInjection`:** `AddSalesforce`, `AddRestClient` and the other clients, and the health check.
- **`Microsoft.Extensions.Hosting`:** the Aspire client integrations.
- **`Aspire.Hosting`:** the AppHost resource.

The types (configuration, clients, results) are in the `Sussman.*` namespaces above.

**Breaking change before the first release:** code built from this repository earlier used `Salesforce.*` namespaces (`Salesforce.EntityFrameworkCore`, `Salesforce.Rest`, ...). Switch them to the `Sussman.*` ones in the table, and drop the usings that only brought in the entry points: those now come with `Microsoft.EntityFrameworkCore` and `Microsoft.Extensions.DependencyInjection`. The `dotnet ef dbcontext scaffold` provider argument is `Sussman.EntityFrameworkCore.Salesforce`.

None of the API clients depends on EF Core; use them on their own, or alongside the provider. They share one connection:

```csharp
builder.Services.AddSalesforce()      // the "Salesforce" configuration section: domain, authentication, resilience
    .AddRestClient()                  // ISalesforceClient
    .AddBulkClient()                  // ISalesforceBulkClient
    .AddPubSubClient()                // ISalesforcePubSubClient
    .AddToolingClient()               // ISalesforceToolingClient
    .AddGraphQLClient()               // ISalesforceGraphQLClient
    .AddReportsClient();              // ISalesforceReportsClient
```

```powershell
dotnet add package Sussman.EntityFrameworkCore.Salesforce --prerelease
```

The packages target .NET 10 (with EF Core 10) and .NET 11 (with EF Core 11); NuGet picks the build matching your app.

This is a community project, not affiliated with or endorsed by Salesforce. Salesforce is a trademark of Salesforce, Inc.

## Getting started

### 1. Create an External Client App / Connected App

Create a Connected App (or External Client App) with OAuth enabled and the `api` scope, then pick a flow:

- **Client credentials** (`Flow: ClientCredentials`): enable *Client Credentials Flow* and set a *Run As* user; queries and saves run as that user. Needs the consumer key and secret, and your **My Domain** URL (e.g. `https://yourdomain.my.salesforce.com`) as `DomainUrl`.
- **JWT bearer** (`Flow: JwtBearer`): enable *Use digital signatures* and upload a certificate; pre-authorize the user (*Admin approved users are pre-authorized*). Needs the consumer key, the username to act as, and the certificate's private key (`PrivateKey` as PEM text, or `PrivateKeyFile`). `DomainUrl` may be your My Domain or `https://login.salesforce.com`; requests are sent to the `instance_url` Salesforce returns. The JWT audience defaults to `https://test.salesforce.com` for sandbox domains and `https://login.salesforce.com` otherwise (override with `Audience`).

Keep secrets and keys out of source control, e.g. with `dotnet user-secrets` or environment variables. The configuration is validated on first use, and every problem is reported at once.

### 2. Configure the context

Option A: register the client from configuration and let EF Core resolve it (recommended for ASP.NET Core and the generic host):

```csharp
builder.Services.AddSalesforce()       // binds the "Salesforce" configuration section
    .AddRestClient()
    .AddBulkClient();                  // for the Bulk API features (optional)
builder.Services.AddDbContext<CrmContext>(options => options.UseSalesforce());
```

```json
{
  "Salesforce": {
    "DomainUrl": "https://yourdomain.my.salesforce.com",
    "ApiVersion": "67.0",
    "Authentication": { "Flow": "ClientCredentials", "ClientId": "...", "ClientSecret": "..." }
  }
}
```

Option B: configure the connection in code:

```csharp
options.UseSalesforce(sf =>
{
    sf.DomainUrl = "https://yourdomain.my.salesforce.com";
    sf.Authentication = new() { ClientId = clientId, ClientSecret = clientSecret };
});
```

For JWT bearer:

```json
"Authentication": { "Flow": "JwtBearer", "ClientId": "...", "Username": "integration@acme.com", "PrivateKeyFile": "/secrets/salesforce.key" }
```

Option C: pass your own `ISalesforceClient`, e.g. one using a different authentication flow: `options.UseSalesforce(client)`. Or register your own `ISalesforceAuthenticator` and leave `Authentication` unset.

#### Acting as the signed-in user

By default every call runs as the integration user. In a web app, calls can instead run as the user making the request, so Salesforce applies their permissions and sharing and records show them as the creator. Register an `ISalesforceUserContext` that reads the current request; it's read on every call, so register it as a singleton:

```csharp
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<ISalesforceUserContext, SignedInSalesforceUser>();

public sealed class SignedInSalesforceUser(IHttpContextAccessor http) : ISalesforceUserContext
{
    // JWT bearer flow: act as this user (pre-authorized for the connected app). Tokens are cached per user, in memory.
    public string? Username => http.HttpContext?.User.FindFirst("salesforce_username")?.Value;

    // Or: the user's own token from signing in with Salesforce (OpenID Connect). It isn't refreshed by the provider.
    public async ValueTask<SalesforceToken?> GetAccessTokenAsync(CancellationToken cancellationToken)
        => http.HttpContext is { } context
           && await context.GetTokenAsync("access_token") is { } token
           && context.User.FindFirst("salesforce_instance_url")?.Value is { } instanceUrl
            ? new SalesforceToken(token, instanceUrl)
            : null;
}
```

Return `null` from both to use the integration user (e.g. outside a request, in background jobs). Don't keep per-request state in fields: clients and pooled contexts outlive requests. It applies to clients from `AddSalesforceClient()`, contexts using them (`UseSalesforce()`, pooled or not), and contexts configured with `UseSalesforce(config)`. `Username` requires the JWT bearer flow; a user-supplied token is used as-is, so an expired one fails with `401` instead of being refreshed. Health checks always run as the integration user.

### 3. Map entities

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

Or with the EF Core tools, in a project that references `Sussman.EntityFrameworkCore.Salesforce.Design` and `Microsoft.EntityFrameworkCore.Design`: the provider is the assembly `Sussman.EntityFrameworkCore.Salesforce`, the objects are the `--table` values (patterns too), and the connection string names the org (the secret is still read from `SALESFORCE_CLIENT_SECRET`):

```powershell
dotnet ef dbcontext scaffold "DomainUrl=https://acme.my.salesforce.com;ClientId=..." Sussman.EntityFrameworkCore.Salesforce `
    --table Account --table Contact --table "Invoice*__c" -o Models -c CrmContext --namespace Crm.Models
```

The connection string also takes `Username` and `PrivateKeyFile` (JWT bearer flow), `ApiVersion`, and `AllCustom`, `Enums`, `RecordTypes`, `FlatAddresses`, `ConcurrencyTokens` (`true`/`false`). `--context-dir` puts the context in its own folder and `--context-namespace` in its own namespace; `--force` overwrites edited files, as with the tool, and generated files no longer produced are listed as warnings. `--data-annotations` maps names and generated values with attributes on the classes (`[SalesforceField]`, `[SalesforceObject]`, `[SalesforceExternalId]`, `[ConcurrencyCheck]`, `[DatabaseGenerated]`; relationships, insert/update behaviors and address members stay in the context), `--use-database-names` keeps the API names (`Due_Date__c`, `Parent__r`) as C# names, and `--no-pluralize` names the sets after their classes. The tool takes the same as `--data-annotations`, `--api-names` and `--no-pluralize`. The connection string can also be a named one (`Name=ConnectionStrings:Salesforce`, from user secrets). The Design package depends on the current patch of `Microsoft.EntityFrameworkCore.Design`: reference that version or later.

It writes one class per object and a `DbContext` with the mappings: field types and nullability, `__c` names, read-only fields as store-generated, `LastModifiedDate` as a concurrency token, the external Id (when there's only one), and relationships between the scaffolded objects, polymorphic lookups included, with `OnDelete(DeleteBehavior.Cascade)` where Salesforce cascades deletes (multi-select picklists are `string[]`; `--enums` makes picklists enums and multi-select picklists `[Flags]` enums; `--record-types` adds a derived class per record type). Fields that can be updated but not set on insert aren't sent on inserts. Compound address fields become properties of a generated `Address` complex type (`account.BillingAddress.City`, mapped to `BillingCity`; custom addresses' `__s` components too; its members are strings, picklists such as `CountryCode` included, and decimals for coordinates; `--address-type` names it); `--flat-addresses` keeps them as their component fields. Unsupported fields (`base64`) are listed in a comment. The secret is only read from the environment, never from arguments.

Regenerate whenever the org changes: each generated file records a hash of its content, so the tool replaces the files that are still as generated and leaves unchanged ones alone. If a file it would replace was edited, or wasn't generated, it lists it and writes nothing, since regenerating only part of the model may not compile: `--force` overwrites such files, `--keep-edited` writes the others. It also lists generated files of the same context whose objects it no longer scaffolds, without deleting them. Files from earlier versions of the tool (without a hash) are replaced. Customize the model in partial classes and the context's `OnModelCreatingPartial`, which regenerating never touches.

`--merge` (`Merge=true` in the `dotnet ef` connection string) merges the new code into edited files instead: what the generated code has and the file doesn't is added (new properties and navigations, enum values, types, `DbSet`s, a new object's configuration, and an entity's configuration lines for what its block doesn't configure yet), and everything in the file is kept as it is, your edits included (a configuration line you changed stays the only one for its member). New `[Flags]` values get bits the enum doesn't use yet, so they never collide with kept ones. Members you moved to a partial class in another file of the output directory aren't added back; members you deleted from a generated file are (ignore a field with `b.Ignore(...)` in `OnModelCreatingPartial` instead). Nothing is removed: members the new code no longer has (a field deleted in the org) are listed, so you can remove them. A file that doesn't parse is kept as it is. A class or member you renamed counts as yours, and the generated one is added next to it.

Entities map to sObjects by CLR type name and to fields by property name. Override either with explicit mappings:

```csharp
public class Invoice
{
    public string Id { get; set; } = null!;
    public decimal Amount { get; set; }
    public DateOnly DueDate { get; set; }
    public string? OwnerName { get; set; }
    public DateTime LastModifiedDate { get; set; }
}

modelBuilder.Entity<Invoice>(b =>
{
    b.ToSalesforceObject("Invoice__c");
    b.Property(i => i.Amount).HasSalesforceFieldName("Amount__c");
    b.Property(i => i.DueDate).HasSalesforceFieldName("Due_Date__c");
    b.Property(i => i.OwnerName).HasSalesforceFieldName("Owner.Name"); // relationship field, read-only
    b.Property(i => i.LastModifiedDate).IsConcurrencyToken();           // optimistic concurrency (see Saving)
});
```

Or with attributes, which fluent configuration overrides:

```csharp
[SalesforceObject("Invoice__c")]
public class Invoice
{
    public string Id { get; set; } = null!;
    [SalesforceField("Amount__c")] public decimal Amount { get; set; }
    [SalesforceField("Erp_Key__c"), SalesforceExternalId] public string? ErpKey { get; set; }
    [ConcurrencyCheck] public DateTime LastModifiedDate { get; set; }
}
```

- A string key mapped to the `Id` field is treated as server-generated. After `SaveChanges`, added entities get their Salesforce Id.
- System audit fields (`CreatedDate`, `CreatedById`, `LastModifiedDate`, `LastModifiedById`, `SystemModstamp`) are treated as store-generated: never sent on save, re-read after it.
- Map Salesforce **Date** fields to `DateOnly` and **Date/Time** fields to `DateTime` (UTC) or `DateTimeOffset`.
- Picklists can be mapped to `string` or to an `enum`. An enum member maps to the picklist value of the same name; for other values use `[JsonStringEnumMemberName("Closed Won")]` (or `[EnumMember(Value = "Closed Won")]`). The same mapping is used for reads, filters and saves, and a value with no matching member fails with a descriptive error.
- **Multi-select picklists** map to a collection of strings (`string[]`, `List<string>`, `HashSet<string>` or an interface they implement) or to a `[Flags]` enum whose single-bit members are the values (named as for picklists). The stored `Golf;Tennis` reads as `["Golf", "Tennis"]` or `Interest.Golf | Interest.Tennis`, and a blank field as an empty collection or `0`. Changes inside a collection (`contact.Interests.Add("Golf")`) are detected. In filters, `c.Interests.Contains("Golf")` and `c.Interests.HasFlag(Interest.Golf | Interest.Tennis)` become `INCLUDES ('Golf')` and `INCLUDES ('Golf;Tennis')` (both values), and their negations `EXCLUDES`.
- **Record types:** `HasSalesforceRecordType("Enterprise")` maps an entity to the records of one record type (by developer name). Its queries add `RecordType.DeveloperName = 'Enterprise'`, including child collections and inner joins; an included parent of another record type reads as `null`. Inserts set `RecordTypeId` (looked up once per context and object, unless the entity sets it). Map more entity types to the same object for its other record types, or one without a record type for all its records. Upserts set it too, which moves a matched record to that record type. `FromSoql` text isn't restricted to the record type, and an entity mapped to a record type can't be a polymorphic lookup's parent (SOQL can't check its record type), which fails with an explanation.

  ```csharp
  modelBuilder.Entity<EnterpriseAccount>().ToSalesforceObject("Account").HasSalesforceRecordType("Enterprise");
  ```
- **Record types as inheritance:** derive a class per record type from the object's class, and each record is materialized as its record type's class:

  ```csharp
  public class Account { public string Id { get; set; } = null!; public string? Name { get; set; } }
  public class EnterpriseAccount : Account { public string? Tier { get; set; } }      // Tier__c
  public class SmallBusinessAccount : Account { public int? Employees { get; set; } } // NumberOfEmployees

  modelBuilder.Entity<EnterpriseAccount>().HasSalesforceRecordType("Enterprise");
  modelBuilder.Entity<SmallBusinessAccount>().HasSalesforceRecordType("Small_Business");

  var accounts = await context.Accounts.ToListAsync();                    // EnterpriseAccount, SmallBusinessAccount or Account
  var enterprise = await context.Set<EnterpriseAccount>().ToListAsync(); // WHERE RecordType.DeveloperName = 'Enterprise'
  ```

  The discriminator is the record's `RecordType.DeveloperName` (configured by the provider; it's never written). Every concrete derived class needs a record type, and each record type maps to one class. A concrete root without one holds the records of every other record type (and of none); an abstract root returns only its derived types' record types (`IN (...)`). Derived classes map to the root's object, and their properties to fields of that object. `OfType<T>()`, `e is T`, casts to read a derived property (`((EnterpriseAccount)a).Tier`), includes, child collections, search and saves work as for other entities; inserts set `RecordTypeId`. Filters on a derived property through a cast also check the record type. `FromSoql` over a hierarchy must select `RecordType.DeveloperName` and every type's fields. As a polymorphic lookup's parent, the root is loaded as the root class (TYPEOF can't read the record type), and derived classes can't be parents. The scaffolder generates a class per active record type with `--record-types`.
- Salesforce **Time** fields map to `TimeOnly` or `TimeSpan` (a time of day).
- Make a property nullable if the Salesforce field can be blank; a null in a non-nullable property throws a descriptive error.
- Compound fields such as addresses map to complex types whose members are the component fields:

  ```csharp
  public record Address { public string? Street { get; set; } public string? City { get; set; } public string? PostalCode { get; set; } }

  modelBuilder.Entity<Account>().ComplexProperty(a => a.BillingAddress).HasSalesforceFieldPrefix("Billing"); // BillingStreet, BillingCity, ...
  ```

  Members can be filtered, ordered, projected and saved like other properties (`Where(a => a.BillingAddress.City == "Paris")`). Use `HasSalesforceFieldName` on a member for other names. Complex properties must be required; collections of complex types aren't supported.
- Geolocation fields map to `SalesforceGeolocation` (`Latitude`, `Longitude`). A property maps to the custom field named after it (`Location` → `Location__Latitude__s`, `Location__Longitude__s`); name another with `ComplexProperty(s => s.Depot).HasSalesforceGeolocation("Depot_Location__c")`. `EF.Functions.Distance` queries distances from a geolocation, or an address, to a point:

  ```csharp
  public SalesforceGeolocation Location { get; set; } = new();

  var nearby = await context.Stores
      .Where(s => EF.Functions.Distance(s.Location, lat, lon, SalesforceDistanceUnit.Kilometers) < 20)   // SOQL allows < and >
      .OrderBy(s => EF.Functions.Distance(s.Location, lat, lon, SalesforceDistanceUnit.Kilometers))
      .Select(s => new { s.Name, Km = EF.Functions.Distance(s.Location, lat, lon, SalesforceDistanceUnit.Kilometers) })
      .ToListAsync();
  ```

  The scaffolder generates custom geolocations as `SalesforceGeolocation` properties (unless addresses are flattened).
- Models are validated when they're built. Many-to-many navigations, inheritance other than record types, owned/complex types, shadow properties (other than foreign keys), duplicate field mappings and unsupported property types fail immediately, with a message describing the fix.

### 4. Relationships

Lookup and master-detail relationships map to ordinary EF Core navigations:

```csharp
public class Contact
{
    public string Id { get; set; } = null!;
    public string? LastName { get; set; }
    public string? AccountId { get; set; }   // the lookup field
    public Account? Account { get; set; }
}

public class Account
{
    public string Id { get; set; } = null!;
    public string? Name { get; set; }
    public List<Contact> Contacts { get; set; } = [];
}
```

- A relationship must use a single string foreign key referencing the parent's `Id`.
- **Parent relationship names** are inferred from the foreign key field: `AccountId` → `Account`, `Parent__c` → `Parent__r`.
- **Child relationship names** default to the collection navigation's name (`Contacts`). Custom objects usually need an explicit name: `b.Navigation(p => p.Line_Items).HasSalesforceRelationshipName("Line_Items__r")`. The same method overrides a parent relationship name.
- Many-to-many relationships aren't supported: map the junction object as its own entity.

| LINQ | SOQL |
| --- | --- |
| `c.Account.Name` in `Where`, `OrderBy` or `Select` | `Account.Name` (up to Salesforce's five levels: `Account.Owner.Name`) |
| `Include(c => c.Account)`, `ThenInclude(...)` | parent fields in the same query |
| `Include(a => a.Contacts)`, including filtered includes (`Where`, `OrderBy`, `Take`) | a child subquery: `(SELECT ... FROM Contacts WHERE ...)` |
| `Where(a => a.Contacts.Any(c => ...))`, `!Any()`, `a.Contacts.All(c => ...)` | semi-join / anti-join: `Id IN (SELECT AccountId FROM Contact WHERE ...)`; `All` is `Id NOT IN (SELECT ... WHERE NOT ...)` |
| `Where(a => context.Contacts.Select(c => c.AccountId).Contains(a.Id))`, `!...Contains(...)` | `Id IN (SELECT AccountId FROM Contact)` / `NOT IN`: an Id or lookup field (the key or a foreign key in the model) of each object, pointing to the same object; the inner query on another object, filtered (its order and `Distinct` are dropped), not paged. Where both fields can be null, exclude the inner query's nulls (`.Where(o => o.AccountId != null)`): LINQ matches a null to a null, SOQL doesn't |

As Salesforce requires, a filter has at most two subqueries (`Any`, `All`, `Contains` over a query), each a condition of its own joined to the rest with `&&` (not under `||` or a negated `!(... && ...)`), not paged, and they aren't nested (no `Any()` in the condition of another `Any()` over a query); the provider refuses the others, saying why.

Child subqueries are only supported on the queried object itself, not on joined parents. Large child result sets are paged automatically.

**Polymorphic lookups** are fields that can point at records of several objects, such as `Task.WhatId` (an Account, an Opportunity, a Case...) or `Task.WhoId` (a Contact or a Lead). They map to one property whose type can only hold the allowed parents, next to the field's Id:

```csharp
[SalesforcePolymorphic(typeof(Account), typeof(Opportunity))]
#if NET11_0_OR_GREATER
[System.Runtime.CompilerServices.Union]   // C# 15: a union, with exhaustive switches
#endif
public readonly struct TaskWhat
{
    public object? Value { get; }
    public TaskWhat(Account value) => Value = value;
    public TaskWhat(Opportunity value) => Value = value;
    public static implicit operator TaskWhat(Account value) => new(value);
    public static implicit operator TaskWhat(Opportunity value) => new(value);
}

public class SalesforceTask
{
    public string Id { get; set; } = null!;
    public string? WhatId { get; set; }      // the field
    public TaskWhat What { get; set; }       // the parent record, when included
}
```

The provider's package includes a source generator that writes these members: declare the struct `partial` and leave it empty, and `Value`, the constructors, the conversions and (on .NET 11) `[Union]` are generated, skipping any you write yourself:

```csharp
[SalesforcePolymorphic(typeof(Account), typeof(Opportunity))]
public readonly partial struct TaskWhat;
```

Record structs work the same way. A struct that isn't `partial` is used as written, and must declare a public `Value` property and public constructors itself. The generator reports these errors:

- `SFEF001`: a non-partial struct is missing `Value` or a constructor.
- `SFEF002`: a type isn't an entity class (static, abstract and framework types such as `object` aren't), or is listed twice.
- `SFEF003`: the struct is generic, or nested in a generic type.
- `SFEF004`: the attribute lists no types.
- `SFEF005`: the struct declares a `Value` the generated constructors can't assign.

`[Union]` is added on .NET 11 when the language version has unions and the struct has no other one-argument constructors. The scaffolder generates these structs in full from the org's metadata. On .NET 11, a C# 15 `union TaskWhat(Account, Opportunity);` declaration works as well.

- **Assigning:** `task.What = opportunity` compiles only for the allowed types (`task.What = user` doesn't). Saving sets `WhatId`, and inserts a new opportunity in the same request. `task.What = default` clears the field.
- **Reading:** `Include(t => t.What)` selects `TYPEOF What WHEN Account THEN ... WHEN Opportunity THEN ... END` and fills `What` with the parent of its actual type. Without `Include`, `What` is empty, and `WhatId` still has the Id, also for parents of objects the model doesn't map.
- **Switching:** on .NET 11, `task.What switch { Account a => ..., Opportunity o => ..., null => ... }` needs no `_` branch, and a missing case is a compiler warning. Earlier versions switch on `task.What.Value`.
- **Filtering:** `t.What.Value is Opportunity` becomes `What.Type = 'Opportunity'`, and `((Account)t.What.Value).Name == "Acme"` (or `as Account`) becomes `What.Type = 'Account' AND What.Name = 'Acme'`. SOQL only allows filtering a polymorphic relationship by `Id` and `Name`, and doesn't allow ordering by it.
- **Projecting:** `Select(t => new { t.Subject, Account = (t.What.Value as Account).Name, ((Opportunity)t.What.Value).Amount })` selects `TYPEOF What WHEN Account THEN Name WHEN Opportunity THEN Amount END`, without loading the parents. A field of another type than the parent's reads as null (a non-nullable member's default, `false` for `IsWon`). SOQL can't group by these fields, which fails with an explanation.
- **From the parent's side:** a collection such as `Account.Tasks` is configured from the parent with `modelBuilder.Entity<Account>().HasMany(a => a.Tasks).WithOne().HasForeignKey(t => t.WhatId)`.

The property is paired with the string property of its name plus `Id` (`What` and `WhatId`); to pair it with another, name it with `[ForeignKey]` on either side: `[ForeignKey(nameof(RegardingRecordId))] public TaskWhat Regarding { get; set; }`. The scaffolder does this when the plain name is taken. The relationship in SOQL is inferred from the field (`Regarding__c` is read as `Regarding__r`), not from the property; for another name, configure it on the foreign key: `b.Property(e => e.RegardingRecordId).HasSalesforceRelationshipName("Related_Record__r")` (scaffolded when the org's name differs). Earlier versions of the scaffolder skipped such lookups ("configure the lookup by hand"); regenerating now adds them, so remove a hand-written copy from your partial class if you added one. `ThenInclude` after a polymorphic lookup isn't supported, since `TYPEOF` only selects the parent's own fields.

Saving a parent and its new children in one `SaveChanges` works: the children reference the parent's insert within the same composite request.

**Deleting a parent with its children:** Salesforce deletes some children together with their parent, such as an Account's contacts and opportunities, master-detail children, and activities. It then fails the child's own delete in the same transaction (`ENTITY_IS_DELETED`). Configure such relationships with `OnDelete(DeleteBehavior.Cascade)` (the scaffolder does this from the org's metadata). The provider then sends only the parent's delete and marks the children deleted with it, in one atomic request. For other relationships it can't know whether Salesforce cascades, so children are deleted in an earlier request than their parents.

### 5. Samples

`samples/Sussman.EntityFrameworkCore.Salesforce.Sample` is a runnable console app over Account, Contact and Opportunity: configuration from user secrets, the org check, includes, aggregates and filtering through relationships. With `--write` it also creates, updates and bulk-deletes its own records (use a sandbox). `samples/Sussman.Salesforce.Client.Sample` uses the REST client on its own. `samples/Sussman.EntityFrameworkCore.Salesforce.Events.Sample` is a hosted app that prints Account changes (Change Data Capture, optionally through a managed subscription) and receives and publishes a Platform Event; `--setup` enables Change Data Capture and deploys the event. `samples/Sussman.EntityFrameworkCore.Salesforce.WebApi.Sample` is a small ASP.NET Core API over Accounts and their Contacts: paging and search, an account with its contacts in one query, creates, updates checked for concurrency (409 on a conflicting change), deletes, a health check, the org check at startup, and Salesforce's failures as HTTP problems (409, 422 for a rejected record, 503 when the API allocation is used up). `samples/Sussman.Aspire.Salesforce.AppHost.Sample` runs it from a .NET Aspire AppHost, with the org as a resource.

## Querying

Supported LINQ, translated to SOQL:

| LINQ | SOQL |
| --- | --- |
| `Where` with `==`, `!=`, `<`, `<=`, `>`, `>=`, `&&`, `\|\|`, `!`, bool members, null checks | `WHERE` |
| `StartsWith`, `EndsWith`, `Contains` on strings (also with `StringComparison.*IgnoreCase`; `Equals` too) | `LIKE` (wildcards in values are escaped); SOQL ignores case, so a case-sensitive comparison is refused |
| `EF.Functions.Like(a.Name, "Ac%")` | `LIKE 'Ac%'`: the pattern as written (`%`, `_`, escaped with `\`) |
| `DateTime.Now`, `UtcNow`, `Today`, `DateTimeOffset.Now`/`UtcNow` | a value, evaluated each time the query runs |
| Conditions compared (`c.DoNotCall == (c.NumberOfReports > 5)`, `(bool?)a.Name.EndsWith("x") == true`), conditionals (`a.Score > 5 ? a.IsActive : a.IsPartner`, `(a.Site == null ? a.Name : a.Site) == "x"`) | `(A AND B) OR (NOT A AND NOT B)`; `(C AND X) OR (NOT C AND Y)`, the comparison or call in each branch; constant parts fold away. Not over a parent's checkbox, which is null without a parent, nor where a subquery (`Any()`) would end up inside OR |
| `a.GetType() == typeof(Account)` (no derived types), `a.Equals(account)` / `a == account` with a variable, `a.Name == a.Name` | known up front (always true / false); `Id = :account.Id` (by key, as EF Core compares entities); always true (null equals null) |
| `string.Compare(a.Name, "B") < 0`, `a.Name.CompareTo("B")`; `(a.Industry ?? "None") == "None"` | `Name < 'B'`; `(Industry = 'None' OR Industry = null)` (compared with a constant) |
| `list.Contains(e.Field)` | `IN (...)`; long lists are split into several queries (see below) |
| `e.Interests.Contains("Golf")`, `e.Interests.HasFlag(Interest.Golf)` on multi-select picklists | `INCLUDES ('Golf')`; negated: `EXCLUDES` |
| `values.Any(v => e.Interests.Contains(v))`, `e.Interests.Contains("Golf") \|\| e.Interests.Contains("Chess")` | `INCLUDES ('Golf', 'Chess')` (any of them); negated (or `!Contains(a) && !Contains(b)`): `EXCLUDES ('Golf', 'Chess')` |
| `OrderBy` / `ThenBy` (and descending) | `ORDER BY`; by a constant or a variable (`OrderBy(a => 3)`), nothing: the rows stay unordered (`Last`/`ElementAt` need another order), and a `ThenBy` after it orders |
| `Take` / `Skip` | `LIMIT` / `OFFSET` |
| `Select` of members / anonymous types | only the fields used are selected; `Where`/`OrderBy` can follow the `Select` |
| `First`, `FirstOrDefault`, `Single`, `SingleOrDefault`, `Find` | `LIMIT 1` / `LIMIT 2` |
| `ElementAt(n)`, `Last` after `OrderBy` | `LIMIT 1 OFFSET n`; `Last` reverses the ordering (nulls stay where they were) |
| `Accounts.Where(...).SelectMany(a => a.Contacts)` | the children whose parent matches: `FROM Contact WHERE AccountId IN (SELECT Id FROM Account WHERE ...)` (only the children: reach the parent through the child's navigation) |
| `Count`, `LongCount`, `Any` | `SELECT COUNT()` |
| `All(a => condition)` | `!Any(a => !condition)`: `SELECT COUNT() ... WHERE NOT (condition)`, with C#'s null semantics as in filters |
| `Select(a => a.Name).Contains(name)` | `SELECT COUNT() ... WHERE Name = ...` (a value, not an entity) |
| `Select(...).Distinct()` | `GROUP BY` on the selected fields (entities are already distinct); `.Count()` counts the distinct values |
| `GroupBy(...).Count()` | the number of groups (`GROUP BY` without returning rows to the client) |
| `EF.Functions.ConvertCurrency(o.Amount)` in `Select` | `convertCurrency(Amount)`: the value in the user's currency (multi-currency orgs) |
| `EF.Functions.ToLabel(a.Industry)` in `Select` or `Where` | `toLabel(Industry)`: a picklist's label in the user's language (also a parent's field); not in `OrderBy` |
| `EF.Functions.Format(a.AnnualRevenue)` in `Select` | `FORMAT(AnnualRevenue)`: the value formatted for the user's locale, as text (`$1,234,568`, `12/13/2026, 6:51 PM`) |
| `o.Amount > EF.Functions.Currency("USD", 5000)` | `Amount > USD5000`: compared after converting to each record's currency (multi-currency orgs) |
| `Sum`, `Min`, `Max`, `Average` | `SELECT SUM(Amount) ...` |
| `GroupBy(...).Select(g => new { g.Key, Count = g.Count(), Total = g.Sum(...) })` | `GROUP BY`; a `Where`/`OrderBy` of the groups, before or after the `Select` (`.Where(g => g.Count() > 1)`, `.OrderBy(g => g.Key)`), becomes `HAVING` / `ORDER BY COUNT(Id)` |
| `GroupBy(a => EF.Functions.Rollup(new { a.Industry, a.Type }))`, `EF.Functions.Cube(...)` | `GROUP BY ROLLUP(Industry, Type)` / `CUBE(...)`: the groups plus subtotal rows (up to 3 fields), in which the rolled-up fields are null (a non-nullable key, e.g. `a.CreatedDate.Year`, reads as its default there: write `(int?)a.CreatedDate.Year` to see the null); `EF.Functions.Grouping(g.Key.Industry)` in the `Select` (`GROUPING(Industry)`) is true in the rows that subtotal over it, telling them from a group whose value is null |
| `.Year`, `.Month`, `.Day`, `.DayOfYear`, `.Hour`, `.Date` of date fields | `CALENDAR_YEAR(CreatedDate)`, ..., `DAY_ONLY(CreatedDate)` (UTC) |
| `EF.Functions.ConvertTimezone(o.CreatedDate).Hour` (any date part) | `HOUR_IN_DAY(convertTimezone(CreatedDate))`: in the user's time zone |
| `EF.Functions.DateLiteral("LAST_N_DAYS:30")` | the date literal; wrap in `DateOnly.FromDateTime(...)` for `DateOnly` properties |
| `query.IncludeDeleted()` | executes through `queryAll` (deleted and archived records) |

Results larger than one batch are paged automatically via `nextRecordsUrl`. Queries are tracked by default (identity resolution included); use `AsNoTracking()` for read-only queries.

Related data can also be loaded later: explicitly (`await context.Entry(account).Collection(a => a.Contacts).LoadAsync()`, or `.Query()` to filter or count it) or lazily with `UseLazyLoadingProxies()` (Microsoft.EntityFrameworkCore.Proxies) and `virtual` navigations. Each load is a query.

For faster startup, generate a compiled model with `dotnet ef dbcontext optimize` (the startup project needs Microsoft.EntityFrameworkCore.Design, and the configuration the context needs to be created; nothing connects to Salesforce). The provider's features work with it, and with models generated with `--nativeaot`; publishing an app with native AOT hasn't been tested.

Anything else (`Distinct` after `Take`, arbitrary joins, returning whole groups, filtering after `Take`, methods without a SOQL equivalent) fails with EF Core's standard "could not be translated" exception. Add `AsEnumerable()` to evaluate the rest on the client.

Note that SOQL string comparisons are case-insensitive, unlike C#.

Children can be projected too, shaped as needed, in one query: `context.Accounts.Select(a => new { a.Name, Contacts = a.Contacts.Where(c => c.Email != null).OrderBy(c => c.LastName).Take(5).Select(c => new { c.LastName, c.Email }).ToList() })` sends `SELECT Name, (SELECT Email, LastName FROM Contacts WHERE (Email != null) ORDER BY LastName ASC LIMIT 5) FROM Account` (`ToList`, `ToArray` or `AsEnumerable`; the children may read their own parents' fields).

Aggregates over child relationships work in projections, e.g. `a.Contacts.Count()` or `a.Opportunities.Where(o => o.IsWon).Sum(o => o.Amount)`. SOQL can't aggregate inside a child subquery, so the subquery selects one value per child (`(SELECT Amount FROM Opportunities WHERE IsWon = TRUE)`) and the aggregate is computed as rows are read. That fetches every matching child, so for large totals prefer a grouped query on the child object: `context.Opportunities.GroupBy(o => o.AccountId).Select(g => new { g.Key, Total = g.Sum(o => o.Amount) })`.

### Analyzer: untranslatable LINQ

The provider's package includes an analyzer. It flags LINQ that SOQL can't express where it's written, rather than when the query runs:

| ID | Flags | E.g. |
|----|-------|------|
| SFEF101 | Operators SOQL has nothing for: set operations, `Reverse`, `SkipWhile`/`TakeWhile`, `TakeLast`/`SkipLast`, `Append`/`Prepend`, `Zip`, `Aggregate`, `Count`/`Any`/`All` after `Skip`/`Take`, `Contains` on a query other than a top-level one of a field's values or, in a top-level query's filter, one of another object's own field tested for a field of the row, `Cast`, `RightJoin`, `GroupBy` returning groups | `context.Accounts.Union(...)` |
| SFEF102 | Filters SOQL can't express | two fields compared (also with `Equals`), arithmetic or concatenation, `Length`, `Trim()`/`Substring()`..., `ToLower()`, `Math`, `??` over fields (`?:` only where a branch is one of these) |
| SFEF103 | `Last` without an order (or after `Skip`/`Take`), `ElementAt` without an order (ordering by a constant isn't one) | `context.Contacts.Last()` |

```csharp
context.Accounts.Where(a => a.Name == a.Site)      // SFEF102: SOQL compares a field with a value, not with another field
```

- **What's checked:** queries on a context's `DbSet` (or `Set<T>()`), written on it or held in locals:
  - `var q = context.Accounts.Where(...); q.Last();`, chains of locals, and updates such as `if (...) q = q.Where(...);` are followed.
  - A local is followed only when every write to it is known: one assignment of a query (in its declaration or later), plus updates of itself. A local that may hold something else (assigned twice, passed by `ref`/`out`, aliased by a ref local, `??=`, a `foreach` or pattern variable) isn't checked.
  - `Last`/`ElementAt` on a local an update may order (`if (...) q = q.OrderBy(...)`) aren't flagged.
  - Queries passed through helper methods (`Active(context.Accounts).Last()`) aren't followed.
- **Code fix:** *Evaluate on the client (AsEnumerable())* inserts `.AsEnumerable()` before the operator, and the query up to there still runs in Salesforce. It's offered for `Union`, `UnionBy`, `Concat`, `SkipWhile`, `TakeWhile`, `Append`, `Prepend`, `Zip` and `Aggregate` (SFEF101). It's also offered for filters whose message suggests filtering on the client (SFEF102): arithmetic, two fields compared, `Length`, `Trim()`/`Substring()`... Case conversions and `??` get a rewrite in their message instead. The fix is offered only where the code keeps compiling and meaning the same:
  - The operator must then bind to LINQ to objects, and nothing after it may be a query again (`AsQueryable()`).
  - The expression must keep its type, so not `var q = ...Where(...)`, nor an async operator such as `ToListAsync()` after it.
  - It must not be inside another query's lambda.
  - Every lambda that moves to the client (the filter, and operators after it that would have been translated) must meet these conditions. The fix doesn't check the lambdas of the SFEF101 operator itself, since SOQL has no meaning for them.
    - It reads no navigation or complex property. Those aren't loaded on the client.
    - It calls no member of a nullable field. `a.Site.Trim()` throws where SOQL reads null.
    - It compares or passes on none of the record's text: `==`, `Equals`, `StartsWith`, `ids.Contains(a.Id)`... SOQL compares text case-insensitively, .NET case-sensitively. So the fix isn't offered for, e.g., `a.Name == a.Site`.
- **Code fix:** *Order the other way instead of Reverse()* rewrites `Reverse()` right after an ordering as the ordering reversed: `OrderBy(a => a.Name).ThenByDescending(a => a.Site).Reverse()` becomes `OrderByDescending(a => a.Name).ThenBy(a => a.Site)`, the same rows in the same order (SOQL sorts nulls first ascending and last descending). It's offered only when `Reverse()` directly follows `OrderBy`/`ThenBy` (not after `Take`, `Where` or `Select`) and the code keeps its type (not `var q = ...Reverse()`, which would become an `IOrderedQueryable`).
- **Which contexts:** in a project that references no other EF Core provider, every context. A provider is any assembly with a `Use*` extension of `DbContextOptionsBuilder`. Otherwise, only contexts configured with `UseSalesforce` in the project:
  - In their `OnConfiguring`: reported as you type.
  - Where they're registered (`AddDbContext<T>(o => o.UseSalesforce(...))` and the like): reported on builds.
- **Turning it off:** the warnings are ordinary ones: suppress them with `<NoWarn>` or `.editorconfig` where a query is meant to fail.

### Long queries

Queries are sent in the request URL, which Salesforce limits to about 16,000 characters. When a long `Contains()` list would exceed that, the query is split into several queries whose results are concatenated (or, for `Count`, summed). This is only done when it's equivalent: the query must not use `OrderBy`, `Take`/`Skip` or aggregates, and the `Contains()` must be combined with other filters using `&&`. Otherwise the query fails with an explanation instead of sending a request Salesforce would reject.

When the field list itself is too long (objects with hundreds of fields, such as `User` with its parents' fields), the query is split by fields instead. The first query keeps the filter, ordering, paging, subqueries and as many fields as fit. For each page of its results, further queries read the remaining fields of those records by Id, and the results are merged. That costs one or two extra requests per page; select fewer fields to avoid it. If a record is deleted or hidden between the parts, the query fails rather than returning nulls. A field-split query with a long `Contains()` list isn't split further.

### Query plans

On a large object, a filter that isn't selective scans the object, which can be slow or time out. To see how Salesforce would run a query, explain it without running it:

```csharp
var plan = await context.Database.ExplainAsync(context.Contacts.Where(c => c.Email == email));
if (!plan.IsSelective) logger.LogWarning("Unindexed filter: {Plan}", plan);
```

- **What you get:** the plans, cheapest first. The first is the one Salesforce would use.
- **For each plan:**
  - its leading operation (`Index`, `TableScan`, ...) and the fields it uses
  - its relative cost (1 or more means non-selective)
  - the estimated rows
  - notes on filters Salesforce couldn't use
- **What's explained:** the query's SOQL, with the parameters' values in it. Bulk API queries are explained without starting a job. A query split into several statements returns its least selective plan. Queries of deleted records (`IncludeDeleted()`) have no plan.
- **Without EF:** `ISalesforceClient.ExplainSoqlAsync(soql)` explains SOQL text.

### User mode

`WithUserMode()` adds `WITH USER_MODE`: Salesforce explicitly checks the running user's object and field permissions and sharing for the query, and fails it (listing every inaccessible field) if it reads something the user can't access. REST API queries already run with the API user's access; user mode makes the check explicit and strict, as in Apex. The running user is the one the access token belongs to (the connected app's run-as user with client credentials). Recent API versions reject the older `WITH SECURITY_ENFORCED`. On `FromSoql`, it's added to the text unless the text has another `WITH` clause, in which case the query fails rather than dropping user mode.

```csharp
var visible = await context.Accounts.WithUserMode().Where(a => a.Industry == "Energy").ToListAsync();
```

### Async and sync

Prefer the async APIs (`ToListAsync`, `SaveChangesAsync`). Synchronous calls (`ToList`, `SaveChanges`, `ExecuteUpdate`) use synchronous HTTP (`HttpClient.Send`) through the same authentication, retry and limit-tracking handlers, so they don't block on async work and can't deadlock under a synchronization context. Fetching a new access token (about once an hour) is the exception: it runs on the thread pool. This applies to the client `AddSalesforceClient()` or a `SalesforceConfig` creates. A `SalesforceClient` you construct over your own `HttpClient` uses it only with `SupportsSynchronousIO = true`, which requires every handler in that `HttpClient` to override `Send` (a handler that only overrides `SendAsync` would be skipped). A custom `ISalesforceClient` gets synchronous I/O by implementing `ISalesforceSyncClient`. Otherwise, synchronous calls run the async methods on the thread pool.

### Binary fields

Binary (base64) fields such as `ContentVersion.VersionData` or `Attachment.Body` map to `byte[]`. Queries return them as a link to the content, so the provider downloads each non-null value: one extra request per record, so select them only when needed (e.g. project the other fields for lists). Inserts and updates send the content as base64 in the composite request, which limits it to what a JSON request can carry (Salesforce documents about 37 MB for `ContentVersion`). SOQL can't filter or sort by binary fields.

For large files, stream the content instead of loading it into memory:

```csharp
// Upload: a multipart insert (up to 2 GB), sent right away; the entity is then tracked with its new Id.
await using var file = File.OpenRead("q3-report.pdf");
var version = new ContentVersion { Title = "Q3 report", PathOnClient = "q3-report.pdf" };
await context.ContentVersions.AddWithBinaryAsync(version, v => v.VersionData, file, "q3-report.pdf");

// Download: query the other fields without the binary property, then open the content as a stream.
await using var content = await context.ContentVersions.OpenBinaryAsync(version.Id, v => v.VersionData);
await content.CopyToAsync(destination);
```

`AddWithBinaryAsync` creates the record immediately, not in `SaveChanges`; the binary property stays null, and store-generated fields (such as `ContentDocumentId`) aren't read back, so query them if needed. A streamed upload is sent once: it isn't retried, even after an expired session (the next request gets a new token). The stream stays open (it's the caller's), the entity must be new and untracked, and parents must already be saved. Uploads use `Resilience.UploadTimeout` (1 hour) instead of the per-request timeouts.

`UpdateBinaryAsync` replaces an existing record's content the same way, e.g. `await context.Attachments.UpdateBinaryAsync(id, a => a.Body, file, "q3.pdf")`; if the record is tracked, its store-generated values (a `LastModifiedDate` concurrency token) are read back. A ContentVersion's content can't be replaced (Salesforce refuses it): add a new ContentVersion with its `ContentDocumentId` instead.

To send `byte[]` content set in `SaveChanges` as files too (a third smaller than base64, and not limited to what fits in a JSON request), turn on multipart uploads: content of at least that many bytes goes in a request of its own, where the save would have sent it (before the children that reference it, after its parents), and so does new content of a saved record:

```csharp
options.UseSalesforce(config, o => o.UseMultipartUploadsForBinaryContent(minimumBytes: 1024 * 1024));
```

Such a save isn't atomic as a whole, since each file is a request of its own. Records with more than one binary property set, upserts, replaced records and concurrency-checked updates stay in composite requests.

### Files on records

Share a file with a record (it shows in the record's Files), then list, open or delete a record's files:

```csharp
await using (var pdf = File.OpenRead("contract.pdf"))
    await context.AddFileAsync(account, "contract.pdf", pdf);          // a ContentVersion, linked to the account

foreach (var file in await context.GetFilesAsync(account))           // Title, FileExtension, ContentSize, CreatedDate
{
    await using var content = await context.OpenFileAsync(file);     // streamed, not loaded into memory
    // ...
}
```

- **Uploading:** files go as multipart requests (up to 2 GB). The entity must be saved first, since it needs its Salesforce Id.
- **Deleting:** `DeleteFileAsync(file)` deletes the file, with its versions and links.
- **Without EF:** the same calls exist on the client (`client.AddFileAsync(recordId, ...)`).
- **Testing:** an in-memory org links uploaded files to their records as Salesforce does.

### Search (SOSL)

`Search` runs a SOSL search over the object's records, and the LINQ operators composed onto it go into its `RETURNING` clause:

```csharp
var found = await context.Accounts
    .Search("acme*", SalesforceSearchScope.NameFields)   // FIND {acme*} IN NAME FIELDS
    .Where(a => a.Industry == "Energy")
    .OrderBy(a => a.Name)
    .Take(20)
    .ToListAsync();
// FIND {acme*} IN NAME FIELDS RETURNING Account(Id, Industry, Name WHERE (Industry = 'Energy') ORDER BY Name ASC LIMIT 20)
```

The terms are a SOSL search expression (`*` and `?` wildcards, `"phrases"`, `AND`, `OR`, `AND NOT`), sent as a query parameter. To search for user input as plain text, pass `SalesforceSearch.Escape(input)`, which escapes the reserved characters. Braces are always escaped, so terms can't end the `FIND` clause. `Where`, `OrderBy`, `Skip`, `Take`, `Select`, parent fields and `First` work; counting, grouping, child relationships (`Include` of a collection), polymorphic parents and filters on child records fail with an explanation, as do `WithUserMode()` and `IncludeDeleted()`. A search returns at most 2,000 records, and Salesforce's search index updates shortly after a change, so a record just saved may not be found yet.

`EF.Functions.Highlight` reads a field as HTML with the terms marked (SOSL's `WITH HIGHLIGHT`): `Select(a => new { a.Id, Name = EF.Functions.Highlight(a.Name) })` gives `"<mark>Acme</mark> R&amp;D"`, ready to render. The text is HTML-encoded as Salesforce returns it, and values without a highlight are encoded alike. Salesforce highlights name fields. Filter and order by the field itself, not the highlight.

To search several objects with one request, pass their searches (same terms and scope, different objects) to `SearchAsync`:

```csharp
var results = await context.SearchAsync(
    context.Accounts.Search("acme*").OrderBy(a => a.Name).Take(10),
    context.Contacts.Search("acme*").Where(c => c.Email != null));
// FIND {acme*} IN ALL FIELDS RETURNING Account(... ORDER BY Name ASC LIMIT 10), Contact(... WHERE ...)

var accounts = results.Of<Account>();   // or results[0]
var contacts = results.Of<Contact>();
```

Each query's results are materialized and tracked as if it had run on its own.

### Suggestions (type-ahead)

For an autocomplete, ask Salesforce for the records whose name matches what the user is typing. Its own type-ahead (`search/suggestions`) does the matching, and the records come back as entities, most relevant first:

```csharp
var accounts = await context.Accounts.SuggestAsync("acm", limit: 10);   // at least 3 characters
```

- **Freshness:** unlike `Search()`, recently created records are suggested at once.
- **Without EF:** `ISalesforceClient.SuggestAsync(object, text)` returns the Ids and names.

### Picklist values

Read a picklist's values from the org, for a dropdown or for validation. They come with the labels users see (in the API user's language), the default, and the dependencies:

```csharp
var industries = await context.Accounts.GetPicklistAsync(a => a.Industry);
foreach (var value in industries.Values)
    Console.WriteLine($"{value.Value}: {value.Label}");

// A dependent picklist: the values its controlling field's value allows.
var picklists = await context.Accounts.GetPicklistsAsync();          // every picklist of the object, in one request
var texasAndCo = picklists["BillingStateCode"].ValuesFor("US");
```

- **Record type:** the values are the entity type's record type's (`HasSalesforceRecordType`), or pass a `recordTypeId`. Otherwise they're the master record type's.
- **Source:** values are read through the UI API (`GetPicklistValuesAsync` on the client) on each call, unless the context caches them.
- **Caching:** for forms that read them on every request, keep them in memory for a while (off by default):

  ```csharp
  services.AddDbContext<CrmContext>(o => o.UseSalesforce(s => s.CachePicklists(TimeSpan.FromMinutes(10))));
  ```

  - **Keys:** the cache is the connection's (`SalesforcePicklistCache`, one per connection, so tenants never share entries), by org and API version, user, object and record type.
  - **Users:** the user is the client's `ISalesforceUserContext` (its own token, else its username), read once per call, or the configured user without one. A client passed to `UseSalesforce(client)` whose `HttpClient` authenticates per user some other way (its own handler) must not cache, or must have a cache per user (`SalesforceClient.PicklistCache`). A client built by hand with neither a user context nor a cache set reads each time.
  - **Lifetime:** values older than the lifetime are read again. Concurrent reads of the same values make one request, and failed reads aren't kept. Expired entries are swept at most once a minute. Past 10,000 entries, values are read without being kept until some expire.
  - **Clearing:** after an admin edits a picklist, call `Clear()` on the connection's `SalesforcePicklistCache` (`GetRequiredService`, or `GetRequiredKeyedService(key)` for a keyed connection), or wait for the lifetime.
  - **Record types:** the Id of an entity type's record type (`HasSalesforceRecordType`) is still looked up once per context.
  - **Without EF:** `client.GetPicklistValuesAsync(object, recordTypeId, maxAge)`.
- **Read-only results:** `GetPicklistValuesAsync` returns read-only values (a frozen dictionary, read-only lists), cached or not, so they can be shared. Code that cast them to `Dictionary<,>` or `List<>` to change them must copy them instead. This is a breaking change in 0.1.0-preview.2.
- **Testing:** with an in-memory org, set them with `org.SetPicklist(...)`.

### Recently viewed records and record counts

```csharp
var recent = await context.Accounts.RecentlyViewedAsync(10);           // the API user's, last viewed first (tracked)
var counts = await client.GetRecordCountsAsync(["Account", "Contact"]); // approximate counts, by object
```

- **Recently viewed:** the records come from Salesforce's `RecentlyViewed` (the user's recent items). A record counts as viewed when a user opens it, or when a query marks it (`FOR VIEW` in `FromSoql`). The client's `GetRecentlyViewedAsync(objectName?)` returns the items themselves (Id, name, object, when).
- **Record counts:** they come from `limits/recordCount`. Salesforce refreshes them periodically, so use them for storage and limits planning, not logic.
- **Testing:** an in-memory org lists records that have a `LastViewedDate`, and counts its records.

### Event Monitoring log files

Event Monitoring writes a CSV file of each event type's events (logins, API calls, report exports, ...) per day, or per hour. `GetEventLogFilesAsync` lists them (the `EventLogFile` object), and `ReadEventLogFileAsync` reads one's events as it downloads:

```csharp
var logins = await client.GetEventLogFilesAsync("Login", from: DateTimeOffset.UtcNow.AddDays(-7), interval: "Daily");   // latest first
foreach (var file in logins)
{
    await foreach (var row in client.ReadEventLogFileAsync(file))   // streamed: one row per event
        Console.WriteLine($"{row.Timestamp:u} {row.UserId} {row["LOGIN_STATUS"]} {row["SOURCE_IP"]}");
}
```

- **Rows:** each row reads as an `IReadOnlyDictionary<string, string>` of the file's columns (each event type has its own; `file.EventType`'s are documented in Salesforce's EventLogFile reference). `EventType`, `UserId` and `Timestamp` read the common ones. Empty values are empty strings.
- **Licensing:** most event types need the Event Monitoring add-on (Salesforce Shield). Every org, Developer Edition included, gets a few (e.g. `Login`, `Logout`, `ApiTotalUsage`) as daily logs, kept for a day. The API user needs the View Event Log Files permission. Without access, listing fails with `INVALID_TYPE`, and the exception's message says what to check.
- **When logs appear:** Salesforce writes a day's log in the hours after it ends (UTC), and only for event types that had events. A new org, or one with no activity, lists none.
- **Testing:** an in-memory org lists the `EventLogFile` records you add (with the CSV base64-encoded in `LogFile`), and reads them.

### Several queries in one request

`QueryBatchAsync` runs several queries with one Composite API request (one per 5 queries, Salesforce's limit for queries in a Composite request) instead of one request each, e.g. for a page that loads several unrelated sets:

```csharp
var results = await context.QueryBatchAsync(
    context.Accounts.Where(a => a.Id == id),
    context.Opportunities.Where(o => o.AccountId == id && !o.IsClosed),
    context.Cases.Where(c => c.AccountId == id).OrderByDescending(c => c.CreatedDate).Take(5));

var account = results.Of<Account>().Single();
var openCases = results.Of<Case>();   // or results[2]
```

Each query is materialized (and tracked) as if it had run on its own; results longer than a page fetch the rest as usual. Nothing is sent until every query is translated, and a query that Salesforce rejects fails the batch with its `SalesforceApiException`. The queries must come from the context the batch runs on; `WithBulkApi()` queries can't be batched. A replaced `ISalesforceQueryExecutor` runs the batch through its `ExecuteBatchAsync` (by default, one query at a time).

## Raw SOQL

For queries LINQ can't express, write SOQL and get tracked entities back:

```csharp
var accounts = await context.Accounts
    .FromSoql($"SELECT Id, Name, Industry FROM Account WHERE Name = {name} WITH USER_MODE")
    .ToListAsync();
```

Interpolated values are sent as escaped SOQL literals, so user input can't change the query; they're logged as `:p0` placeholders unless sensitive data logging is on. `FromSoqlRaw(string)` runs text as-is (never build it from user input). The query must select every field the entity maps.

SOQL can't wrap a query in another, so LINQ operators after `FromSoql` are merged into its text:
- `Where` is combined with its `WHERE`, including global query filters.
- `OrderBy` replaces its `ORDER BY`.
- `Take`/`Skip` become `LIMIT`/`OFFSET`, `Count`/`Any` become `COUNT()`, and `First`/`Single` add a `LIMIT`.
- `Select` works as usual.

```csharp
var page = await context.Accounts
    .FromSoql($"SELECT Id, Name, Industry FROM Account WHERE Industry = {industry} WITH USER_MODE")
    .Where(a => a.Name.StartsWith("A"))
    .OrderBy(a => a.Name)
    .Take(20)
    .ToListAsync();
// SELECT Id, Name, Industry FROM Account WHERE (Industry = 'Energy') AND (Name LIKE 'A%') WITH USER_MODE ORDER BY Name ASC LIMIT 20
```

Operators that would change what the text means fail with an explanation, e.g. a filter after its `LIMIT`, `GROUP BY` or `OFFSET`. So do joins through navigations, which would need fields the text doesn't select.

### List views

Query what a list view shows, as an admin or user defined it. Its filters, scope (e.g. "My Accounts") and sort order come from the view, and LINQ composes onto it:

```csharp
var mine = await context.Accounts.FromListViewAsync("MyAccounts");        // developer name, label or Id
var recent = await mine.Where(a => a.Industry == "Energy").Take(20).ToListAsync();
// SELECT Id, Industry, Name FROM Account USING SCOPE mine WHERE (Industry = 'Energy') ORDER BY Name ASC NULLS LAST, Id ASC NULLS LAST LIMIT 20
```

- **Reading the view:** its definition is read when `FromListViewAsync` is called: its Id by name, then its query (`client.GetListViewsAsync`, `DescribeListViewAsync`).
- **Fields and filters:** the query selects the entity's fields, not the view's columns. An entity mapped to a record type keeps its record-type filter.
- **Naming a view:** a label several views share is refused. Name the view by its developer name instead.
- **Composing:** as with `FromSoql`.
- **Testing:** not in an in-memory org, which doesn't run SOQL text.

## Saving

`SaveChanges` sends all changes in one [Composite API](https://developer.salesforce.com/docs/atlas.en-us.api_rest.meta/api_rest/resources_composite_composite.htm) request with `allOrNone`, so **either every change is saved or none is**:

- Added → `POST sobjects/{Object}` (null properties are omitted so Salesforce applies defaults)
- Modified → `PATCH sobjects/{Object}/{Id}` with only the modified properties
- Deleted → `DELETE sobjects/{Object}/{Id}`

Store-generated fields such as `LastModifiedDate` are read back within the same request, so tracked entities stay current.

The Composite API allows 25 operations per request (an insert or update with store-generated fields counts as two). A larger save that fits one Composite Graph (up to 500 operations) is sent as one, which Salesforce applies all-or-nothing: the graph holds the writes, and store-generated values (`LastModifiedDate`, ...) are read back after it commits, in separate requests. Verified against a developer org by the live tests: inserts of new parents with children, updates and deletes in one graph, and that a failing graph saves nothing.

Saves over 500 operations are split into several requests instead, and so are large saves that Salesforce doesn't take in one graph: updates or deletes of entities with a concurrency token (conditional requests aren't allowed in graphs), chains of more than 15 new records referencing each other (verified: 16 fail), and binary content. Each request is atomic, but a failure in a later request does not roll back earlier ones. With `UseBulkApi(n)`, its jobs take precedence when one would run. A `SalesforceEventId.SaveSpansMultipleRequests` warning is logged when this happens. To keep them fast, they send what they can through sObject Collections, 200 records per request:
- inserts, by dependency level: parents in one request, then their children with the parents' new Ids
- updates and deletes of entities without a concurrency token

Store-generated values are read back afterwards, 200 records per request. Upserts, concurrency-checked changes and replaced records go through composite requests. Turn collections off with `o => o.UseSObjectCollectionsForLargeSaves(false)`.

`o => o.UseCompositeGraphForLargeSaves()` sends saves over 500 operations as several graphs too (each atomic, not together), and fails a large save checked for concurrency up front, before sending anything; `UseCompositeGraphForLargeSaves(false)` never uses graphs. If a later request fails, the entities saved by earlier requests are marked as saved (with their new Ids), so calling `SaveChanges` again only retries the rest.

Removing an entity and adding a new instance with the same `Id` updates the record, replacing every writable field.

### Partial saves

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
- **Request failures:** a failure of a whole request (signing in, the org's limits, the network) still throws. The refusals recorded before it are in `exception.Data[SalesforceSaveResult.FailuresDataKey]`.

### Upsert by external Id

Mark the property mapped to a Salesforce External ID field, then upsert instead of add:

```csharp
modelBuilder.Entity<Product>().Property(p => p.Sku).HasSalesforceFieldName("Sku__c").IsSalesforceExternalId();

context.Products.Upsert(new Product { Sku = "ABC-1", Name = "Widget" });   // or UpsertRange
await context.SaveChangesAsync();   // PATCH sobjects/Product2/Sku__c/ABC-1
```

The record with that external Id is updated, or created if there's none; the entity gets its Salesforce Id either way. Null properties aren't sent, so on update they leave existing values unchanged. Upserts aren't concurrency-checked, and are part of the same all-or-nothing composite request as other changes (children can reference an upserted parent). `ISalesforceClient.UpsertAsync` does the same outside EF Core.

Salesforce errors surface as `DbUpdateException` whose inner exception is a `SalesforceApiException` carrying the error code (e.g. `REQUIRED_FIELD_MISSING`). Transactions (`BeginTransaction`) are not supported.

### Optimistic concurrency

Mark a `DateTime`/`DateTimeOffset` property mapped to `LastModifiedDate` (or `SystemModstamp`) with `IsConcurrencyToken()`. Updates and deletes then send `If-Unmodified-Since`, and a record changed or deleted by someone else since it was loaded fails with `DbUpdateConcurrencyException`. Without a token, saves are last-write-wins.

The header has one-second precision: a competing change within the same second as the version you loaded is not detected.

## Bulk updates and deletes

`ExecuteUpdate` and `ExecuteDelete` change matching records without loading them into the context:

```csharp
await context.Opportunities
    .Where(o => o.CloseDate < cutoff && !o.IsClosed)
    .ExecuteUpdateAsync(s => s.SetProperty(o => o.StageName, "Closed Lost"));

await context.Contacts.Where(c => c.Account!.Name == "Defunct Inc").ExecuteDeleteAsync();
```

The provider queries the matching Ids (any translatable `Where`, `OrderBy` and `Take` work), then updates or deletes them through sObject Collections, 200 records per call. Each call is all-or-nothing, but a failure in a later call doesn't undo earlier ones; the exception says how many records were already changed. New values can be constants, variables, or computed from the record's fields and its parents' (`SetProperty(o => o.Amount, o => o.Amount * 1.1m)`, `c => c.FirstName + " " + c.LastName`, `c => c.Account.Name`): Salesforce can't compute them, so the provider queries those fields with the Ids, computes each record's value on the client, and sends the records their own values. All values are computed before anything is sent, so a failing computation (e.g. on a blank field) changes nothing. They're computed as .NET computes them, not as a formula field would: `null + " x"` is `" x"`, and formatting (`ToString()`, interpolation) uses the invariant culture. A missing parent's fields read as null (a non-nullable property's default), and a parent mapped to a record type is read only when it's of that record type. As with other providers, tracked entities aren't updated.

### Bulk API 2.0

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

With `UseBulkApi(n)`, `SaveChanges` sends at least `n` inserts, updates or deletes of one object as one Bulk API job instead of sObject Collections requests: new parents' job runs before their children's (which then reference the new Ids), and each saved entity gets its Id and becomes `Unchanged` as usual. Concurrency-checked updates and deletes, upserts and binary content stay on REST requests. Since jobs aren't atomic, a record that fails doesn't undo the others: the saved ones are accepted, and the `DbUpdateException` lists every entry that failed, with the counts (still pending, so `SaveChanges` retries only them). When a job's outcome is unknown (it timed out or was canceled, and keeps running in Salesforce), its entries aren't sent again: `SaveChanges` refuses them until they're reloaded or detached, so a retry can't insert duplicates. With `UseCompositeGraph()` as well, large saves use composite graphs (atomic) instead.

Bulk jobs are queued by Salesforce and take seconds to minutes, so they're only worth it for large operations. They aren't atomic: each record succeeds or fails on its own. If some fail (or a job fails), a `DbUpdateException` says how many and why, and what was already applied (inserted entities have their Ids); at the client level, a failure after some jobs completed is a `SalesforceBulkException` carrying their results. Updates send `null` as a cleared field. `BulkInsertAsync` creates the records immediately (not in `SaveChanges`); parents must already be saved, and store-generated fields aren't read back. `SalesforceBulkOptions` sets how often jobs are checked and how long to wait (1 hour by default), and how many of a query job's result pages are downloaded at once (`QueryParallelDownloads`; Salesforce splits large results into pages of its own size, which then download in parallel and are still read in order, with at most that many pages in memory). A `WithBulkApi()` query (`ToListAsync`, `AsAsyncEnumerable`, `First`...) runs as a query job, which supports filters, ordering, `Take`, parents' fields and `IncludeDeleted()`, but not counts, aggregates or `GroupBy`, `Skip`, collection includes, polymorphic parents, binary fields or `WithUserMode()`: those fail with a `NotSupportedException` (`FromSoql` text is sent as written). `BulkUpsertAsync` takes each external Id once per call. The client exposes the jobs directly through `ISalesforceBulkClient.RunBulkJobAsync` (insert, update, upsert, delete, hard delete) and `QueryAsync` (rows as field name → text). The provider uses the bulk client registered with `AddSalesforce().AddBulkClient()` (or the one `UseSalesforce(config)` creates); with `UseSalesforce(client)`, pass the same connection's bulk client with `UseBulkClient(...)`, since an application-wide one may be another org's.

## Change Data Capture and Platform Events

`Sussman.Salesforce.PubSub` talks to the [Pub/Sub API](https://developer.salesforce.com/docs/platform/pub-sub-api/overview) over gRPC, with the same connection and authentication as the other clients. Events arrive decoded (Avro) as fields by name; Change Data Capture events also carry their header, with the changed, nulled and diff fields named (including compound components such as `BillingAddress.City`).

```csharp
await foreach (var e in pubSub.SubscribeAsync("/data/AccountChangeEvent", new SalesforceSubscribeOptions { ReplayAfter = lastReplayId }, ct))
{
    Console.WriteLine($"{e.ChangeEventHeader!.ChangeType} {string.Join(", ", e.ChangeEventHeader.RecordIds)}");
    lastReplayId = e.ReplayId; // store it to resume after this event
}

await pubSub.PublishAsync("/event/Order_Shipped__e", [new Dictionary<string, object?> { ["Order_Number__c"] = "42" }]);
```

A subscription asks for events in batches of `BatchSize`, and resumes after the last event delivered when the connection drops or the session expires (up to `MaxReconnectAttempts` in a row). The org Id the API needs comes from the access token; set `SalesforcePubSubOptions.TenantId` if yours doesn't carry it.

With `Sussman.EntityFrameworkCore.Salesforce.PubSub`, an entity's changes arrive typed, mapped through the model (field names, converters, enums, compound fields mapped flat):

```csharp
await foreach (var change in context.Accounts.SubscribeChangesAsync(cancellationToken: ct))
{
    // Create, Update (only the changed properties are set), Delete, Undelete, or Gap (re-read the records).
    Console.WriteLine($"{change.ChangeType} {change.Entity.Id}: {string.Join(", ", change.ChangedProperties)}");
}
```

Long text fields that Salesforce sends as a diff aren't set on the entity; they're listed in `StaleProperties`, to re-read. Entities need a parameterless constructor (it can be private). Platform Events mapped as entities (`ToSalesforceObject("Order_Shipped__e")`) are received and published the same way:

```csharp
await foreach (var message in context.Shipments.SubscribeAsync(new SalesforceSubscribeOptions { ReplayAfter = lastReplayId }, ct))
{
    Console.WriteLine($"{message.Event.OrderNumber} shipped by {message.Event.Carrier}");
    lastReplayId = message.ReplayId;
}

// Through the Pub/Sub API: faster than SaveChanges for many events; one result per event.
var results = await context.Shipments.PublishAsync(shipments);
```

With a managed subscription, Salesforce stores how far each consumer got, so a restarted app (or another server) resumes there, without storing replay ids. Create one once (a `ManagedEventSubscription`, e.g. with `CreateManagedEventSubscriptionAsync` from `Sussman.Salesforce.Tooling`), then subscribe by its name:

```csharp
await tooling.CreateManagedEventSubscriptionAsync("Shipments_Sync", "/event/Order_Shipped__e");

await foreach (var message in context.Shipments.SubscribeManagedAsync("Shipments_Sync", cancellationToken: ct)) { ... }
await foreach (var change in context.Accounts.SubscribeManagedChangesAsync("Account_Sync", cancellationToken: ct)) { ... }
// or, without EF Core: pubSub.SubscribeManagedAsync("Shipments_Sync")
```

An event is committed once the next one is asked for: delivery is at-least-once, and stopping right after receiving an event (a `break`) leaves it to be delivered again. A subscription that never committed starts at its default replay (the latest event, unless created `fromEarliest`). A managed subscription has one consumer at a time: while another one is connected, or one that just stopped hasn't been released yet (about 10 seconds), connecting is retried with backoff. A newly created managed subscription takes about a minute to reach the Pub/Sub API; until then, subscribing fails with `NotFound`. Managed subscriptions are a beta feature of the Pub/Sub API.

Change Data Capture must be enabled for the object (Setup → Change Data Capture, or `EnableChangeDataCaptureAsync` from `Sussman.Salesforce.Tooling`), and the context registered with `AddDbContext` (or `AddDbContextPool`) in an app that calls `AddPubSubClient()`. Publishing a Platform Event also works by mapping an entity to `My_Event__e` and saving it.

### Syncing changes (replication)

To keep a copy of an object up to date without a streaming subscription, read what changed since the last sync. This uses Salesforce's replication resources:

```csharp
var changes = await context.Accounts.GetChangesAsync(lastSync);
foreach (var account in changes.Updated) Upsert(account);       // created or updated, queried as entities
foreach (var deleted in changes.Deleted) Remove(deleted.Id);    // Ids and deletion times
lastSync = changes.LatestDateCovered;                           // resume from here next time
```

- **Where to resume:** from `LatestDateCovered`, not from now. Salesforce may cover updates only up to an earlier time.
- **Granularity:** Salesforce counts whole minutes, so a record changed in the minute a sync resumes from is listed again. Apply changes idempotently.
- **How far back:** at most 30 days for updates. Deletions are listed while the records are in the Recycle Bin, about 15 days.
- **Without EF:** `ISalesforceClient.GetUpdatedAsync`/`GetDeletedAsync(object, start, end)` return the Ids.
- **In-memory org:** it answers both from its records.

## Apex REST, Flows and invocable actions

What LINQ doesn't cover goes through the REST client: the context's own (same org, same user) with `context.Database.GetSalesforceClient()`, or `ISalesforceClient` from the container.

```csharp
var client = context.Database.GetSalesforceClient();

// An Apex REST class (@RestResource(urlMapping='/orders/*')): /services/apexrest/orders/42
var order = await client.CallApexAsync<OrderDto>(HttpMethod.Get, "orders/42");
await client.CallApexAsync(HttpMethod.Post, "orders", new { accountId, amount = 120m });

// An autolaunched Flow, once per input (up to 200); outputs by variable name.
var results = await client.InvokeFlowAsync("Approve_Order", [new Dictionary<string, object?> { ["orderId"] = id }]);
if (!results[0].IsSuccess) { /* results[0].Errors */ }
var approved = results[0].GetOutput<bool>("approved");

// An @InvocableMethod, or any invocable action.
await client.InvokeApexActionAsync("OrderActions", inputs);
await client.InvokeActionAsync("standard/chatterPost", inputs);
```

Apex REST errors throw `SalesforceApiException`; invocable actions report each input's success or errors in its result, so one bad input doesn't fail the others.

### Approval processes

Submit a record for approval, then approve or reject its pending step, as the API user:

```csharp
await context.SubmitForApprovalAsync(opportunity, "Discount over 20%");      // the first process whose criteria it meets
await context.SubmitForApprovalAsync(opportunity, process: "Discounts", skipEntryCriteria: true);

await context.ApproveAsync(opportunity, "Approved by finance");               // its oldest pending work item
await context.RejectAsync(opportunity, "Too much");
```

- **Who can act:** the API user must be able to approve (an assigned approver, or an administrator).
- **Several approvers:** when a step has several approvers, each has a work item. Pass the one to act on (`workitemId`), from `GetPendingApprovalsAsync(entity)`.
- **Errors:** a request Salesforce refuses fails with its error (a `SalesforceApiException`, e.g. `NO_APPLICABLE_PROCESS`). A record with nothing pending fails before any request.
- **After acting:** submitting may lock the record or run field updates. Reload the entity to see them.
- **On the client:** `GetApprovalProcessesAsync()` lists the active processes by object. Each one's `Name` is its label, which submissions don't accept: pass its developer name or its `Id`. `ProcessApprovalsAsync(requests)` sends several requests at once (`SalesforceApprovalRequest`: Submit, Approve, Reject).

### Quick actions and page layouts

Run a quick action on a record, as a user would from its page, and read what its page layout shows:

```csharp
// A global action (LogACall, NewTask) or one of the object's (Account.Update_Rating), on the entity's record.
var call = await context.InvokeQuickActionAsync(account, "LogACall", new Dictionary<string, object?> { ["Subject"] = "Intro call" });
// call.Id: the new Task's Id, call.SuccessMessage: "Call logged."

var client = context.Database.GetSalesforceClient();
var actions = await client.GetQuickActionsAsync("Account");                 // name, label, type (Create, LogACall, Flow, ...)
var logACall = await client.DescribeQuickActionAsync("LogACall");            // its target object (Task) and form fields
var defaults = await client.GetQuickActionDefaultsAsync("LogACall", account.Id); // e.g. WhatId = the account

var layout = await client.DescribeLayoutAsync("Account");                    // or for a record type: ("Account", recordTypeId)
foreach (var section in layout.EditSections)
{
    Console.WriteLine($"{section.Heading}: {string.Join(", ", section.Items.Select(i => i.Required ? i.Label + "*" : i.Label))}");
}
```

- **Action names:** as `GetQuickActionsAsync` lists them: a global action by its name, an object's prefixed by the object (`Account.runtime_appointmentbooking__Flow`). The client finds each one's resource (`quickActions/{name}` or `sobjects/{object}/quickActions/{name}`). An object's action runs only on a record of that object. The Chatter publisher's actions (`FeedItem.TextPost`, ...) have no REST resource, so they aren't listed. To post to a feed, use the `standard/chatterPost` action (`InvokeActionAsync`).
- **Defaults:** running an action doesn't fill in its default values. Pass the fields you want, e.g. from `GetQuickActionDefaultsAsync`.
- **Errors:** an action Salesforce refuses fails with its error (a `SalesforceApiException`, e.g. `INVALID_CROSS_REFERENCE_KEY`). An entity that isn't saved yet fails before any request.
- **After running:** an action that updates the entity's record changes it in Salesforce only. Reload the entity to see the change.
- **Layouts:** each item has its label, its fields' API names (an address is its compound field, e.g. `BillingAddress`), and whether it's required or read-only. Without a record type, you get the layout of the API user's default record type. Blank spaces and custom links are left out.
- **In-memory org:** layouts and quick actions aren't emulated. They throw `NotSupportedException`.

### Lead conversion, merges, restores and duplicate rules

The REST API can't convert leads, merge records, restore them from the Recycle Bin or run duplicate rules on demand. The SOAP API can, with the same sign-in and nothing deployed to the org. `UseSalesforce(config)` and the Aspire methods include its client (`Sussman.Salesforce.Soap`):

```csharp
var converted = await context.ConvertLeadAsync(lead);              // a new account, contact and opportunity
await context.ConvertLeadAsync(other, accountId: existing.Id, createOpportunity: false);

await context.MergeAsync(account, duplicate);                      // up to two duplicates: deleted, their related records moved

var restored = await context.Accounts.UndeleteAsync([deletedId]);  // from the Recycle Bin, all or nothing; returned tracked

var duplicates = await context.FindDuplicatesAsync(new Lead { LastName = "Doe", Company = "Acme" });
foreach (var match in duplicates.Matches)                          // the existing records the org's duplicate rules match
    Console.WriteLine($"{match.Id} ({match.MatchingRule}, {match.Confidence}%)");
```

- **Who it runs as:** the API user. A refusal (a converted lead, a locked record, a record no longer in the Recycle Bin) fails with Salesforce's error.
- **Converted status:** by default the org's first converted Lead Status. Name another with `convertedStatus:` by its API name (`LeadStatus.ApiName`), not its label: Salesforce refuses a label that differs from the API name (`INVALID_STATUS`). The default is read by API name from API version 36.0, and by label before it (`LeadStatus` has no `ApiName` there).
- **Duplicate checks:** a saved entity is checked as it is in Salesforce. An unsaved one is checked by its fields, as an insert would send them.
- **On the client:** `ISalesforceSoapClient` (`services.AddSalesforce().AddSoapClient()`) takes batches with a result per record: `ConvertLeadsAsync`, `MergeAsync`, `UndeleteAsync` and `FindDuplicatesAsync` (or `...ByIdsAsync`). With a client passed to `UseSalesforce(client)`, pass its SOAP client with `UseSoapClient(...)`.
- **Testing:** an in-memory org runs these as Salesforce does: a merge moves related records to the master, and a restore brings back what was deleted with the record. Set its duplicate rules with `org.AddDuplicateRule(...)`.

## Setting up the org (Tooling API)

`Sussman.Salesforce.Tooling` changes the org's setup from code, e.g. in a deployment step or test fixture:

```csharp
var tooling = services.GetRequiredService<ISalesforceToolingClient>();

// Change Data Capture for an object (idempotent), and back off.
await tooling.EnableChangeDataCaptureAsync("Invoice__c");

// A custom field, made visible to the API user through a permission set.
if (await tooling.FindCustomFieldAsync("Account", "Erp_Key__c") == null)
{
    await tooling.CreateCustomFieldAsync(new SalesforceCustomField("Account", "Erp_Key__c", "ERP Key") { Length = 40, ExternalId = true, Unique = true });
}
await tooling.GrantFieldAccessAsync("Integration_Access", "Account", "Erp_Key__c");
await tooling.AssignPermissionSetAsync("Integration_Access");    // the API user by default

// Anonymous Apex: compile problems and exceptions are in the result.
var result = await tooling.ExecuteAnonymousAsync("Database.executeBatch(new RecalculateScores());");

// Any tooling object: queries and records (ApexClass, CustomField, ...).
var classes = await tooling.QueryAsync("SELECT Id, Name FROM ApexClass WHERE NamespacePrefix = null");

// What the Tooling API can't create (objects, Platform Events): a Metadata API deployment of source files.
var deployment = await tooling.DeployMetadataAsync(new Dictionary<string, string>
{
    ["package.xml"] = packageXml,                       // <types><members>Order_Shipped__e</members><name>CustomObject</name></types>
    ["objects/Order_Shipped__e.object"] = objectXml     // <CustomObject> with eventType, fields, ...
});
if (!deployment.Success) { /* deployment.Failures: component, problem */ }
```

Metadata changes need the API user's permissions (Customize Application, Modify All Data, Author Apex). Apex classes can be created this way in sandboxes and developer orgs, not in production.

### Retrieving metadata

Read components from the org as source files, e.g. to back them up or compare two orgs:

```csharp
var retrieved = await tooling.RetrieveMetadataAsync([new("ApexClass", "OrderService"), new("CustomObject", "Account"), new("Flow", "*")]);
var source = retrieved["classes/OrderService.cls"]?.Text;
var root = Path.GetFullPath("force-app");
foreach (var file in retrieved.Files)                 // objects/Account.object, flows/..., package.xml
{
    var target = Path.GetFullPath(Path.Combine(root, file.Path));
    if (!target.StartsWith(root + Path.DirectorySeparatorChar)) continue;   // only under the folder
    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
    File.WriteAllBytes(target, file.Content);
}
foreach (var problem in retrieved.Problems)           // e.g. a component that doesn't exist
    Console.WriteLine(problem);
```

- **Components:** each one is a Metadata API type and a name; `*` retrieves every component of the type.
- **Results:** the files' paths are as in a project's source (`singlePackage`). Components that weren't retrieved are in `Problems`, not thrown. A retrieve that fails as a whole throws with Salesforce's reason.
- **How it runs:** only the Metadata API's SOAP endpoint can retrieve, and the client calls it with the connection's sign-in. It waits for the retrieve, up to `Timeout` (10 minutes by default); a failed status check (a network error, a timeout) is checked again. Past the timeout, or when cancelled, it throws naming the retrieve, which keeps running in Salesforce.

### Running Apex tests

Run the org's Apex tests and wait for them, e.g. in CI against a sandbox:

```csharp
var run = await tooling.RunTestsAsync(["OrderServiceTest", "InvoiceTest"]);   // or tooling.RunLocalTestsAsync()
foreach (var failure in run.Failures)
    Console.WriteLine($"{failure.ClassName}.{failure.MethodName}: {failure.Message} ({failure.StackTrace})");
foreach (var coverage in run.Coverage)
    Console.WriteLine($"{coverage.Name}: {coverage.Percent:0}%");
```

- **Failing tests don't throw:** check `run.Succeeded`. It's false if a test failed, a class couldn't run (it didn't compile, or the run was aborted: `run.Errors`), or no test ran.
- **Timeout and cancellation:** a run past `Timeout` (10 minutes by default) throws a `TimeoutException` naming its job. A cancelled call throws an `OperationCanceledException` naming it too. Either way the run keeps going in Salesforce (see Setup > Apex Test Execution).
- **Coverage** is the test classes' latest coverage, merged per class: a line any of their tests covered counts as covered. Salesforce keeps only the latest per test method, so a run of the same classes finishing right after this one would show its own. Set `IncludeCoverage = false` to skip reading it.

### Debug logs

Turn on Apex debug logs for a while, e.g. to see why a trigger or a validation rule refuses a save, then read them:

```csharp
var started = DateTimeOffset.UtcNow;
var flag = await tooling.StartDebugLogsAsync(duration: TimeSpan.FromMinutes(15));   // the API user, by default
// ... the requests to look at ...
foreach (var log in await tooling.GetDebugLogsAsync(flag.UserId, since: started))
    Console.WriteLine(await tooling.ReadDebugLogAsync(log.Id));
await tooling.StopDebugLogsAsync(flag.UserId);
```

- **The trace flag:** `StartDebugLogsAsync` sets a user trace flag, for up to 24 hours, at the levels you pass (`SalesforceDebugLevels`: Apex code at `DEBUG` by default). Each set of levels gets a debug level of its own (`Sussman_Debug_...`), so flags with different levels don't change each other's.
- **Existing flags:** a flag it set before is updated. A user already logged by a flag set up otherwise (in Setup, by an admin) is left alone, and starting fails, saying until when. `StopDebugLogsAsync` deletes only the flags it set up.
- **Keeping logs:** Salesforce keeps logs for about a day, and a limited amount in total. Delete the ones you've read with `DeleteDebugLogsAsync`.

## GraphQL API

`Sussman.Salesforce.GraphQL` runs GraphQL queries: several objects, their parents and children, filters, ordering, cursors and aggregates in one request, as the calling user sees them (field-level security and sharing apply):

```csharp
var graphql = services.GetRequiredService<ISalesforceGraphQLClient>();   // AddSalesforce().AddGraphQLClient()
var response = await graphql.ExecuteAsync("""
    query accounts($name: String) {
      uiapi { query { Account(where: { Name: { like: $name } }, first: 50) {
        edges { node { Id Name { value } Owner { Name { value } } Contacts { edges { node { LastName { value } } } } } }
        totalCount pageInfo { hasNextPage endCursor }
      } } }
    }
    """, new { name = "Acme%" });

foreach (var account in response.Records("Account"))   // flattened: { "Id": ..., "Name": "Acme", "Owner": { "Name": ... }, "Contacts": [ ... ] }
    Console.WriteLine($"{account.GetProperty("Name")}: {account.GetProperty("Contacts").GetArrayLength()} contacts");
var next = response.NextCursor("Account");             // pass as after: for the next page, null on the last
```

- **The raw response:** `response.Data` is the JSON exactly as Salesforce returned it.
- **Flattened records:** `Records(objectName)` unwraps `edges`/`node` and each field's `{ value }`. It reads record queries (`uiapi { query { ... } }`) and aggregate queries (`uiapi { aggregate { ... } }`). A child connection's count and cursor stay in `Data`.
- **Retries:** GraphQL requests are POSTs, so transient failures aren't retried.
- **Errors:** an unknown field or invalid syntax throws a `SalesforceGraphQLException` with Salesforce's errors (type, message, line and column).

## Running reports (Reports API)

`Sussman.Salesforce.Analytics` runs the org's reports, so numbers match what users see in Salesforce:

```csharp
var reports = services.GetRequiredService<ISalesforceReportsClient>();

// Run with filters added to the report's own (for this run only).
var result = await reports.RunReportAsync(reportId, new SalesforceReportRunOptions
{
    Filters = [new("ACCOUNT.NAME", "startsWith", "Acme")],
    Asynchronous = true            // for slow reports: an instance, polled until it's done
});

// Rows as your own class: by column API name, field, or label ("AccountName" for "Account Name").
var rows = result.RowsAs<PipelineRow>();

// Or the cells, groups (summary and matrix reports) and totals.
var total = result.Aggregates[result.AggregateNames.ToList().IndexOf("s!AMOUNT")].As<decimal>();
foreach (var group in result.Groupings) { /* group.Label, group.Aggregates, group.Rows, group.Groupings */ }

class PipelineRow
{
    public string? AccountName { get; set; }                  // a lookup column: the name shown
    [SalesforceReportColumn("AMOUNT")] public decimal Value { get; set; }   // currency: the amount
    public DateOnly CloseDate { get; set; }
}
```

A matrix report's cells are read by their group down and across (a null group is the total):

```csharp
var id = await reports.CreateReportAsync(new SalesforceReportMetadata("Accounts by industry and type", "AccountList")
{
    Format = SalesforceReportFormat.Matrix,
    DetailColumns = ["ACCOUNT.NAME"],
    GroupingsDown = [new("INDUSTRY")],
    GroupingsAcross = [new("TYPE")],
    Aggregates = ["RowCount"]
});
var matrix = await reports.RunReportAsync(id);
foreach (var industry in matrix.Groupings)
foreach (var type in matrix.GroupingsAcross)
    Console.WriteLine($"{industry.Label} / {type.Label}: {matrix.Cell(industry, type).Aggregates[0].As<int>()}");
```

Dashboards are read the same way: each component with its report's data, or why it has none.

```csharp
var dashboard = await reports.RefreshDashboardAsync(dashboardId);   // runs its reports again, waits for them
foreach (var component in dashboard.Components)
{
    Console.WriteLine(component.Result is { } result
        ? $"{component.Header}: {result.Aggregates.FirstOrDefault()?.As<decimal>()}"
        : $"{component.Header}: no data ({component.Status.ErrorMessage})");
}
```

Components are saved from code with `UpdateDashboardAsync`, which replaces the dashboard's components (they get new Ids) and lays them out on a grid: in rows of three by default, or where each one's `Position` says (column, row and spans in a 12-column grid).

```csharp
var id = await reports.CreateDashboardAsync("Pipeline", folderId);
await reports.UpdateDashboardAsync(id, new SalesforceDashboardUpdate
{
    Components =
    [
        new(reportId, SalesforceDashboardVisualization.Bar)
        {
            Header = "By industry",
            Groupings = [new("INDUSTRY") { SortOrder = "Desc", SortAggregate = "RowCount" }]   // the biggest first
        },
        new(reportId, SalesforceDashboardVisualization.Metric) { Header = "Accounts" }     // a metric has no groupings
    ]
});
```

A chart needs a summary or matrix report and at least one of its groupings; a scatter chart two aggregates. Salesforce's reasons for rejecting a component (a field the report doesn't have, a missing grouping) are in the exception's message, by component index.

`GetDashboardAsync` reads the data as of the last refresh, `ListDashboardsAsync` the recently viewed dashboards, and `CreateDashboardAsync` (a name and a dashboard folder) and `DeleteDashboardAsync` manage them. `CreateReportAsync` takes a report's metadata (`reportFormat`, `reportType`, `detailColumns`, `reportFilters`, ...) and `DeleteReportAsync` removes it. A run returns up to 2,000 detail rows (`HasExceededRowLimit` says when there were more); query the records with SOQL or the Bulk API for all of them.

## Checking the model against the org

Mapping mistakes otherwise only surface when a query or save first uses them. Compare the model with the org's metadata at startup, or in a test against a sandbox:

```csharp
var result = await context.Database.ValidateSalesforceModelAsync();
result.ThrowIfInvalid();   // or inspect result.Issues
```

It describes each mapped object once and reports every issue together. **Errors:** missing objects or fields (including fields the API user can't see), incompatible types, writes to fields Salesforce won't accept on insert, external Ids that aren't External ID fields, and wrong parent or child relationship names (with the right name when it can be found). **Warnings:** non-nullable properties for fields that can be blank, and fields that can't be changed after creation.

### Creating the schema in a sandbox

In a sandbox or developer org, what the model maps and the org lacks can be created from the model itself, e.g. in a test fixture or a dev environment's startup:

```csharp
var tooling = services.GetRequiredService<ISalesforceToolingClient>();   // AddSalesforce().AddToolingClient()
var result = await context.Database.EnsureSalesforceSchemaAsync(tooling);
Console.WriteLine(result);   // created objects and fields, and what was skipped
```

**What it creates:**
- custom objects (`__c`), with their fields
- custom fields on existing objects

**How field types follow the properties:**
- text, or long text past 255 characters (the model's max length)
- number (with the model's precision), checkbox, date, date/time, time
- an enum becomes a picklist (`[Flags]`: a multi-select) of its API values
- external Ids
- a relationship becomes a lookup, named by the navigation's child relationship
- a `SalesforceGeolocation` becomes a location field

**How it's deployed:** everything goes in one Metadata API deployment. The API user is then granted access to what was created, through a permission set (`EFCore_Schema` by default; its other permissions stay), which is assigned to it. If the deployment fails, nothing is created and the exception lists Salesforce's problems. `CheckOnly = true` validates without saving.

**What it doesn't do:**
- It's additive only: nothing existing is changed or deleted. What exists is found through the Tooling API, so an object or field the API user can't see is reported (grant access to it), not deployed again.
- It refuses production orgs, and a tooling client of another org than the context's.
- It skips and reports what the model can't define: standard objects or fields that don't exist, formulas and roll-ups (store-generated properties), binary content, string multi-selects, polymorphic lookups and record types.

## Several orgs

An app can connect to several orgs (or one org as several integration users): register each connection beside the default one under a key, and resolve its clients by that key.

```csharp
builder.Services.AddSalesforceClient();                                   // the default connection (the Salesforce section)
builder.Services.AddKeyedSalesforce("eu", "Salesforce:Eu").AddRestClient().AddBulkClient();

builder.Services.AddDbContext<CrmContext>(o => o.UseSalesforce());                               // the default org
builder.Services.AddDbContext<EuCrmContext>(o => o.UseSalesforce(s => s.UseConnection("eu")));   // the EU org
builder.Services.AddHealthChecks().AddSalesforce().AddSalesforce("eu", "salesforce-eu");

app.MapGet("/eu/limits", ([FromKeyedServices("eu")] ISalesforceClient eu) => eu.GetLimitsAsync());
```

- **What a connection owns:** its configuration, tokens, API-limit tracking (`GetRequiredKeyedService<SalesforceApiLimits>("eu")`) and HTTP pipeline.
- **What it shares with the app:** logging, metrics and configuration.
- **Acting as a user:** calls act as an `ISalesforceUserContext` registered with the same key, or the default one.
- **Customizing one connection:** services or HTTP settings for one connection alone, e.g. `ConfigureHttpClientDefaults`, go in its builder's `Services`. The app's own `ConfigureHttpClientDefaults` doesn't apply to it.
- **With Aspire:** `builder.AddKeyedSalesforceClient("eu")` reads `ConnectionStrings:eu` and adds a `salesforce-eu` health check. `builder.AddKeyedSalesforceDbContext<EuCrmContext>("eu")` registers a context over it.
- **Without the app's services:** a context built with `UseSalesforce(config)` already has a connection of its own.

### Per-tenant connections

In a multi-tenant app, each tenant has its own org. When tenants aren't known at startup (they come from a tenant store), create their connections on first use. Then pick each context's connection from its request's tenant:

```csharp
builder.Services.AddScoped<ITenant, RequestTenant>();                    // the request's tenant, e.g. from its host name
builder.Services.AddSalesforceConnections((sp, tenant) =>               // asked once per tenant; null: no such tenant
        sp.GetRequiredService<ITenantStore>().FindSalesforceConfig((string)tenant))
    .AddRestClient()
    .AddBulkClient();

builder.Services.AddDbContext<CrmContext>(o => o.UseSalesforce(s =>
    s.UseConnection(sp => sp.GetRequiredService<ITenant>().Id)));        // once per scope
```

- **What each tenant gets:** its own tokens, API-limit tracking and HTTP pipeline, as a keyed connection does. They're kept for the app's lifetime.
- **Without EF:** resolve a tenant's clients by key: `GetRequiredKeyedService<ISalesforceClient>(tenantId)`.
- **Tenants known at startup:** register each with `AddKeyedSalesforce(key, ...)`. A tenant registered that way takes precedence over the factory for its key.
- **The factory:** it runs in a service scope of its own, so a scoped tenant store resolves in it. Details it can't give (null), or that fail validation, aren't kept: the tenant is asked for again next time.
- **Once per scope:** the key is picked once per scope, so a context's REST, Bulk and Pub/Sub calls all go to one org.
- **Registration:** use `AddDbContext`, or a factory with scoped options (`AddDbContextFactory<T>(..., ServiceLifetime.Scoped)`). Options built from the root services (pooling, a factory's default singleton options) are refused, since they'd pick one tenant for every context.
- **Health checks:** Aspire's context health check doesn't check such a context, since a check has no request. Check the connections themselves.

## Testing without an org

`Sussman.EntityFrameworkCore.Salesforce.Testing` gives tests an in-memory org: the context runs the same LINQ queries and saves against its records, with Salesforce's semantics (case-insensitive text, null rules, nulls sorted first, Ids such as `001...`, `CreatedDate`/`LastModifiedDate`, all-or-nothing requests, `If-Unmodified-Since` concurrency checks):

```csharp
var org = new InMemorySalesforceOrg();
var acme = org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Acme", ["Industry"] = "Energy" });   // as the REST API stores it
org.AddValidationRule("Contact", c => c["Email"] is string e && !e.Contains('@') ? "Email isn't valid" : null);

await using var context = new CrmContext(new DbContextOptionsBuilder<CrmContext>().UseSalesforceInMemory(org).Options);
// ... the code under test: queries, SaveChanges, ExecuteUpdate/ExecuteDelete, upserts ...
Assert.Single(org.Records("Contact"));
```

Queries cover filters, ordering and paging, projections (parent paths, child collections, aggregates and grouping, with `ROLLUP`/`CUBE` subtotals), `Include`, semi-joins, multi-select picklists, date literals (on the org's clock), record types and polymorphic parents. Saves cover composite requests (new parents with children), Composite Graphs, sObject Collections, upserts by external Id and binary content. The org's clock moves a second per write (from a fixed start, if you give one), so a record changed after it was read always fails a concurrency check. What needs an org (raw SOQL with `FromSoql`, SOSL search, the Bulk API, describe and `ValidateSalesforceModelAsync`, Apex, Flows) fails with a `NotSupportedException` saying so: test those against a sandbox. A few functions are approximated, since they depend on the org's settings: `EF.Functions.ToLabel` reads the API value (no translations), `ConvertCurrency` doesn't convert, `ConvertTimezone` stays in UTC, fiscal date parts are calendar ones, and validation rules are only those added with `AddValidationRule`.

## .NET Aspire

In an Aspire AppHost, the org is a resource whose connection projects reference:

```csharp
// AppHost (Sussman.Aspire.Hosting.Salesforce; AddSalesforce is in Aspire.Hosting)
var salesforce = builder.AddSalesforce("salesforce");   // parameters salesforce-domain-url, -client-id, -client-secret (secret)
builder.AddDotnetProject("api", "../Api/Api.csproj").WithReference(salesforce);
```

```csharp
// The project (Sussman.Aspire.EntityFrameworkCore.Salesforce; AddSalesforceDbContext is in Microsoft.Extensions.Hosting)
builder.AddSalesforceDbContext<CrmContext>("salesforce", configureSalesforce: s => s.UseBulkApi());

```

The methods follow the pattern of Aspire's Npgsql integrations. Each of these is an alternative to the line above:

```csharp
// Only the API clients, without EF Core (Sussman.Aspire.Salesforce)
builder.AddSalesforceClient("salesforce");

// Another org beside the default connection, keyed by its name: its clients as [FromKeyedServices("eu")],
// or a context over it (another context type than the default connection's)
builder.AddKeyedSalesforceClient("eu");
builder.AddKeyedSalesforceDbContext<EuCrmContext>("eu");

// A context the app registers itself, given the integration's health check (salesforce-ReportingContext), traces and metrics
builder.Services.AddDbContext<ReportingContext>(o => o.UseSalesforce(builder.Configuration.GetSection("Reporting").Get<SalesforceConfig>()!));
builder.EnrichSalesforceDbContext<ReportingContext>();
```

The reference passes the connection string `Flow=ClientCredentials;DomainUrl="...";ClientId="...";ClientSecret="..."` (`ConnectionStrings:salesforce`); outside an AppHost, set it yourself (the JWT bearer flow: `Flow=JwtBearer;Username=...;PrivateKeyFile=...`), or leave it out and use the `Salesforce` configuration section as without Aspire. Its values apply over that section, which keeps the other settings (resilience, API version). `AddSalesforceClient("salesforce")` (`Sussman.Aspire.Salesforce`) does the same for the API clients without EF Core and returns the builder for more of them (`.AddBulkClient()`, `.AddPubSubClient()`). Both register the `salesforce` health check and add the clients' traces and metrics to OpenTelemetry; turn either off with `Aspire:Salesforce:DisableHealthChecks`, `DisableTracing` or `DisableMetrics` (or the `configureSettings` callback). `AddSalesforceClient` and `AddSalesforceDbContext` are over the app's default connection: further calls with its name reuse it (with one health check), and another name fails. Other connections go beside it with the `Keyed` methods, each with its own `salesforce-{name}` check. `samples/Sussman.Aspire.Salesforce.AppHost.Sample` runs the web API sample this way.

## Trimming and Native AOT

The API clients (`Sussman.Salesforce.*`: Core, REST, Bulk, SOAP, Pub/Sub, Tooling, GraphQL, Analytics) are trimming- and Native AOT-compatible (`IsAotCompatible`). Their JSON comes from source-generated metadata, so a trimmed or AOT app (a worker, a function) can use them without reflection. The EF Core provider isn't, as EF Core itself isn't.

- **Your own types:** where the clients take or return your types, they use reflection only where it's enabled (not in a trimmed or AOT app). This covers:
  - an Apex REST body or result (`CallApexAsync<T>`)
  - an action's output (`GetOutput<T>`)
  - GraphQL variables
  - a Tooling record
  - a composite subrequest's body
  - a report's metadata (`CreateReportAsync(object)`)

  In a trimmed or AOT app, pass and read JSON instead:

  ```csharp
  var body = JsonContent.Create(order, MyJsonContext.Default.Order);          // your source-generated metadata
  var result = await client.CallApexAsync<JsonElement>(HttpMethod.Post, "orders", body);
  var created = result.Deserialize(MyJsonContext.Default.OrderResult);
  ```

  `JsonElement` and `JsonNode` work everywhere, as do report rows (`RowsAs<T>` keeps `T`'s properties). So do dictionaries of values, for record fields, inputs and variables, where the values are:
  - strings, numbers, booleans, dates and times, `Guid`, `Uri` or byte arrays
  - lists and arrays of these, or nested dictionaries

  An enum, or a type of your own, needs converting first (e.g. `ToString()`).
- **Build warnings:** HybridCache, which caches tokens, reports trim and AOT warnings (IL2026, IL2070, IL3050) of its own default serializer. The clients register a source-generated one for their tokens, so those warnings don't affect them.
- **Pub/Sub:** its client depends on gRPC (Grpc.Net.Client, Google.Protobuf) and Apache Avro. Avro parses event schemas with Newtonsoft.Json, which reports trim and AOT warnings (IL2xxx, IL3050) of its own reflection-based serialization. In CI, the trimmed and Native AOT apps publish and subscribe over a stub gRPC server, with Avro payloads encoded and decoded against a schema, and that works. There are no warnings from gRPC, Protobuf or Avro themselves. The live Pub/Sub API (TLS, long-lived streams, Salesforce's schemas) isn't run this way, so test your own app's use.
- **CI:** the client tests also run with reflection-based JSON off, as these apps run them. An app over every client package (`eng/TrimSmoke`) is published trimmed and as a Native AOT binary (linux-x64). Both must publish without trim or AOT warnings in the clients. Then each runs one call per client against a stub org and must print the expected results. The calls are a REST query, save, composite request and limits; a Bulk query job; a SOAP undelete; Tooling and GraphQL queries; listing reports; and publishing and subscribing to a Platform Event. The other libraries' warnings are listed in the log.

## Logging and diagnostics

The provider logs through EF Core's logging (`LogTo`, `ILoggerFactory`, diagnostic listeners):

| Event | Level | |
| --- | --- | --- |
| `SalesforceEventId.ExecutedQuery` | Information | SOQL text and duration. Values appear as `:parameter` placeholders unless `EnableSensitiveDataLogging()` is on |
| `SalesforceEventId.ExecutedNextRecords` | Debug | Each further page of a large result |
| `SalesforceEventId.ExecutedSave` | Information | Each composite request: operations, objects and fields (record Ids only with sensitive data logging) |
| `SalesforceEventId.SaveSpansMultipleRequests` | Warning | A save that isn't fully atomic (see above) |

Failed queries are logged with EF Core's standard `CoreEventId.QueryIterationFailed`.

### Tracing and metrics

The clients (`AddSalesforce()` or `UseSalesforce(config)`) trace every API call and records metrics, for OpenTelemetry or any `ActivityListener`/`MeterListener`:

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(t => t.AddSource(SalesforceTelemetry.ActivitySourceName))
    .WithMetrics(m => m.AddMeter(SalesforceTelemetry.MeterName));
```

- **Traces:** an activity per call, named after its operation and object (`query`, `search`, `describe Account`, `sobjects Account`, `composite`, `composite.sobjects`), with `db.system.name` (`salesforce`), `db.operation.name`, `db.collection.name`, `server.address`, `http.request.method`, `http.response.status_code` and, on failure, `error.type`. Retries and token requests happen inside it. The SOQL/SOSL text (`db.query.text`) is only recorded with `Telemetry.RecordQueryText = true`, since it contains the filtered values.
- **Metrics:** `salesforce.client.request.duration` (seconds, by operation and status), and the org's daily API usage as last reported by Salesforce: `salesforce.client.api.usage` and `salesforce.client.api.limit`.

## Retries, timeouts and API limits

`SalesforceConfig.Resilience` controls the HTTP pipeline:

- **Retries:** queries (GET) are retried on transient failures (5xx, 408, 429, network errors) with exponential backoff, 3 attempts by default. Writes are **never** retried, because a lost response doesn't mean the write didn't happen.
- **Timeouts:** 2 minutes per attempt and 5 minutes overall by default.
- **API limits:** the org's daily API usage from the `Sforce-Limit-Info` header is available from the `SalesforceApiLimits` service (`context.GetService<SalesforceApiLimits>()` when using `UseSalesforce(config)`). A warning is logged when usage crosses `ApiUsageWarningThreshold` (90% by default). `ISalesforceClient.GetLimitsAsync()` reads all of the org's limits.
- **An API budget:** with `ApiUsageLimit` (e.g. `0.95`, off by default), the app stops sending requests once the org's daily usage reaches that share of the limit, leaving the rest to other integrations and users: requests then fail with a `SalesforceApiException` (`API_BUDGET_EXCEEDED`, status 429) without being sent, and `SaveChanges` with a `DbUpdateException`. Only requests that start work are refused: a query's next pages, a Bulk API job's upload, polls and results, and a save's read-back of what it wrote go on. Usage is read from responses, so while requests are refused, every `ApiUsageRecheckInterval` (5 minutes) it's read again from the `limits` resource (which isn't counted), and requests go on once it's below the limit. A warning is logged when requests start being refused, and an information message when they're sent again.

### Health checks

`AddSalesforce()` adds an ASP.NET Core health check for the connection registered with `AddSalesforce().AddRestClient()`. It reads the org's limits (which doesn't count against the API request limit): unhealthy (or the `failureStatus` you pass) when Salesforce is unreachable or rejects the credentials, degraded when daily API usage has reached `ApiUsageWarningThreshold`, healthy otherwise, with the usage in the result's data.

```csharp
builder.Services.AddHealthChecks().AddSalesforce(tags: ["ready"]);
```

## Contributing

Issues and pull requests are welcome. See [CONTRIBUTING.md](CONTRIBUTING.md) and the [code of conduct](CODE_OF_CONDUCT.md), and report security issues privately as [SECURITY.md](SECURITY.md) describes.

## Development

### Building the Solution

```powershell
dotnet build salesforce-ef.slnx
```

### Benchmarks

`benchmarks/Sussman.Salesforce.Benchmarks` (BenchmarkDotNet) measures the provider's and clients' own work with responses served from memory:
- LINQ queries materialized as tracked entities, untracked entities and projections
- reading Bulk API query results
- decoding and encoding Pub/Sub events

```powershell
dotnet run -c Release --project benchmarks/Sussman.Salesforce.Benchmarks -- --filter '*'
```

### Running Tests

Tests use a mocked Salesforce client or mocked HTTP handlers; no org is needed.

```powershell
dotnet test salesforce-ef.slnx
```

The EF Core specification tests (`Sussman.EntityFrameworkCore.Salesforce.Query.Northwind*`: the Where, Select, aggregate operators, GroupBy and miscellaneous suites) answer queries from the Northwind test data through an in-memory SOQL evaluator (`InMemorySoqlExecutor`), so they check results, not just translation. Many use LINQ that SOQL can't express (the fixture also ignores Northwind's navigations, whose int and composite keys don't fit Salesforce relationships), so they're expected to fail. `tests/Sussman.EntityFrameworkCore.Salesforce.Tests/SpecificationTestBaseline.<framework>.txt` lists them, one baseline per EF Core version (the .NET 10 build runs EF Core 10's suite, the .NET 11 build EF Core 11's).

CI (`.github/workflows/ci.yml`) runs on every push to `master`/`initial` and on pull requests:

- the unit tests, which must all pass:

  ```powershell
  dotnet test salesforce-ef.slnx --filter "FullyQualifiedName!~Sussman.EntityFrameworkCore.Salesforce.Query."
  ```

- the specification tests, compared with the baseline by `eng/check-spec-baseline.py`. It fails on a test that newly fails (a regression) and on a baseline test that now passes (so the baseline keeps up with improvements). After a change that makes tests pass, regenerate the baseline with the commands at the top of the baseline file.

### Live tests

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

### Releasing

The **Release** workflow publishes the packages:

1. Add the version's section to `CHANGELOG.md` (`## 0.1.0-preview.2`), and set `<Version>` in `Directory.Build.props` to it, on `master`.
2. Push a tag with the version, e.g. `git tag v0.1.0-preview.2 && git push origin v0.1.0-preview.2`. The tag's version (without the `v`) is the packages' version; a version with a suffix (`-preview.2`) is a prerelease.
3. The workflow builds, runs the unit and specification tests, packs the packages with that version, and pushes them to NuGet.org. Then it creates a GitHub release with the packages and the changelog's section as its notes (or generated notes, without one). Only tags on commits that are on `master` are published.

It publishes with NuGet.org's [trusted publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing), so there's no API key to store or rotate. GitHub's OIDC token for the run is exchanged for a NuGet.org key valid for an hour. Set it up once:

1. **On NuGet.org** (signed in as the account that will own the packages), open *Trusted Publishing*. Add a policy for GitHub Actions: owner `0mar-rivero`, repository `salesforce-ef`, workflow file `release.yml`, environment `nuget`. The first push creates the `Sussman.*` packages under that account. Reserving the `Sussman` ID prefix is optional (it's requested from NuGet.org); with it, only that account can publish `Sussman.*` IDs.
2. **On GitHub**, in *Settings → Secrets and variables → Actions → Variables*, add `NUGET_USER`: the NuGet.org profile name. Then in *Settings → Environments*, create `nuget`. Add yourself as a required reviewer, so every publish waits for your approval, and limit it to tags matching `v*`.
3. **Also on GitHub**, in *Settings → Code security*, enable *Private vulnerability reporting*. `SECURITY.md`, the code of conduct and the issue chooser send private reports there.

Run it by hand (Actions → Release → Run workflow) with a version to build and pack without publishing, e.g. to check a release before tagging it. To publish by hand (e.g. after a failed push), run it on the release's tag with "Publish" ticked. Re-runs skip packages already on NuGet.org and update the existing GitHub release.

## Changes

Each release's changes, and any that affect the public API, are in the [changelog](https://github.com/0mar-rivero/salesforce-ef/blob/master/CHANGELOG.md).

## Roadmap

See [ROADMAP.md](https://github.com/0mar-rivero/salesforce-ef/blob/master/ROADMAP.md).
