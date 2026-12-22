# Salesforce Entity Framework Core Provider

[![CI](https://github.com/0mar-rivero/salesforce-ef/actions/workflows/ci.yml/badge.svg)](https://github.com/0mar-rivero/salesforce-ef/actions/workflows/ci.yml) [![NuGet](https://img.shields.io/nuget/vpre/Sussman.EntityFrameworkCore.Salesforce.svg)](https://www.nuget.org/packages/Sussman.EntityFrameworkCore.Salesforce) [![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/0mar-rivero/salesforce-ef/blob/master/LICENSE)

An Entity Framework Core provider for Salesforce, and .NET clients for its REST, Bulk, SOAP, Pub/Sub, Tooling, GraphQL and Reports APIs: query the org with LINQ (translated to SOQL), save changes with change tracking, and scaffold a model from the org's objects. It's a preview (`0.1.0-preview.*`): the API may still change between versions ([changelog](https://github.com/0mar-rivero/salesforce-ef/blob/master/CHANGELOG.md)).

## Quick start

```powershell
dotnet new web -n Crm   # or an existing ASP.NET Core app
cd Crm
dotnet add package Sussman.EntityFrameworkCore.Salesforce --prerelease
dotnet user-secrets init
dotnet user-secrets set "Salesforce:DomainUrl" "https://yourdomain.my.salesforce.com"
dotnet user-secrets set "Salesforce:Authentication:ClientId" "<consumer key>"
dotnet user-secrets set "Salesforce:Authentication:ClientSecret" "<consumer secret>"
```

The consumer key and secret come from a Connected App (or External Client App) with the client credentials flow and a Run As user: see [Getting started](https://github.com/0mar-rivero/salesforce-ef/blob/master/docs/getting-started.md). Then map the objects (or scaffold them: `dotnet tool install -g Sussman.EntityFrameworkCore.Salesforce.Tool --prerelease`, then `salesforce-ef scaffold --objects Account,Contact` with the connection in `SALESFORCE_DOMAIN_URL`, `SALESFORCE_CLIENT_ID` and `SALESFORCE_CLIENT_SECRET`), register the context, and query and save as with any EF Core provider:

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
| `Sussman.Salesforce.Bulk` | `Sussman.Salesforce.Bulk` | The Bulk API 2.0 client: ingest and query jobs for millions of records. |
| `Sussman.Salesforce.Soap` | `Sussman.Salesforce.Soap` | The SOAP API's record operations the REST API lacks: lead conversion, merges, restores, duplicate rules. |
| `Sussman.Salesforce.Tooling` | `Sussman.Salesforce.Tooling` | The Tooling API client: tooling queries and records (custom fields, Apex classes), enabling Change Data Capture, field access through permission sets, anonymous Apex, Metadata API deployments and retrieves, running Apex tests, debug logs. |
| `Sussman.Salesforce.GraphQL` | `Sussman.Salesforce.GraphQL` | The GraphQL API client: queries of several objects with parents, children, filters, paging and aggregates in one request, with the records flattened. |
| `Sussman.Salesforce.Reports` | `Sussman.Salesforce.Reports` | The Reports and Dashboards API client: list, create and run reports (with filters, synchronously or asynchronously), and read their rows, groups and totals, or map rows onto your own classes; refresh and read dashboards. |
| `Sussman.Salesforce.PubSub` | `Sussman.Salesforce.PubSub` | The Pub/Sub API client (gRPC): subscribe to Change Data Capture and Platform Events, publish Platform Events. |
| `Sussman.EntityFrameworkCore.Salesforce.PubSub` | `Sussman.EntityFrameworkCore.Salesforce` | Change Data Capture as typed entity changes: `context.Accounts.SubscribeChangesAsync()`. |
| `Sussman.EntityFrameworkCore.Salesforce.Schema` | `Sussman.EntityFrameworkCore.Salesforce` | Creating the objects and fields the model maps, in a sandbox or developer org: `context.Database.EnsureSalesforceSchemaAsync(tooling)`. |
| `Sussman.EntityFrameworkCore.Salesforce.Testing` | `Sussman.EntityFrameworkCore.Salesforce.Testing` | An in-memory org for tests: `options.UseSalesforceInMemory(org)` runs the same queries and saves against seeded records. |
| `Sussman.Aspire.Salesforce` | `Sussman.Aspire.Salesforce` | The .NET Aspire client integration: `builder.AddSalesforceClient("salesforce")` registers the API clients from the connection string, with a health check, tracing and metrics. |
| `Sussman.Aspire.EntityFrameworkCore.Salesforce` | `Sussman.Aspire.EntityFrameworkCore.Salesforce` | The same for the provider: `builder.AddSalesforceDbContext<CrmContext>("salesforce")`, `AddKeyedSalesforceDbContext<T>(name)` for a context over another connection, and `EnrichSalesforceDbContext<T>()` for a context the app registered itself. |
| `Sussman.Aspire.Hosting.Salesforce` | `Sussman.Aspire.Hosting.Salesforce` | The AppHost resource: `builder.AddSalesforce("salesforce")`, the org's connection as parameters, for projects to reference. |

The entry points (`UseSalesforce`, `AddSalesforce`, ...) are in the `Microsoft.*` namespaces you already import: see [Packages and namespaces](https://github.com/0mar-rivero/salesforce-ef/blob/master/docs/getting-started.md#packages-and-namespaces).

```powershell
dotnet add package Sussman.EntityFrameworkCore.Salesforce --prerelease
```

The packages target .NET 10 (with EF Core 10) and .NET 11 (with EF Core 11); NuGet picks the build matching your app. Use the same version of every `Sussman.*` package: they depend on each other's exact version, and restore [reports a mix](https://github.com/0mar-rivero/salesforce-ef/blob/master/docs/getting-started.md#one-version-for-all-the-packages).

This is a community project, not affiliated with or endorsed by Salesforce. Salesforce is a trademark of Salesforce, Inc.

## Documentation

The [documentation](https://github.com/0mar-rivero/salesforce-ef/blob/master/docs/README.md) covers each area in detail:

- **The provider:** [getting started](https://github.com/0mar-rivero/salesforce-ef/blob/master/docs/getting-started.md), [mapping the model](https://github.com/0mar-rivero/salesforce-ef/blob/master/docs/model.md), [scaffolding](https://github.com/0mar-rivero/salesforce-ef/blob/master/docs/scaffolding.md), [querying](https://github.com/0mar-rivero/salesforce-ef/blob/master/docs/querying.md), the [analyzer](https://github.com/0mar-rivero/salesforce-ef/blob/master/docs/analyzer.md), [saving](https://github.com/0mar-rivero/salesforce-ef/blob/master/docs/saving.md), [binary fields and files](https://github.com/0mar-rivero/salesforce-ef/blob/master/docs/files.md), [testing](https://github.com/0mar-rivero/salesforce-ef/blob/master/docs/testing.md).
- **The Salesforce APIs:** [REST](https://github.com/0mar-rivero/salesforce-ef/blob/master/docs/rest.md), [Bulk API 2.0](https://github.com/0mar-rivero/salesforce-ef/blob/master/docs/bulk.md), [SOAP](https://github.com/0mar-rivero/salesforce-ef/blob/master/docs/soap.md), [Change Data Capture and Platform Events](https://github.com/0mar-rivero/salesforce-ef/blob/master/docs/events.md) (Pub/Sub), [Tooling](https://github.com/0mar-rivero/salesforce-ef/blob/master/docs/tooling.md), [GraphQL](https://github.com/0mar-rivero/salesforce-ef/blob/master/docs/graphql.md), [Reports](https://github.com/0mar-rivero/salesforce-ef/blob/master/docs/reports.md).
- **Running in an app:** [connections, retries and API limits](https://github.com/0mar-rivero/salesforce-ef/blob/master/docs/connections.md), [logging, tracing and health checks](https://github.com/0mar-rivero/salesforce-ef/blob/master/docs/observability.md), [.NET Aspire](https://github.com/0mar-rivero/salesforce-ef/blob/master/docs/aspire.md), [trimming and Native AOT](https://github.com/0mar-rivero/salesforce-ef/blob/master/docs/trimming.md).
- **The repository:** [development](https://github.com/0mar-rivero/salesforce-ef/blob/master/docs/development.md) (building, tests, releasing).

## Contributing

Issues and pull requests are welcome. See [CONTRIBUTING.md](https://github.com/0mar-rivero/salesforce-ef/blob/master/CONTRIBUTING.md) and the [code of conduct](https://github.com/0mar-rivero/salesforce-ef/blob/master/CODE_OF_CONDUCT.md), and report security issues privately as [SECURITY.md](https://github.com/0mar-rivero/salesforce-ef/blob/master/SECURITY.md) describes. Building, testing and releasing are in [Development](https://github.com/0mar-rivero/salesforce-ef/blob/master/docs/development.md).

## Changes

Each release's changes, and any that affect the public API, are in the [changelog](https://github.com/0mar-rivero/salesforce-ef/blob/master/CHANGELOG.md).

## Roadmap

See [ROADMAP.md](https://github.com/0mar-rivero/salesforce-ef/blob/master/ROADMAP.md).

## License

[MIT](https://github.com/0mar-rivero/salesforce-ef/blob/master/LICENSE)
