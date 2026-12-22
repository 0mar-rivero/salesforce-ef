# Connections, retries and API limits

## Several orgs

An app can connect to several orgs (or one org as several integration users): register each connection beside the default one under a key, and resolve its clients by that key.

```csharp
builder.Services.AddSalesforceClient();                                   // the default connection (the Salesforce section)
builder.Services.AddKeyedSalesforce("eu", "Salesforce:Eu").AddRestClient().AddBulkClient();

builder.Services.AddDbContext<CrmContext>(o => o.UseSalesforce());                               // the default org
builder.Services.AddDbContext<EuCrmContext>(o => o.UseSalesforce(s => s.UseConnection("eu")));   // the EU org
builder.Services.AddHealthChecks().AddSalesforce().AddKeyedSalesforce("eu");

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

## Retries, timeouts and API limits

`SalesforceConfig.Resilience` controls the HTTP pipeline:

- **Retries:** queries (GET, and Composite requests made only of queries, such as `QueryBatchAsync`'s) are retried on transient failures (5xx, 408, 429, network errors) with exponential backoff, 3 attempts by default. A query of a batch that fails that way inside the Composite response is sent again on its own, also with retries disabled. Writes are **never** retried, because a lost response doesn't mean the write didn't happen.
- **Timeouts:** 2 minutes per attempt and 5 minutes overall by default, times the number of queries for a Composite request of several, including the response's body. Content read as it arrives (files, binary fields and bulk jobs' results) can take as long as it needs: for it, `Resilience.AttemptTimeout` is the longest time without receiving anything. Past them, a call throws a `TimeoutException` (see [Errors](errors.md)).
- **API limits:** the org's daily API usage from the `Sforce-Limit-Info` header is available from the `SalesforceApiLimits` service (`context.GetService<SalesforceApiLimits>()` when using `UseSalesforce(config)`). A warning is logged when usage crosses `ApiUsageWarningThreshold` (90% by default). `ISalesforceClient.GetLimitsAsync()` reads all of the org's limits.
- **An API budget:** with `ApiUsageLimit` (e.g. `0.95`, off by default), the app stops sending requests once the org's daily usage reaches that share of the limit, leaving the rest to other integrations and users: requests then fail with a `SalesforceApiException` (`API_BUDGET_EXCEEDED`, `SalesforceErrorCodes.ApiBudgetExceeded`, without an HTTP status) without being sent, and `SaveChanges` with a `DbUpdateException`. Only requests that start work are refused: a query's next pages, a Bulk API job's upload, polls and results, and a save's read-back of what it wrote go on. Usage is read from responses, so while requests are refused, every `ApiUsageRecheckInterval` (5 minutes) it's read again from the `limits` resource (which isn't counted), and requests go on once it's below the limit. A warning is logged when requests start being refused, and an information message when they're sent again.

## Your own clients of other Salesforce APIs

`AddApiClient` registers a client of your own on the connection: its `HttpClient` has the org's address (`/services/data/v67.0/`), authentication, retries, timeouts and API limits.

```csharp
builder.Services.AddSalesforce()
    .AddApiClient<ConnectClient>((http, sp) => new ConnectClient(http));
```

`SalesforceRequestOptions` tells the pipeline what it can't see. Set them on a request, e.g. `request.Options.Set(SalesforceRequestOptions.NotReplayable, true)`:

- **`NotReplayable`:** the content is a stream that can be sent only once. Without it, a request rejected for an expired token is sent again with a new one, which fails with an `InvalidOperationException` if the stream can't be read again. With it, your client gets the 401 response, and the next request gets a new token: open the stream again and resend. The request's time limit is `UploadTimeout`.
- **`NoRetry`:** a GET that has effects, so it isn't retried after a timeout or a transient error. Writes never are.
- **`UserContext`:** the user the request acts for (`ISalesforceUserContext`).
