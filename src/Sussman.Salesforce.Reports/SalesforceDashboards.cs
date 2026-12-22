using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sussman.Salesforce.Reports;

/// <summary>A dashboard of the org (<c>analytics/dashboards</c>).</summary>
public sealed record SalesforceDashboardSummary(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("url")] string? Url = null);

/// <summary>How to refresh a dashboard.</summary>
public sealed record SalesforceDashboardRefreshOptions
{
    /// <summary>Wait for every component to finish refreshing (otherwise, return the data as of the request).</summary>
    public bool WaitForCompletion { get; init; } = true;

    /// <summary>The first wait between checks of the refresh (it doubles, up to ten times this).</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>How long to wait for the refresh.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(5);
}

/// <summary>A component's data status.</summary>
/// <param name="DataStatus"><c>DATA</c>, <c>NO_DATA</c>, <c>ERROR</c>, ...</param>
/// <param name="RefreshStatus"><c>IDLE</c> or <c>RUNNING</c>.</param>
/// <param name="RefreshDate">When the data was refreshed last.</param>
/// <param name="ErrorMessage">Why there's no data (e.g. the report type isn't accessible to the running user).</param>
public sealed record SalesforceDashboardComponentStatus(string? DataStatus, string? RefreshStatus, DateTimeOffset? RefreshDate, string? ErrorMessage);

/// <summary>A dashboard component: a chart, table or metric over a report.</summary>
public sealed record SalesforceDashboardComponent
{
    public required string Id { get; init; }

    public string? Header { get; init; }

    public string? Title { get; init; }

    public string? Footer { get; init; }

    /// <summary>What the component shows data from, e.g. <c>Report</c>.</summary>
    public string? Type { get; init; }

    public string? ReportId { get; init; }

    public SalesforceReportResult? Result { get; init; }

    public required SalesforceDashboardComponentStatus Status { get; init; }

    /// <summary>How it shows it, e.g. <c>Bar</c>, <c>Donut</c>, <c>Metric</c>, <c>FlexTable</c> (when given).</summary>
    public string? VisualizationType { get; init; }

    /// <summary>Where it sits, for a dashboard laid out on a grid.</summary>
    public SalesforceDashboardPosition? Position { get; init; }
}

/// <summary>How a dashboard component shows its report's data.</summary>
public enum SalesforceDashboardVisualization
{
    /// <summary>Horizontal bars, one per group.</summary>
    Bar,

    /// <summary>Vertical bars, one per group.</summary>
    Column,

    Donut,
    Funnel,
    Line,
    Pie,

    /// <summary>One value against a scale (no groupings).</summary>
    Gauge,

    /// <summary>One value (no groupings).</summary>
    Metric,

    /// <summary>Two aggregates against each other.</summary>
    Scatter,

    /// <summary>The groups' aggregates as rows.</summary>
    Table,

    /// <summary>A Lightning table of the report's columns.</summary>
    FlexTable
}

/// <summary>A dashboard component's grouping: a report grouping to chart by.</summary>
/// <param name="Name">The grouping's column, e.g. <c>INDUSTRY</c>.</param>
public sealed record SalesforceDashboardGrouping(string Name)
{
    /// <summary><c>Asc</c> or <c>Desc</c>.</summary>
    public string SortOrder { get; init; } = "Asc";

    /// <summary>Sort the groups by this aggregate's value (e.g. <c>RowCount</c>) instead of by their labels.</summary>
    public string? SortAggregate { get; init; }
}

/// <summary>Where a component sits in a dashboard's grid (columns and rows from 0).</summary>
public sealed record SalesforceDashboardPosition(int Column, int Row, int ColumnSpan, int RowSpan);

/// <summary>A dashboard component to save: a chart, table or metric over a report.</summary>
/// <param name="ReportId">The report it shows (a summary or matrix report for charts).</param>
public sealed record SalesforceDashboardComponentDefinition(string ReportId, SalesforceDashboardVisualization Visualization)
{
    public string? Header { get; init; }
    public string? Title { get; init; }
    public string? Footer { get; init; }

    /// <summary>The report aggregates it shows, e.g. <c>RowCount</c>, <c>s!AMOUNT</c>; a scatter chart takes two.</summary>
    public IReadOnlyList<string> Aggregates { get; init; } = ["RowCount"];

    /// <summary>The report groupings it charts by (none for a metric or gauge; at least one for a chart).</summary>
    public IReadOnlyList<SalesforceDashboardGrouping> Groupings { get; init; } = [];

    /// <summary>At most this many groups (for tables and charts).</summary>
    public int? MaxRows { get; init; }

    /// <summary>Where it sits; when no component has one, they're laid out in rows of three.</summary>
    public SalesforceDashboardPosition? Position { get; init; }
}

/// <summary>Changes to a dashboard for <see cref="ISalesforceReportsClient.UpdateDashboardAsync"/>: what isn't set stays as it is.</summary>
public sealed record SalesforceDashboardUpdate
{
    public string? Name { get; init; }
    public string? Description { get; init; }

    /// <summary>The dashboard's components, replacing the ones it has (an empty list removes them).</summary>
    public IReadOnlyList<SalesforceDashboardComponentDefinition>? Components { get; init; }

    /// <summary>The grid's width in columns.</summary>
    public int GridColumns { get; init; } = 12;

    /// <summary>The height of a grid row, in pixels.</summary>
    public int RowHeight { get; init; } = 36;

    // A component laid out automatically: a third of the grid wide, eight rows high.
    private const int AutoRowSpan = 8;

    /// <summary>The PATCH body: the API's flat dashboard metadata.</summary>
    internal Dictionary<string, object?> ToRequestBody()
    {
        var body = new Dictionary<string, object?>();
        if (Name != null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(Name, nameof(Name));
            body["name"] = Name;
        }

        if (Description != null)
        {
            body["description"] = Description;
        }

        if (Components != null)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(GridColumns, 1, nameof(GridColumns));
            ArgumentOutOfRangeException.ThrowIfLessThan(RowHeight, 1, nameof(RowHeight));
            body["components"] = Components.Select((c, i) => Component(c, i)).ToList();
            body["layout"] = new Dictionary<string, object?>
            {
                ["gridLayout"] = true,
                ["numColumns"] = GridColumns,
                ["rowHeight"] = RowHeight,
                ["components"] = Positions().Select(p => new Dictionary<string, int>
                {
                    ["column"] = p.Column, ["row"] = p.Row, ["colspan"] = p.ColumnSpan, ["rowspan"] = p.RowSpan
                }).ToList()
            };
        }

        return body.Count == 0 ? throw new ArgumentException("The update changes nothing: set a name, description or components.") : body;
    }

    private static Dictionary<string, object?> Component(SalesforceDashboardComponentDefinition component, int index)
    {
        ArgumentNullException.ThrowIfNull(component, $"{nameof(Components)}[{index}]");
        ArgumentException.ThrowIfNullOrWhiteSpace(component.ReportId, $"{nameof(Components)}[{index}].{nameof(component.ReportId)}");
        if (!Enum.IsDefined(component.Visualization))
        {
            throw new ArgumentOutOfRangeException($"{nameof(Components)}[{index}].{nameof(component.Visualization)}", component.Visualization, null);
        }

        if (component.Aggregates is not { Count: > 0 } || component.Aggregates.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException($"Component {index} ({component.Header ?? component.Visualization.ToString()}) needs at least one aggregate (e.g. RowCount).");
        }

        var groupings = component.Groupings ?? [];
        if (groupings.Any(g => g == null || string.IsNullOrWhiteSpace(g.Name)))
        {
            throw new ArgumentException($"Component {index} ({component.Header ?? component.Visualization.ToString()}) has a grouping without a name.");
        }

        // What Salesforce would reject after a request (it checks the rest).
        var label = component.Header ?? component.Visualization.ToString();
        if (groupings.Count == 0 && component.Visualization is SalesforceDashboardVisualization.Bar or SalesforceDashboardVisualization.Column
                or SalesforceDashboardVisualization.Donut or SalesforceDashboardVisualization.Funnel or SalesforceDashboardVisualization.Line
                or SalesforceDashboardVisualization.Pie)
        {
            throw new ArgumentException($"Component {index} ({label}) is a {component.Visualization} chart: it needs a grouping to chart by (one of the report's groupings).");
        }

        if (component.Visualization == SalesforceDashboardVisualization.Scatter && component.Aggregates.Count < 2)
        {
            throw new ArgumentException($"Component {index} ({label}) is a scatter chart: it needs two aggregates.");
        }

        var properties = new Dictionary<string, object?>
        {
            ["visualizationType"] = component.Visualization.ToString(),
            ["aggregates"] = component.Aggregates.Select(a => new Dictionary<string, string> { ["name"] = a }).ToList(),
            ["groupings"] = groupings.Select(g => new Dictionary<string, string?>
            {
                ["name"] = g.Name, ["sortOrder"] = SortOrder(g, index), ["sortAggregate"] = g.SortAggregate
            }).ToList(),
            ["useReportChart"] = false
        };
        if (component.MaxRows is { } maxRows)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(maxRows, 1, $"{nameof(Components)}[{index}].{nameof(component.MaxRows)}");
            properties["maxRows"] = maxRows;
        }

        return new Dictionary<string, object?>
        {
            ["type"] = "Report",
            ["reportId"] = component.ReportId,
            ["header"] = component.Header,
            ["title"] = component.Title,
            ["footer"] = component.Footer,
            ["properties"] = properties
        };
    }

    // The API takes exactly Asc or Desc (another spelling fails as unparseable JSON).
    private static string SortOrder(SalesforceDashboardGrouping grouping, int index)
        => string.Equals(grouping.SortOrder, "Asc", StringComparison.OrdinalIgnoreCase) ? "Asc"
            : string.Equals(grouping.SortOrder, "Desc", StringComparison.OrdinalIgnoreCase) ? "Desc"
            : throw new ArgumentException($"Component {index}'s grouping {grouping.Name} has the sort order '{grouping.SortOrder}': use Asc or Desc.");

    /// <summary>Each component's place: as given (all of them, inside the grid, not overlapping), or in rows of three.</summary>
    private List<SalesforceDashboardPosition> Positions()
    {
        var components = Components!;
        var positioned = components.Count(c => c.Position != null);
        if (positioned == 0)
        {
            var perRow = Math.Min(3, GridColumns);
            var width = GridColumns / perRow;
            return components.Select((_, i) => new SalesforceDashboardPosition(i % perRow * width, i / perRow * AutoRowSpan, width, AutoRowSpan)).ToList();
        }

        if (positioned < components.Count)
        {
            throw new ArgumentException("Either every component has a Position or none has (they're then laid out in rows of three).");
        }

        var positions = components.Select(c => c.Position!).ToList();
        for (var i = 0; i < positions.Count; i++)
        {
            var p = positions[i];
            if (p.Column < 0 || p.Row < 0 || p.ColumnSpan < 1 || p.RowSpan < 1 || p.ColumnSpan > GridColumns - p.Column)
            {
                throw new ArgumentException(
                    $"Component {i}'s position ({p}) is outside the grid: columns 0 to {GridColumns - 1}, spans of at least 1.");
            }

            var overlapping = positions.Take(i).Select((other, j) => (other, j)).FirstOrDefault(x =>
                (long)x.other.Column < (long)p.Column + p.ColumnSpan && (long)p.Column < (long)x.other.Column + x.other.ColumnSpan
                && (long)x.other.Row < (long)p.Row + p.RowSpan && (long)p.Row < (long)x.other.Row + x.other.RowSpan);
            if (overlapping.other != null)
            {
                throw new ArgumentException($"Components {overlapping.j} and {i} overlap ({overlapping.other} and {p}).");
            }
        }

        return positions;
    }
}

/// <summary>A dashboard with its components' latest data.</summary>
public sealed class SalesforceDashboardResult
{
    internal SalesforceDashboardResult(JsonElement body)
    {
        Raw = body;
        var metadata = body.TryGetProperty("dashboardMetadata", out var m) && m.ValueKind == JsonValueKind.Object ? m : body;
        Id = Text(metadata, "id") ?? "";
        Name = Text(metadata, "name");
        FolderId = Text(metadata, "folderId");
        RunningUser = metadata.TryGetProperty("runningUser", out var user) && user.ValueKind == JsonValueKind.Object ? Text(user, "displayName") : null;

        var data = body.TryGetProperty("componentData", out var d) && d.ValueKind == JsonValueKind.Array ? d.EnumerateArray().ToList() : [];

        // A grid layout's positions, in the components' order.
        var positions = metadata.TryGetProperty("layout", out var layout) && layout.ValueKind == JsonValueKind.Object
                                                                          && layout.TryGetProperty("gridLayout", out var grid) && grid.ValueKind == JsonValueKind.True
                                                                          && layout.TryGetProperty("components", out var cells) && cells.ValueKind == JsonValueKind.Array
            ? cells.EnumerateArray().Select(Position).ToList()
            : [];
        Components = (metadata.TryGetProperty("components", out var c) && c.ValueKind == JsonValueKind.Array ? c.EnumerateArray() : default)
            .Select((component, position) =>
            {
                var id = Text(component, "id") ?? "";

                // The component's data: by its index into componentData, or by its Id.
                var entry = component.TryGetProperty("componentData", out var index) && index.ValueKind == JsonValueKind.Number
                            && index.TryGetInt32(out var i) && i >= 0 && i < data.Count
                    ? data[i]
                    : data.FirstOrDefault(x => Text(x, "componentId") == id);
                var result = entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("reportResult", out var report)
                                                                     && report.ValueKind == JsonValueKind.Object
                    ? new SalesforceReportResult(report)
                    : null;
                var status = entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.Object
                    ? new SalesforceDashboardComponentStatus(Text(s, "componentDataStatus"), Text(s, "refreshStatus"), Date(s, "refreshDate"), Text(s, "errorMessage"))
                    : new SalesforceDashboardComponentStatus(null, null, null, null);
                return new SalesforceDashboardComponent
                {
                    Id = id,
                    Header = Text(component, "header"),
                    Title = Text(component, "title"),
                    Footer = Text(component, "footer"),
                    Type = Text(component, "type"),
                    ReportId = Text(component, "reportId"),
                    Result = result,
                    Status = status,
                    VisualizationType = component.TryGetProperty("properties", out var properties) ? Text(properties, "visualizationType") : null,
                    Position = position < positions.Count ? positions[position] : null
                };
            })
            .ToList();
    }

    public string Id { get; }

    public string? Name { get; }

    public string? FolderId { get; }

    /// <summary>Whose access the data is computed with.</summary>
    public string? RunningUser { get; }

    /// <summary>The components, in the dashboard's order.</summary>
    public IReadOnlyList<SalesforceDashboardComponent> Components { get; }

    /// <summary>The dashboard's JSON, for what isn't exposed above.</summary>
    public JsonElement Raw { get; }

    private static SalesforceDashboardPosition? Position(JsonElement cell)
    {
        int? Number(string name) => cell.ValueKind == JsonValueKind.Object && cell.TryGetProperty(name, out var value)
                                                                           && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : null;
        return Number("column") is { } column && Number("row") is { } row && Number("colspan") is { } columnSpan && Number("rowspan") is { } rowSpan
            ? new SalesforceDashboardPosition(column, row, columnSpan, rowSpan)
            : null;
    }

    internal static string? Text(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static DateTimeOffset? Date(JsonElement element, string name)
        => Text(element, name) is { } text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
            ? date
            : null;
}

public sealed partial class SalesforceReportsClient
{
    public async Task<IReadOnlyList<SalesforceDashboardSummary>> GetDashboardsAsync(CancellationToken cancellationToken = default)
        => await SendAsync(HttpMethod.Get, "analytics/dashboards", null, cancellationToken).ConfigureAwait(false) is { ValueKind: JsonValueKind.Array } list
            ? list.Deserialize(AsWritten.Info<List<SalesforceDashboardSummary>>()) ?? []
            : [];

    public Task<JsonElement> DescribeDashboardAsync(string dashboardId, CancellationToken cancellationToken = default)
        => SendAsync(HttpMethod.Get, $"analytics/dashboards/{SalesforceHttp.EscapeSegment(dashboardId)}/describe", null, cancellationToken);

    public async Task<SalesforceDashboardResult> GetDashboardAsync(string dashboardId, CancellationToken cancellationToken = default)
        => new(await SendAsync(HttpMethod.Get, $"analytics/dashboards/{SalesforceHttp.EscapeSegment(dashboardId)}", null, cancellationToken)
            .ConfigureAwait(false));

    public async Task<SalesforceDashboardResult> RefreshDashboardAsync(
        string dashboardId, SalesforceDashboardRefreshOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new SalesforceDashboardRefreshOptions();
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.PollInterval, TimeSpan.Zero, nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.Timeout, TimeSpan.Zero, nameof(options));
        var id = SalesforceHttp.EscapeSegment(dashboardId);

        // Each component's last refresh, to tell this refresh's results from earlier ones: Salesforce queues refreshes, so
        // right after the request every component can still be idle with its old data.
        var before = options.WaitForCompletion ? Statuses(await StatusAsync(id, cancellationToken).ConfigureAwait(false)) : [];

        // Refreshing runs every component's report again: not resent on its own.
        await SendAsync(HttpMethod.Put, $"analytics/dashboards/{id}", null, cancellationToken, noRetry: true).ConfigureAwait(false);
        if (options.WaitForCompletion)
        {
            var deadline = DateTimeOffset.UtcNow + options.Timeout;
            var delay = options.PollInterval;
            var sawRunning = false;
            while (true)
            {
                var statuses = Statuses(await SalesforceOperationTimeoutException.CheckAsync($"the refresh of dashboard {dashboardId}", dashboardId,
                    () => StatusAsync(id, cancellationToken)).ConfigureAwait(false));
                var running = statuses.Values.Any(s => s.Running);
                sawRunning |= running;

                // Done: nothing runs, and the refresh ran (seen running, or every component's refresh date moved on).
                if (!running && (sawRunning || statuses.Values.All(s => !before.TryGetValue(s.Id, out var earlier) || s.RefreshDate != earlier.RefreshDate)))
                {
                    break;
                }

                var remaining = deadline - DateTimeOffset.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    throw new SalesforceOperationTimeoutException(
                        $"The refresh of dashboard {dashboardId} didn't finish within {options.Timeout}. It goes on in Salesforce.", dashboardId);
                }

                await Task.Delay(delay < remaining ? delay : remaining, cancellationToken).ConfigureAwait(false);
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, options.PollInterval.Ticks * 10));
            }
        }

        return await GetDashboardAsync(dashboardId, cancellationToken).ConfigureAwait(false);
    }

    private Task<JsonElement> StatusAsync(string escapedId, CancellationToken cancellationToken)
        => SendAsync(HttpMethod.Get, $"analytics/dashboards/{escapedId}/status", null, cancellationToken);

    /// <summary>Each component's refresh: whether it's running, and when it last refreshed.</summary>
    private static Dictionary<string, (string Id, bool Running, string? RefreshDate)> Statuses(JsonElement status)
        => (status.ValueKind == JsonValueKind.Object && status.TryGetProperty("componentStatus", out var components) && components.ValueKind == JsonValueKind.Array
                ? components.EnumerateArray()
                : default)
            .Select(c => (Id: SalesforceDashboardResult.Text(c, "componentId") ?? "", Running: SalesforceDashboardResult.Text(c, "refreshStatus") == "RUNNING",
                RefreshDate: SalesforceDashboardResult.Text(c, "refreshDate")))
            .GroupBy(c => c.Id)
            .ToDictionary(g => g.Key, g => g.First());

    public async Task<string> CreateDashboardAsync(string name, string folderId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(folderId);
        var created = await SendAsync(HttpMethod.Post, "analytics/dashboards", new Dictionary<string, string> { ["name"] = name, ["folderId"] = folderId },
                cancellationToken, noRetry: true)
            .ConfigureAwait(false);
        return SalesforceDashboardResult.Text(created, "id")
               ?? (created.TryGetProperty("attributes", out var attributes) ? SalesforceDashboardResult.Text(attributes, "dashboardId") : null)
               ?? throw new SalesforceException("Salesforce didn't return the new dashboard's Id.");
    }

    public async Task<SalesforceDashboardResult> UpdateDashboardAsync(
        string dashboardId, SalesforceDashboardUpdate update, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dashboardId);
        ArgumentNullException.ThrowIfNull(update);
        var body = update.ToRequestBody();

        // Saving replaces the components (with new Ids): resending it after a lost response would do so again.
        return new SalesforceDashboardResult(await SendAsync(
                HttpMethod.Patch, $"analytics/dashboards/{SalesforceHttp.EscapeSegment(dashboardId)}", body, cancellationToken, noRetry: true)
            .ConfigureAwait(false));
    }

    public async Task DeleteDashboardAsync(string dashboardId, CancellationToken cancellationToken = default)
        => await SendAsync(HttpMethod.Delete, $"analytics/dashboards/{SalesforceHttp.EscapeSegment(dashboardId)}", null, cancellationToken)
            .ConfigureAwait(false);
}
