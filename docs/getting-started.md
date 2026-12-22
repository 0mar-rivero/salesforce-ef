# Getting started

## Packages and namespaces

Package IDs, assemblies and namespaces match (`Sussman.*`). As is usual for EF Core providers and Aspire integrations, the entry points are in the namespaces you already import:
- **`Microsoft.EntityFrameworkCore`:** `UseSalesforce`, the model configuration (`ToSalesforceObject`, `HasSalesforceFieldName`, ...), `EF.Functions`, and the query and `DatabaseFacade` extensions.
- **`Microsoft.Extensions.DependencyInjection`:** `AddSalesforce`, `AddRestClient` and the other clients, and the health check.
- **`Microsoft.Extensions.Hosting`:** the Aspire client integrations.
- **`Aspire.Hosting`:** the AppHost resource.

The types (configuration, clients, results) are in the `Sussman.*` namespaces of the [package table](../README.md#packages).

### One version for all the packages

The packages are released together and only work with each other's exact version (they share internals), so give every `Sussman.*` package the same version. A project that references only the provider gets matching versions of the rest. One place for the version keeps them together, e.g. a property in `Directory.Build.props`:

```xml
<PropertyGroup>
  <SalesforceVersion>0.1.0-preview.12</SalesforceVersion>   <!-- the latest on NuGet.org -->
</PropertyGroup>
<ItemGroup>
  <PackageReference Include="Sussman.EntityFrameworkCore.Salesforce" Version="$(SalesforceVersion)" />
  <PackageReference Include="Sussman.EntityFrameworkCore.Salesforce.PubSub" Version="$(SalesforceVersion)" />
</ItemGroup>
```

When only some of them are updated, restore reports it:
- **`NU1107` (version conflict) or `NU1605` (downgrade):** restore fails. Update the other `Sussman.*` packages to the same version. Don't install `Sussman.Salesforce.Core` directly, as `NU1107` suggests: that only turns the error into the warning below.
- **`NU1608` (version outside of dependency constraint):** a warning, but the app can fail at run time with a `MissingMethodException`. Fix it the same way. `<WarningsAsErrors>$(WarningsAsErrors);NU1608</WarningsAsErrors>` makes it an error.

Packages of `0.1.0-preview.11` and earlier are the exception: they accept any later version of the others, so restore says nothing about one left behind, such as `Sussman.EntityFrameworkCore.Salesforce.Testing` in a test project, and it fails at run time (`MissingMethodException`, `MethodAccessException`). `dotnet list package --include-transitive` lists every version in use. What to change in the code is in the [changelog](../CHANGELOG.md).

### The API clients

None of the API clients depends on EF Core; use them on their own, or alongside the provider. They share one connection. The provider brings the REST, Bulk and SOAP clients; add the packages of the others you use (`dotnet add package Sussman.Salesforce.Tooling --prerelease`):

```csharp
builder.Services.AddSalesforce()      // the "Salesforce" configuration section: domain, authentication, resilience
    .AddRestClient()                  // ISalesforceClient           Sussman.Salesforce.Rest
    .AddBulkClient()                  // ISalesforceBulkClient       Sussman.Salesforce.Bulk
    .AddSoapClient()                  // ISalesforceSoapClient       Sussman.Salesforce.Soap
    .AddPubSubClient()                // ISalesforcePubSubClient     Sussman.Salesforce.PubSub
    .AddToolingClient()               // ISalesforceToolingClient    Sussman.Salesforce.Tooling
    .AddGraphQLClient()               // ISalesforceGraphQLClient    Sussman.Salesforce.GraphQL
    .AddReportsClient();              // ISalesforceReportsClient    Sussman.Salesforce.Reports
```

Each client's types are in the namespace named like its package. So are many of its methods, which are extension methods: without `using Sussman.Salesforce.Tooling;`, `tooling.RunTestsAsync(...)` doesn't compile. Most snippets on the other pages leave these usings out.

## Create an External Client App / Connected App

Create a Connected App (or External Client App) with OAuth enabled and the `api` scope, then pick a flow:

- **Client credentials** (`Flow: ClientCredentials`): enable *Client Credentials Flow* and set a *Run As* user; queries and saves run as that user, who needs API access and permission for the objects and fields the model maps. Needs the consumer key and secret, and your **My Domain** URL (e.g. `https://yourdomain.my.salesforce.com`) as `DomainUrl`.
- **JWT bearer** (`Flow: JwtBearer`): enable *Use digital signatures* and upload a certificate; pre-authorize the user (*Admin approved users are pre-authorized*). Needs the consumer key, the username to act as, and the certificate's private key (`PrivateKey` as PEM text, or `PrivateKeyFile`). `DomainUrl` may be your My Domain or `https://login.salesforce.com`; requests are sent to the `instance_url` Salesforce returns. The JWT audience defaults to `https://test.salesforce.com` for sandbox domains and `https://login.salesforce.com` otherwise (override with `Audience`).

Keep secrets and keys out of source control, e.g. with `dotnet user-secrets` or environment variables. The configuration is validated on first use, and every problem is reported at once.

## Configure the context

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

### Acting as the signed-in user

By default every call runs as the integration user. In a web app, calls can instead run as the user making the request, so Salesforce applies their permissions and sharing and records show them as the creator. Register an `ISalesforceUserContext` that reads the current request; it's read on every call, so register it as a singleton:

```csharp
using Microsoft.AspNetCore.Authentication;     // GetTokenAsync
using Sussman.Salesforce.Authentication;       // ISalesforceUserContext, SalesforceToken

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
            ? new SalesforceToken { AccessToken = token, InstanceUrl = instanceUrl }
            : null;
}
```

Return `null` from both to use the integration user (e.g. outside a request, in background jobs). Don't keep per-request state in fields: clients and pooled contexts outlive requests. It applies to clients from `AddSalesforceClient()`, contexts using them (`UseSalesforce()`, pooled or not), and contexts configured with `UseSalesforce(config)`. `Username` requires the JWT bearer flow; a user-supplied token is used as-is, so an expired one fails with `401` instead of being refreshed. Health checks always run as the integration user.

## Next steps

Map the org's objects ([mapping the model](model.md), or [scaffold it](scaffolding.md)), then [query](querying.md) and [save](saving.md). The [documentation index](README.md) lists every page.

## Samples

`samples/Sussman.EntityFrameworkCore.Salesforce.Sample` is a runnable console app over Account, Contact and Opportunity: configuration from user secrets, the org check, includes, aggregates and filtering through relationships. With `--write` it also creates, updates and bulk-deletes its own records (use a sandbox). `samples/Sussman.Salesforce.Client.Sample` uses the REST client on its own. `samples/Sussman.EntityFrameworkCore.Salesforce.Events.Sample` is a hosted app that prints Account changes (Change Data Capture, optionally through a managed subscription) and receives and publishes a Platform Event; `--setup` enables Change Data Capture and deploys the event. `samples/Sussman.EntityFrameworkCore.Salesforce.WebApi.Sample` is a small ASP.NET Core API over Accounts and their Contacts: paging and search, an account with its contacts in one query, creates, updates checked for concurrency (409 on a conflicting change), deletes, a health check, the org check at startup, and Salesforce's failures as HTTP problems (409, 422 for a rejected record, 503 when the API allocation is used up). `samples/Sussman.Aspire.Salesforce.AppHost.Sample` runs it from a .NET Aspire AppHost, with the org as a resource.
