# .NET Aspire

In an Aspire AppHost, the org is a resource whose connection projects reference. Add `Sussman.Aspire.Hosting.Salesforce` to the AppHost; `AddDotnetProject` is Aspire's own, in the `Aspire.Hosting.Dotnet` package:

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
