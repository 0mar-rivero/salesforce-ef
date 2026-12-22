# Logging, tracing and health checks

## Logging and diagnostics

The provider logs through EF Core's logging (`LogTo`, `ILoggerFactory`, diagnostic listeners):

| Event | Level | |
| --- | --- | --- |
| `SalesforceEventId.ExecutedQuery` | Information | SOQL text and duration. Values appear as `:parameter` placeholders unless `EnableSensitiveDataLogging()` is on |
| `SalesforceEventId.ExecutedNextRecords` | Debug | Each further page of a large result |
| `SalesforceEventId.ExecutedSave` | Information | Each composite request: operations, objects and fields (record Ids only with sensitive data logging) |
| `SalesforceEventId.SaveSpansMultipleRequests` | Warning | A save that isn't fully atomic (see [Saving](saving.md)) |

Failed queries are logged with EF Core's standard `CoreEventId.QueryIterationFailed`.

### Tracing and metrics

The clients (`AddSalesforce()` or `UseSalesforce(config)`) trace every API call and records metrics, for OpenTelemetry or any `ActivityListener`/`MeterListener`:

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(t => t.AddSource(SalesforceTelemetry.ActivitySourceName))
    .WithMetrics(m => m.AddMeter(SalesforceTelemetry.MeterName));
```

The activity source and the meter are both named `Sussman.Salesforce`, for collectors and dashboards that filter by name.

- **Traces:** an activity per call, named after its operation and object (`query`, `search`, `describe Account`, `sobjects Account`, `composite`, `composite.sobjects`), with `db.system.name` (`salesforce`), `db.operation.name`, `db.collection.name`, `server.address`, `http.request.method`, `http.response.status_code` and, on failure, `error.type` (`System.TimeoutException` for a timeout). Retries and token requests happen inside it. The SOQL/SOSL text (`db.query.text`) is only recorded with `Telemetry.RecordQueryText = true`, since it contains the filtered values.
- **Metrics:** `salesforce.client.request.duration` (seconds, by operation and status), and the org's daily API usage as last reported by Salesforce: `salesforce.client.api.usage` and `salesforce.client.api.limit`.

## Health checks

`AddSalesforce()` adds an ASP.NET Core health check for the connection registered with `AddSalesforce().AddRestClient()`. It reads the org's limits (which doesn't count against the API request limit): unhealthy (or the `failureStatus` you pass) when Salesforce is unreachable or rejects the credentials, degraded when daily API usage has reached `ApiUsageWarningThreshold`, healthy otherwise, with the usage in the result's data.

```csharp
builder.Services.AddHealthChecks().AddSalesforce(tags: ["ready"]);
```
