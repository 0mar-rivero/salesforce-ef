using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Sussman.Salesforce.Reports;

namespace Sussman.Salesforce.Tests;

/// <summary>The Reports API client, over a stub handler.</summary>
public class ReportsTests
{
    private const string BaseAddress = "https://example.my.salesforce.com/services/data/v67.0/";

    private readonly List<(HttpMethod Method, string Url, string? Body)> _requests = [];
    private Func<HttpRequestMessage, HttpResponseMessage> _respond = _ => Json("{}");

    private SalesforceReportsClient CreateClient()
        => new(new HttpClient(new StubHandler(async request =>
        {
            _requests.Add((request.Method, request.RequestUri!.PathAndQuery, request.Content == null ? null : await request.Content.ReadAsStringAsync()));
            return _respond(request);
        })) { BaseAddress = new Uri(BaseAddress) });

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private const string TabularRun = """
        {"attributes":{"reportId":"00O1","type":"Report"},"allData":true,"hasExceededTabularRowLimit":false,
         "reportMetadata":{"id":"00O1","name":"Accounts","detailColumns":["ACCOUNT.NAME","TYPE","SALES","CREATED_DATE","EMPLOYEES"],"aggregates":["RowCount","s!SALES"]},
         "reportExtendedMetadata":{"detailColumnInfo":{
           "ACCOUNT.NAME":{"label":"Account Name","dataType":"string","entityColumnName":"Account.Name","isLookup":true},
           "TYPE":{"label":"Type","dataType":"picklist","entityColumnName":"Account.Type"},
           "SALES":{"label":"Annual Revenue","dataType":"currency","entityColumnName":"Account.AnnualRevenue"},
           "CREATED_DATE":{"label":"Created Date","dataType":"date","entityColumnName":"Account.CreatedDate"},
           "EMPLOYEES":{"label":"Employees","dataType":"int","entityColumnName":"Account.NumberOfEmployees"}}},
         "factMap":{"T!T":{"aggregates":[{"label":"2","value":2},{"label":"$1,500.50","value":{"amount":1500.5,"currency":"USD"}}],
           "rows":[
             {"dataCells":[{"label":"Acme","value":"001A"},{"label":"Customer - Direct","value":"Customer - Direct"},{"label":"$1,000.00","value":{"amount":1000,"currency":"USD"}},{"label":"12/1/2026","value":"2026-12-01"},{"label":"10","value":10}]},
             {"dataCells":[{"label":"Globex","value":"001B"},{"label":"-","value":null},{"label":"$500.50","value":{"amount":500.5,"currency":"USD"}},{"label":"12/2/2026","value":"2026-12-02"},{"label":"-","value":null}]}]}},
         "groupingsDown":{"groupings":[]}}
        """;

    private sealed class AccountRow
    {
        public string? AccountName { get; set; }

        [SalesforceReportColumn("TYPE")]
        public AccountType? Kind { get; set; }

        [SalesforceReportColumn("Annual Revenue")]
        public decimal Revenue { get; set; }

        public DateOnly CreatedDate { get; set; }

        public int? Employees { get; set; }

        public string? Unmapped { get; set; }
    }

    private enum AccountType
    {
        Prospect,
        CustomerDirect
    }

    [Fact]
    public async Task Runs_read_columns_rows_and_aggregates_and_map_rows_onto_classes()
    {
        _respond = _ => Json(TabularRun);

        var result = await CreateClient().RunReportAsync("00O1");

        Assert.Equal("/services/data/v67.0/analytics/reports/00O1?includeDetails=true", _requests.Single().Url);
        Assert.Equal(HttpMethod.Get, _requests.Single().Method);
        Assert.Equal("Accounts", result.Name);
        Assert.Equal(["ACCOUNT.NAME", "TYPE", "SALES", "CREATED_DATE", "EMPLOYEES"], result.Columns.Select(c => c.Name));
        Assert.Equal("Account.AnnualRevenue", result.Columns[2].Field);
        Assert.Equal(2, result.Aggregates[0].As<int>());
        Assert.Equal(1500.5m, result.Aggregates[result.AggregateNames.ToList().IndexOf("s!SALES")].As<decimal>());
        Assert.Equal("Acme", result.Rows[0].Cells[result.ColumnIndex("Account Name")].Label);
        Assert.True(result.AllRows);

        var rows = result.RowsAs<AccountRow>();
        Assert.Equal("Acme", rows[0].AccountName);
        Assert.Equal(AccountType.CustomerDirect, rows[0].Kind);
        Assert.Equal(1000m, rows[0].Revenue);
        Assert.Equal(new DateOnly(2026, 12, 1), rows[0].CreatedDate);
        Assert.Equal(10, rows[0].Employees);
        Assert.Null(rows[1].Kind);
        Assert.Null(rows[1].Employees);
        Assert.Null(rows[0].Unmapped);
        Assert.Throws<KeyNotFoundException>(() => result.ColumnIndex("Nope"));
    }

    [Fact]
    public async Task Summary_reports_read_their_groups()
    {
        _respond = _ => Json("""
            {"reportMetadata":{"id":"00O2","detailColumns":["ACCOUNT.NAME"],"aggregates":["RowCount"]},"reportExtendedMetadata":{},
             "factMap":{"T!T":{"aggregates":[{"label":"3","value":3}]},
               "0!T":{"aggregates":[{"label":"2","value":2}],"rows":[{"dataCells":[{"label":"A","value":"001A"}]},{"dataCells":[{"label":"B","value":"001B"}]}]},
               "0_0!T":{"aggregates":[{"label":"1","value":1}],"rows":[{"dataCells":[{"label":"A","value":"001A"}]}]},
               "1!T":{"aggregates":[{"label":"1","value":1}],"rows":[{"dataCells":[{"label":"C","value":"001C"}]}]}},
             "groupingsDown":{"groupings":[
               {"key":"0","label":"Energy","value":"Energy","groupings":[{"key":"0_0","label":"Hot","value":"Hot","groupings":[]}]},
               {"key":"1","label":"Media","value":"Media","groupings":[]}]}}
            """);

        var result = await CreateClient().RunReportAsync("00O2");

        Assert.Equal(["Energy", "Media"], result.Groupings.Select(g => g.Label));
        Assert.Equal(2, result.Groupings[0].Aggregates[0].As<int>());
        Assert.Equal(2, result.Groupings[0].Rows.Count);
        Assert.Equal("Hot", result.Groupings[0].Groupings.Single().Label);
        Assert.Equal(1, result.Groupings[0].Groupings.Single().Aggregates[0].As<int>());
        Assert.Equal(3, result.Aggregates[0].As<int>());

        // The rows are the innermost groups' (T!T has none in a summary report).
        Assert.Equal(["A", "C"], result.Rows.Select(r => r.Cells[0].Label));
    }

    [Fact]
    public async Task Run_filters_keep_the_report_s_own_filter_logic()
    {
        _respond = request => request.Method == HttpMethod.Get
            ? Json("""{"reportMetadata":{"id":"00O1","reportBooleanFilter":"1 OR 2","reportFilters":[{"column":"TYPE","operator":"equals","value":"A"},{"column":"TYPE","operator":"equals","value":"B"}]}}""")
            : Json(TabularRun);

        await CreateClient().RunReportAsync("00O1", new SalesforceReportRunOptions { Filters = [new("ACCOUNT.NAME", "startsWith", "Ac"), new("INDUSTRY", "equals", "Media")] });

        var metadata = JsonDocument.Parse(_requests[1].Body!).RootElement.GetProperty("reportMetadata");
        Assert.Equal("(1 OR 2) AND 3 AND 4", metadata.GetProperty("reportBooleanFilter").GetString());
    }

    private sealed class OddRow
    {
        [SalesforceReportColumn("ACCOUNT.NAME")]
        public Guid Key { get; set; }
    }

    private sealed class TextRow
    {
        [SalesforceReportColumn("TYPE")]
        public string? Type { get; set; }

        [SalesforceReportColumn("EMPLOYEES")]
        public int? Employees { get; set; }
    }

    [Fact]
    public async Task Rows_keep_text_as_written_skip_missing_cells_and_explain_bad_conversions()
    {
        _respond = _ => Json(TabularRun
            .Replace("""{"label":"Customer - Direct","value":"Customer - Direct"}""", """{"label":"-","value":"-"}""")
            .Replace(""",{"label":"12/2/2026","value":"2026-12-02"},{"label":"-","value":null}]""", "]"));
        var result = await CreateClient().RunReportAsync("00O1");

        var rows = result.RowsAs<TextRow>();
        Assert.Equal("-", rows[0].Type);
        Assert.Equal(10, rows[0].Employees);
        Assert.Null(rows[1].Employees);

        var exception = Assert.Throws<InvalidOperationException>(() => result.RowsAs<OddRow>());
        Assert.Contains("can't be read as Guid (OddRow.Key)", exception.Message);
    }

    [Fact]
    public async Task Asynchronous_runs_check_once_more_at_the_deadline()
    {
        var checks = 0;
        _respond = request => request.Method == HttpMethod.Post
            ? Json("""{"id":"0LG1"}""")
            : ++checks < 2
                ? Json("""{"attributes":{"id":"0LG1","status":"Running"}}""")
                : Json(TabularRun.Replace("\"type\":\"Report\"", "\"type\":\"Report\",\"status\":\"Success\""));

        var result = await CreateClient().RunReportAsync("00O1", new SalesforceReportRunOptions
        {
            Asynchronous = true, PollInterval = TimeSpan.FromHours(1), Timeout = TimeSpan.FromMilliseconds(200)
        });

        Assert.Equal(2, result.Rows.Count);
    }

    [Fact]
    public async Task Bad_options_and_empty_responses_fail_clearly()
    {
        _respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("") };
        var reports = CreateClient();

        Assert.Empty(await reports.GetReportsAsync());
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => reports.CreateReportAsync(Element("""{"name":"x"}""")));
        Assert.Contains("was empty", exception.Message);
        await Assert.ThrowsAsync<ArgumentNullException>(() => reports.RunReportAsync("00O1", new SalesforceReportRunOptions { Filters = null! }));
        await Assert.ThrowsAsync<ArgumentException>(() => reports.CreateReportAsync(default(JsonElement)));
        await Assert.ThrowsAsync<ArgumentNullException>(() => reports.CreateReportAsync(null!));
    }

    [Fact]
    public async Task Filters_are_sent_after_many_runs()
    {
        // See SalesforceClientTests.An_app_s_own_types_are_serialized_after_many_requests: here, the package's own types.
        _respond = request => request.Method == HttpMethod.Get
            ? Json("""{"reportMetadata":{"id":"00O1","reportFilters":[{"column":"TYPE","operator":"equals","value":"Customer"}]}}""")
            : Json(TabularRun);
        var reports = CreateClient();

        for (var i = 0; i < 40; i++)
        {
            await reports.RunReportAsync("00O1", new SalesforceReportRunOptions { Filters = [new("ACCOUNT.NAME", "equals", "A" + i)] });
        }

        Assert.Equal("A39", JsonDocument.Parse(_requests[^1].Body!).RootElement.GetProperty("reportMetadata").GetProperty("reportFilters")[1].GetProperty("value").GetString());
    }

    [Fact]
    public async Task Filters_are_added_to_the_report_s_own_and_posted()
    {
        _respond = request => request.Method == HttpMethod.Get
            ? Json("""{"reportMetadata":{"id":"00O1","name":"Accounts","reportFilters":[{"column":"TYPE","operator":"equals","value":"Customer"}]}}""")
            : Json(TabularRun);

        await CreateClient().RunReportAsync("00O1", new SalesforceReportRunOptions
        {
            IncludeDetails = false,
            Filters = [new("ACCOUNT.NAME", "startsWith", "Ac")],
            BooleanFilter = "1 AND 2"
        });

        Assert.Equal("/services/data/v67.0/analytics/reports/00O1/describe", _requests[0].Url);
        Assert.Equal((HttpMethod.Post, "/services/data/v67.0/analytics/reports/00O1?includeDetails=false"), (_requests[1].Method, _requests[1].Url));
        var metadata = JsonDocument.Parse(_requests[1].Body!).RootElement.GetProperty("reportMetadata");
        Assert.Equal(["TYPE", "ACCOUNT.NAME"], metadata.GetProperty("reportFilters").EnumerateArray().Select(f => f.GetProperty("column").GetString()));
        Assert.Equal("startsWith", metadata.GetProperty("reportFilters")[1].GetProperty("operator").GetString());
        Assert.Equal("1 AND 2", metadata.GetProperty("reportBooleanFilter").GetString());
        Assert.Equal("Accounts", metadata.GetProperty("name").GetString());
    }

    [Fact]
    public async Task Asynchronous_runs_wait_for_the_instance()
    {
        var checks = 0;
        _respond = request => request.Method == HttpMethod.Post
            ? Json("""{"id":"0LG1","status":"New"}""")
            : ++checks < 3
                ? Json("""{"attributes":{"id":"0LG1","status":"Running"}}""")
                : Json(TabularRun.Replace("\"type\":\"Report\"", "\"type\":\"Report\",\"status\":\"Success\""));

        var result = await CreateClient().RunReportAsync("00O1", new SalesforceReportRunOptions { Asynchronous = true, PollInterval = TimeSpan.FromMilliseconds(1) });

        Assert.Equal(2, result.Rows.Count);
        Assert.Equal("/services/data/v67.0/analytics/reports/00O1/instances?includeDetails=true", _requests[0].Url);
        Assert.All(_requests.Skip(1), r => Assert.Equal("/services/data/v67.0/analytics/reports/00O1/instances/0LG1", r.Url));
        Assert.Equal(4, _requests.Count);
    }

    [Fact]
    public async Task Failed_asynchronous_runs_say_why()
    {
        _respond = request => request.Method == HttpMethod.Post
            ? Json("""{"id":"0LG1"}""")
            : Json("""{"attributes":{"id":"0LG1","status":"Error","errorMessage":"Too many rows"}}""");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateClient().RunReportAsync("00O1", new SalesforceReportRunOptions { Asynchronous = true, PollInterval = TimeSpan.FromMilliseconds(1) }));

        Assert.Contains("Too many rows", exception.Message);
    }

    [Fact]
    public async Task Reports_are_listed_created_and_deleted()
    {
        _respond = request => request.Method == HttpMethod.Delete ? new HttpResponseMessage(HttpStatusCode.NoContent)
            : request.Method == HttpMethod.Post ? Json("""{"reportMetadata":{"id":"00O9","name":"New"}}""")
            : Json("""[{"id":"00O1","name":"Accounts","url":"/services/data/v67.0/analytics/reports/00O1"}]""");
        var reports = CreateClient();

        var list = await reports.GetReportsAsync();
        var id = await reports.CreateReportAsync(Element(
            """{"name":"New","reportFormat":"TABULAR","reportType":{"type":"AccountList"},"detailColumns":["ACCOUNT.NAME"]}"""));
        await reports.DeleteReportAsync(id);

        Assert.Equal("Accounts", list.Single().Name);
        Assert.Equal("00O9", id);
        Assert.Equal("""{"reportMetadata":{"name":"New","reportFormat":"TABULAR","reportType":{"type":"AccountList"},"detailColumns":["ACCOUNT.NAME"]}}""", _requests[1].Body);
        Assert.Equal((HttpMethod.Delete, "/services/data/v67.0/analytics/reports/00O9"), (_requests[2].Method, _requests[2].Url));
    }

    [Fact]
    public async Task A_report_is_created_from_what_describing_one_returns()
    {
        _respond = request => request.Method == HttpMethod.Post
            ? Json("""{"reportMetadata":{"id":"00O9","name":"New"}}""")
            : Json("""{"reportExtendedMetadata":{},"reportMetadata":{"name":"New","reportFormat":"TABULAR"},"reportTypeMetadata":{}}""");
        var reports = CreateClient();

        var id = await reports.CreateReportAsync(await reports.DescribeReportAsync("00O1"));

        Assert.Equal("00O9", id);
        Assert.Equal("""{"reportMetadata":{"name":"New","reportFormat":"TABULAR"}}""", _requests[1].Body);
    }

    private static JsonElement Element(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private const string DashboardResult = """
        {"attributes":{"dashboardId":"01Z1","type":"Dashboard"},
         "componentData":[
           {"componentId":"01a2","reportResult":null,"status":{"componentDataStatus":"NO_DATA","errorMessage":"The source report is based on a report type that is inaccessible.","refreshDate":null,"refreshStatus":"IDLE"}},
           {"componentId":"01a1","reportResult":{"reportMetadata":{"id":"00O1","name":"Accounts","detailColumns":[],"aggregates":["RowCount"]},
              "factMap":{"T!T":{"aggregates":[{"label":"7","value":7}]}}},
            "status":{"componentDataStatus":"DATA","refreshDate":"2026-12-13T10:00:00Z","refreshStatus":"IDLE"}}],
         "dashboardMetadata":{"id":"01Z1","name":"Pipeline","folderId":"00l1","runningUser":{"displayName":"Ann","id":"005A"},
           "components":[
             {"componentData":1,"header":"Accounts","id":"01a1","reportId":"00O1","type":"Report"},
             {"componentData":0,"header":"Exercises","id":"01a2","reportId":"00O2","type":"Report"}]}}
        """;

    [Fact]
    public async Task Dashboards_read_each_component_s_data_and_status()
    {
        _respond = _ => Json(DashboardResult);

        var dashboard = await CreateClient().GetDashboardAsync("01Z1");

        Assert.Equal("/services/data/v67.0/analytics/dashboards/01Z1", _requests.Single().Url);
        Assert.Equal(("Pipeline", "00l1", "Ann"), (dashboard.Name, dashboard.FolderId, dashboard.RunningUser));
        Assert.Equal(["Accounts", "Exercises"], dashboard.Components.Select(c => c.Header));
        var accounts = dashboard.Components[0];
        Assert.Equal(7, accounts.Result!.Aggregates.Single().As<int>());
        Assert.Equal(("DATA", new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero)), (accounts.Status.DataStatus, accounts.Status.RefreshDate));
        Assert.Null(dashboard.Components[1].Result);
        Assert.Contains("inaccessible", dashboard.Components[1].Status.ErrorMessage);
    }

    [Fact]
    public async Task Refreshes_wait_until_no_component_is_running()
    {
        // The first check (before the refresh) and one after it still show the old refresh, idle: not done yet.
        var checks = 0;
        _respond = request => request.Method == HttpMethod.Put
            ? Json("""{"statusUrl":"/services/data/v67.0/analytics/dashboards/01Z1/status"}""", HttpStatusCode.Created)
            : request.RequestUri!.AbsolutePath.EndsWith("/status", StringComparison.Ordinal)
                ? Json(++checks switch
                {
                    <= 2 => """{"componentStatus":[{"componentId":"01a1","refreshStatus":"IDLE","refreshDate":"2026-12-01T00:00:00Z"}]}""",
                    3 => """{"componentStatus":[{"componentId":"01a1","refreshStatus":"RUNNING","refreshDate":"2026-12-01T00:00:00Z"}]}""",
                    _ => """{"componentStatus":[{"componentId":"01a1","refreshStatus":"IDLE","refreshDate":"2026-12-13T10:00:00Z"}]}"""
                })
                : Json(DashboardResult);

        var dashboard = await CreateClient().RefreshDashboardAsync("01Z1", new SalesforceDashboardRefreshOptions { PollInterval = TimeSpan.FromMilliseconds(1) });

        Assert.Equal(2, dashboard.Components.Count);
        Assert.Equal([HttpMethod.Get, HttpMethod.Put], _requests.Take(2).Select(r => r.Method));
        Assert.Equal(4, checks);
        Assert.Equal("/services/data/v67.0/analytics/dashboards/01Z1", _requests.Last().Url);
    }

    [Fact]
    public async Task A_refresh_without_a_running_status_waits_for_new_refresh_dates()
    {
        var checks = 0;
        _respond = request => request.Method == HttpMethod.Put
            ? Json("""{"statusUrl":"x"}""", HttpStatusCode.Created)
            : request.RequestUri!.AbsolutePath.EndsWith("/status", StringComparison.Ordinal)
                ? Json(++checks <= 2
                    ? """{"componentStatus":[{"componentId":"01a1","refreshStatus":"IDLE","refreshDate":"2026-12-01T00:00:00Z"}]}"""
                    : """{"componentStatus":[{"componentId":"01a1","refreshStatus":"IDLE","refreshDate":"2026-12-13T10:00:00Z"}]}""")
                : Json(DashboardResult);

        await CreateClient().RefreshDashboardAsync("01Z1", new SalesforceDashboardRefreshOptions { PollInterval = TimeSpan.FromMilliseconds(1) });

        Assert.Equal(3, checks);
    }

    [Fact]
    public async Task Component_results_with_null_parts_and_odd_indexes_are_read()
    {
        _respond = _ => Json("""
            {"componentData":[{"componentId":"01a1","reportResult":{"groupingsDown":null,"factMap":{"T!T":null},"allData":null},"status":null}],
             "dashboardMetadata":{"id":"01Z1","components":[
               {"componentData":1.5,"id":"01a1","header":"Odd","type":"Report","properties":{"visualizationType":"Donut"}}]}}
            """);

        var component = (await CreateClient().GetDashboardAsync("01Z1")).Components.Single();

        Assert.NotNull(component.Result);
        Assert.Empty(component.Result!.Aggregates);
        Assert.False(component.Result.AllRows);
        Assert.Equal("Donut", component.VisualizationType);
    }

    [Fact]
    public async Task Dashboards_are_listed_created_and_deleted()
    {
        _respond = request => request.Method == HttpMethod.Delete ? new HttpResponseMessage(HttpStatusCode.NoContent)
            : request.Method == HttpMethod.Post ? Json("""{"attributes":{"dashboardId":"01Z9"},"id":"01Z9","name":"New","components":[]}""")
            : Json("""[{"id":"01Z1","name":"Pipeline","statusUrl":"/services/data/v67.0/analytics/dashboards/01Z1/status"}]""");
        var reports = CreateClient();

        Assert.Equal("Pipeline", (await reports.GetDashboardsAsync()).Single().Name);
        Assert.Equal("01Z9", await reports.CreateDashboardAsync("New", "00l1"));
        await reports.DeleteDashboardAsync("01Z9");

        Assert.Equal("""{"name":"New","folderId":"00l1"}""", _requests[1].Body);
        Assert.Equal((HttpMethod.Delete, "/services/data/v67.0/analytics/dashboards/01Z9"), (_requests[2].Method, _requests[2].Url));
    }

    private const string SavedDashboard = """
        {"attributes":{"dashboardId":"01Z1","type":"Dashboard"},"id":"01Z1","name":"Pipeline",
         "components":[{"componentData":0,"header":"By industry","id":"01a1","properties":{"visualizationType":"Bar"},"reportId":"00O1","type":"Report"},
                       {"componentData":1,"header":"Total","id":"01a2","properties":{"visualizationType":"Metric"},"reportId":"00O1","type":"Report"}],
         "layout":{"components":[{"colspan":4,"column":0,"row":0,"rowspan":8},{"colspan":4,"column":4,"row":0,"rowspan":8}],"gridLayout":true,"numColumns":12,"rowHeight":36}}
        """;

    [Fact]
    public async Task Dashboard_components_are_saved_on_a_grid_in_rows_of_three()
    {
        _respond = _ => Json(SavedDashboard);

        var dashboard = await CreateClient().UpdateDashboardAsync("01Z1", new SalesforceDashboardUpdate
        {
            Name = "Pipeline",
            Components =
            [
                new("00O1", SalesforceDashboardVisualization.Bar)
                {
                    Header = "By industry", Groupings = [new("INDUSTRY") { SortOrder = "desc", SortAggregate = "RowCount" }], MaxRows = 10
                },
                new("00O1", SalesforceDashboardVisualization.Metric) { Header = "Total" }
            ]
        });

        var request = _requests.Single();
        Assert.Equal((new HttpMethod("PATCH"), "/services/data/v67.0/analytics/dashboards/01Z1"), (request.Method, request.Url));
        Assert.Equal(
            """{"name":"Pipeline","components":[{"type":"Report","reportId":"00O1","header":"By industry","title":null,"footer":null,"properties":{"visualizationType":"Bar","aggregates":[{"name":"RowCount"}],"groupings":[{"name":"INDUSTRY","sortOrder":"Desc","sortAggregate":"RowCount"}],"useReportChart":false,"maxRows":10}},{"type":"Report","reportId":"00O1","header":"Total","title":null,"footer":null,"properties":{"visualizationType":"Metric","aggregates":[{"name":"RowCount"}],"groupings":[],"useReportChart":false}}],"layout":{"gridLayout":true,"numColumns":12,"rowHeight":36,"components":[{"column":0,"row":0,"colspan":4,"rowspan":8},{"column":4,"row":0,"colspan":4,"rowspan":8}]}}""",
            request.Body);

        // The saved components, with their new Ids and places.
        Assert.Equal(["01a1", "01a2"], dashboard.Components.Select(c => c.Id));
        Assert.Equal(new SalesforceDashboardPosition(4, 0, 4, 8), dashboard.Components[1].Position);
    }

    [Fact]
    public async Task Dashboard_positions_are_sent_as_given_and_checked()
    {
        _respond = _ => Json(SavedDashboard);
        var reports = CreateClient();
        SalesforceDashboardComponentDefinition At(int column, int row, int width = 6, int height = 4)
            => new("00O1", SalesforceDashboardVisualization.Donut) { Groupings = [new("TYPE")], Position = new(column, row, width, height) };

        await reports.UpdateDashboardAsync("01Z1", new SalesforceDashboardUpdate { Components = [At(0, 0), At(6, 0), At(0, 4, 12)] });
        Assert.Contains("\"components\":[{\"column\":0,\"row\":0,\"colspan\":6,\"rowspan\":4},{\"column\":6,\"row\":0,\"colspan\":6,\"rowspan\":4},{\"column\":0,\"row\":4,\"colspan\":12,\"rowspan\":4}]", _requests.Single().Body);

        // Nothing is sent for a layout that can't be saved, or an update without changes.
        Assert.Contains("overlap", (await Assert.ThrowsAsync<ArgumentException>(() =>
            reports.UpdateDashboardAsync("01Z1", new SalesforceDashboardUpdate { Components = [At(0, 0), At(3, 2)] }))).Message);
        Assert.Contains("outside the grid", (await Assert.ThrowsAsync<ArgumentException>(() =>
            reports.UpdateDashboardAsync("01Z1", new SalesforceDashboardUpdate { Components = [At(8, 0)] }))).Message);
        Assert.Contains("every component has a Position or none", (await Assert.ThrowsAsync<ArgumentException>(() =>
            reports.UpdateDashboardAsync("01Z1", new SalesforceDashboardUpdate { Components = [At(0, 0), new("00O1", SalesforceDashboardVisualization.Metric)] }))).Message);
        Assert.Contains("use Asc or Desc", (await Assert.ThrowsAsync<ArgumentException>(() =>
            reports.UpdateDashboardAsync("01Z1", new SalesforceDashboardUpdate
            {
                Components = [new("00O1", SalesforceDashboardVisualization.Bar) { Groupings = [new("TYPE") { SortOrder = "Up" }] }]
            }))).Message);
        Assert.Contains("needs at least one aggregate", (await Assert.ThrowsAsync<ArgumentException>(() =>
            reports.UpdateDashboardAsync("01Z1", new SalesforceDashboardUpdate { Components = [new("00O1", SalesforceDashboardVisualization.Metric) { Aggregates = [] }] }))).Message);
        await Assert.ThrowsAsync<ArgumentException>(() => reports.UpdateDashboardAsync("01Z1", new SalesforceDashboardUpdate()));
        Assert.Single(_requests);
    }

    [Fact]
    public async Task Dashboard_save_errors_read_the_nested_details()
    {
        _respond = _ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("""
                [{"dashboardErrors":{"components":{"0":{"properties":{"groupings":{"groupingsLevel":"Dashboard component groupings can't be missing."}}}}},"errorCode":"BAD_REQUEST","message":null}]
                """, Encoding.UTF8, "application/json")
        };

        var error = await Assert.ThrowsAsync<SalesforceApiException>(() => CreateClient().UpdateDashboardAsync("01Z1",
            new SalesforceDashboardUpdate { Components = [new("00O1", SalesforceDashboardVisualization.Table)] }));

        Assert.Contains("BAD_REQUEST: dashboardErrors.components.0.properties.groupings.groupingsLevel: Dashboard component groupings can't be missing.", error.Message);

        Assert.Single(_requests);
    }

    [Theory]
    [InlineData("""[{"errorCode":"BAD_REQUEST","message":"","dashboardErrors":{"components":{"0":{"componentLevel":"No such field."}}}}]""",
        "BAD_REQUEST: dashboardErrors.components.0.componentLevel: No such field.")]
    [InlineData("""{"errors":[null,{"errorCode":"BAD_REQUEST","message":null,"details":{"field":"Missing."}}]}""", "BAD_REQUEST: details.field: Missing.")]
    public void Errors_without_a_message_read_their_nested_details(string body, string expected)
    {
        var error = new SalesforceApiException(HttpStatusCode.BadRequest, SalesforceApiException.ParseErrors(body), body);

        Assert.EndsWith(expected, error.Message);
    }

    [Fact]
    public async Task Dashboard_components_that_Salesforce_would_reject_fail_before_the_request()
    {
        var reports = CreateClient();

        Assert.Contains("needs a grouping to chart by", (await Assert.ThrowsAsync<ArgumentException>(() =>
            reports.UpdateDashboardAsync("01Z1", new SalesforceDashboardUpdate { Components = [new("00O1", SalesforceDashboardVisualization.Pie)] }))).Message);
        Assert.Contains("needs two aggregates", (await Assert.ThrowsAsync<ArgumentException>(() =>
            reports.UpdateDashboardAsync("01Z1", new SalesforceDashboardUpdate { Components = [new("00O1", SalesforceDashboardVisualization.Scatter)] }))).Message);

        // Spans that overflow when added to their column are still outside the grid.
        Assert.Contains("outside the grid", (await Assert.ThrowsAsync<ArgumentException>(() =>
            reports.UpdateDashboardAsync("01Z1", new SalesforceDashboardUpdate
            {
                Components = [new("00O1", SalesforceDashboardVisualization.Metric) { Position = new(1, 0, int.MaxValue, 4) }]
            }))).Message);
        Assert.Empty(_requests);
    }

    [Fact]
    public async Task Narrow_grids_still_lay_components_out_in_rows_of_three_at_most()
    {
        _respond = _ => Json(SavedDashboard);

        await CreateClient().UpdateDashboardAsync("01Z1", new SalesforceDashboardUpdate
        {
            GridColumns = 4,
            Components = Enumerable.Range(0, 4).Select(_ => new SalesforceDashboardComponentDefinition("00O1", SalesforceDashboardVisualization.Metric)).ToList()
        });

        Assert.Contains("[{\"column\":0,\"row\":0,\"colspan\":1,\"rowspan\":8},{\"column\":1,\"row\":0,\"colspan\":1,\"rowspan\":8},{\"column\":2,\"row\":0,\"colspan\":1,\"rowspan\":8},{\"column\":0,\"row\":8,\"colspan\":1,\"rowspan\":8}]",
            _requests.Single().Body);
    }

    [Fact]
    public async Task Layout_cells_with_missing_or_odd_numbers_read_without_a_position()
    {
        _respond = _ => Json("""
            {"dashboardMetadata":{"id":"01Z1","components":[{"id":"01a1"},{"id":"01a2"}],
             "layout":{"gridLayout":true,"components":[{"column":0,"row":null,"colspan":4,"rowspan":8},{"column":"4","row":0,"colspan":4.5,"rowspan":8}]}}}
            """);

        var dashboard = await CreateClient().GetDashboardAsync("01Z1");

        Assert.All(dashboard.Components, c => Assert.Null(c.Position));
    }

    [Fact]
    public async Task Matrix_reports_read_cells_by_group_down_and_across()
    {
        _respond = _ => Json("""
            {"reportMetadata":{"id":"00O3","aggregates":["RowCount"],"detailColumns":[]},"reportExtendedMetadata":{},
             "groupingsDown":{"groupings":[{"groupings":[],"key":"0","label":"Energy","value":"Energy"},{"groupings":[],"key":"1","label":"Media","value":"Media"}]},
             "groupingsAcross":{"groupings":[{"groupings":[],"key":"0","label":"Prospect","value":"Prospect"},{"groupings":[],"key":"1","label":"Customer - Direct","value":"Customer - Direct"}]},
             "factMap":{"0!0":{"aggregates":[{"label":"1","value":1}]},"0!1":{"aggregates":[{"label":"1","value":1}]},"1!0":{"aggregates":[{"label":"1","value":1}]},
               "1!1":{"aggregates":[{"label":"0","value":0}]},"0!T":{"aggregates":[{"label":"2","value":2}]},"1!T":{"aggregates":[{"label":"1","value":1}]},
               "T!0":{"aggregates":[{"label":"2","value":2}]},"T!1":{"aggregates":[{"label":"1","value":1}]},"T!T":{"aggregates":[{"label":"3","value":3}]}}}
            """);

        var result = await CreateClient().RunReportAsync("00O3");

        var (energy, media) = (result.Groupings[0], result.Groupings[1]);
        var (prospect, customer) = (result.GroupingsAcross[0], result.GroupingsAcross[1]);
        Assert.Equal(["Prospect", "Customer - Direct"], result.GroupingsAcross.Select(g => g.Label));
        Assert.Equal(1, result.Cell(energy, customer).Aggregates[0].As<int>());
        Assert.Equal(0, result.Cell(media, customer).Aggregates[0].As<int>());
        Assert.Equal(2, result.Cell(energy, null).Aggregates[0].As<int>());
        Assert.Equal(2, result.Cell(null, prospect).Aggregates[0].As<int>());
        Assert.Equal(2, prospect.Aggregates[0].As<int>());
        Assert.Equal(3, result.Cell(null, null).Aggregates[0].As<int>());

        Assert.Throws<ArgumentException>(() => result.Cell(prospect, energy));
    }

    [Fact]
    public async Task A_matrix_report_s_rows_come_from_its_crossings()
    {
        _respond = _ => Json("""
            {"reportMetadata":{"id":"00O3","aggregates":["RowCount"],"detailColumns":["ACCOUNT.NAME"]},"reportExtendedMetadata":{},
             "groupingsDown":{"groupings":[{"groupings":[],"key":"0","label":"Energy","value":"Energy"},{"groupings":[],"key":"1","label":"Media","value":"Media"}]},
             "groupingsAcross":{"groupings":[{"groupings":[],"key":"0","label":"Prospect","value":"Prospect"},{"groupings":[],"key":"1","label":"Customer","value":"Customer"}]},
             "factMap":{"0!0":{"aggregates":[],"rows":[{"dataCells":[{"label":"A","value":"001A"}]}]},"0!1":{"aggregates":[],"rows":[{"dataCells":[{"label":"B","value":"001B"}]}]},
               "1!0":{"aggregates":[],"rows":[{"dataCells":[{"label":"C","value":"001C"}]}]},
               "0!T":{"aggregates":[],"rows":[]},"1!T":{"aggregates":[],"rows":[]},"T!0":{"aggregates":[],"rows":[]},"T!1":{"aggregates":[],"rows":[]},"T!T":{"aggregates":[],"rows":[]}}}
            """);

        var result = await CreateClient().RunReportAsync("00O3");

        Assert.Equal(["A", "B", "C"], result.Rows.Select(r => r.Cells[0].Label));
        Assert.Equal(["A", "B"], result.Groupings[0].Rows.Select(r => r.Cells[0].Label));
        Assert.Equal(["A", "C"], result.GroupingsAcross[0].Rows.Select(r => r.Cells[0].Label));
        Assert.Equal(["B"], result.Cell(result.Groupings[0], result.GroupingsAcross[1]).Rows.Select(r => r.Cells[0].Label));

        // A crossing the results leave out, and a group of another report.
        Assert.Contains("no cell '1!1'", Assert.Throws<KeyNotFoundException>(() => result.Cell(result.Groupings[1], result.GroupingsAcross[1])).Message);
        Assert.Throws<ArgumentException>(() => result.Cell(new SalesforceReportGrouping
        {
            Key = "0",
            Label = "Energy",
            Value = default,
            Aggregates = [],
            Rows = [],
            Groupings = []
        }, null));
    }

    [Fact]
    public async Task Typed_metadata_is_sent_with_the_API_s_names_leaving_out_what_isn_t_set()
    {
        _respond = _ => Json("""{"reportMetadata":{"id":"00O9"}}""");

        await CreateClient().CreateReportAsync(new SalesforceReportMetadata("Pipeline", "AccountList")
        {
            Format = SalesforceReportFormat.Matrix,
            GroupingsDown = [new("INDUSTRY")],
            GroupingsAcross = [new("TYPE") { SortOrder = "Desc" }],
            Aggregates = ["RowCount"],
            Filters = [new("ACCOUNT.NAME", "startsWith", "Ac")]
        });

        Assert.Equal(
            """{"reportMetadata":{"name":"Pipeline","reportFormat":"MATRIX","reportType":{"type":"AccountList"},"groupingsDown":[{"name":"INDUSTRY","sortOrder":"Asc","dateGranularity":"None"}],"groupingsAcross":[{"name":"TYPE","sortOrder":"Desc","dateGranularity":"None"}],"aggregates":["RowCount"],"reportFilters":[{"column":"ACCOUNT.NAME","operator":"startsWith","value":"Ac"}]}}""",
            _requests.Single().Body);
    }

    [Fact]
    public void The_client_registers_on_the_Salesforce_connection()
    {
        var services = new ServiceCollection();
        services.AddSalesforce(c => c.DomainUrl = "https://example.my.salesforce.com").AddReportsClient().AddReportsClient();

        using var provider = services.BuildServiceProvider();
        Assert.IsType<SalesforceReportsClient>(provider.GetRequiredService<ISalesforceReportsClient>());
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await respond(request);
            response.RequestMessage = request;
            return response;
        }
    }
}
