# Running reports (Reports API)

`Sussman.Salesforce.Reports` runs the org's reports, so numbers match what users see in Salesforce:

```csharp
using Sussman.Salesforce.Reports;

var reports = services.GetRequiredService<ISalesforceReportsClient>();   // AddSalesforce().AddReportsClient()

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

`GetDashboardAsync` reads the data as of the last refresh, `GetDashboardsAsync` the recently viewed dashboards, and `CreateDashboardAsync` (a name and a dashboard folder) and `DeleteDashboardAsync` manage them. `CreateReportAsync` takes a `SalesforceReportMetadata`, or a report's metadata as a `JsonElement` (`reportFormat`, `reportType`, `detailColumns`, `reportFilters`, ...), and `DeleteReportAsync` removes it. A run returns up to 2,000 detail rows (`HasExceededRowLimit` says when there were more); query the records with SOQL or the Bulk API for all of them.
