using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Salesforce.Analytics;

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
public sealed record SalesforceDashboardComponent(
    string Id, string? Header, string? Title, string? Footer, string? Type, string? ReportId,
    SalesforceReportResult? Result, SalesforceDashboardComponentStatus Status);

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
        Components = (metadata.TryGetProperty("components", out var c) && c.ValueKind == JsonValueKind.Array ? c.EnumerateArray() : default)
            .Select(component =>
            {
                var id = Text(component, "id") ?? "";

                // The component's data: by its index into componentData, or by its Id.
                var entry = component.TryGetProperty("componentData", out var index) && index.ValueKind == JsonValueKind.Number
                            && index.GetInt32() is var i && i >= 0 && i < data.Count
                    ? data[i]
                    : data.FirstOrDefault(x => Text(x, "componentId") == id);
                var result = entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("reportResult", out var report)
                                                                     && report.ValueKind == JsonValueKind.Object
                    ? new SalesforceReportResult(report)
                    : null;
                var status = entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.Object
                    ? new SalesforceDashboardComponentStatus(Text(s, "componentDataStatus"), Text(s, "refreshStatus"), Date(s, "refreshDate"), Text(s, "errorMessage"))
                    : new SalesforceDashboardComponentStatus(null, null, null, null);
                return new SalesforceDashboardComponent(
                    id, Text(component, "header"), Text(component, "title"), Text(component, "footer"), Text(component, "type"), Text(component, "reportId"),
                    result, status);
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
    public async Task<IReadOnlyList<SalesforceDashboardSummary>> ListDashboardsAsync(CancellationToken cancellationToken = default)
        => await SendAsync(HttpMethod.Get, "analytics/dashboards", null, cancellationToken).ConfigureAwait(false) is { ValueKind: JsonValueKind.Array } list
            ? list.Deserialize<List<SalesforceDashboardSummary>>() ?? []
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

        // Refreshing runs every component's report again: not resent on its own.
        await SendAsync(HttpMethod.Put, $"analytics/dashboards/{id}", null, cancellationToken, noRetry: true).ConfigureAwait(false);
        if (options.WaitForCompletion)
        {
            var deadline = DateTimeOffset.UtcNow + options.Timeout;
            var delay = options.PollInterval;
            while (true)
            {
                var status = await SendAsync(HttpMethod.Get, $"analytics/dashboards/{id}/status", null, cancellationToken).ConfigureAwait(false);
                var running = status.TryGetProperty("componentStatus", out var components) && components.ValueKind == JsonValueKind.Array
                              && components.EnumerateArray().Any(c => SalesforceDashboardResult.Text(c, "refreshStatus") == "RUNNING");
                if (!running)
                {
                    break;
                }

                var remaining = deadline - DateTimeOffset.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    throw new TimeoutException($"The refresh of dashboard {dashboardId} didn't finish within {options.Timeout}.");
                }

                await Task.Delay(delay < remaining ? delay : remaining, cancellationToken).ConfigureAwait(false);
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, options.PollInterval.Ticks * 10));
            }
        }

        return await GetDashboardAsync(dashboardId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> CreateDashboardAsync(string name, string folderId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(folderId);
        var created = await SendAsync(HttpMethod.Post, "analytics/dashboards", new Dictionary<string, string> { ["name"] = name, ["folderId"] = folderId },
                cancellationToken, noRetry: true)
            .ConfigureAwait(false);
        return SalesforceDashboardResult.Text(created, "id")
               ?? (created.TryGetProperty("attributes", out var attributes) ? SalesforceDashboardResult.Text(attributes, "dashboardId") : null)
               ?? throw new InvalidOperationException("Salesforce didn't return the new dashboard's Id.");
    }

    public async Task DeleteDashboardAsync(string dashboardId, CancellationToken cancellationToken = default)
        => await SendAsync(HttpMethod.Delete, $"analytics/dashboards/{SalesforceHttp.EscapeSegment(dashboardId)}", null, cancellationToken)
            .ConfigureAwait(false);
}
