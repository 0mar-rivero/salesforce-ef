using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Sussman.Salesforce.Configuration;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;

namespace Sussman.Salesforce.Tests;

/// <summary>Traces and metrics of Salesforce API calls.</summary>
public class SalesforceTelemetryTests
{
    // Each test uses its own host, since activity listeners see every test's activities.
    private static ServiceProvider BuildServices(string host, Func<HttpRequestMessage, HttpResponseMessage> respond, bool recordQueryText = false)
        => new ServiceCollection()
            .AddMetrics()
            .AddSalesforceClient(c =>
            {
                c.DomainUrl = $"https://{host}";
                c.Authentication = new SalesforceAuthenticationConfig { ClientId = "id", ClientSecret = "secret" };
                c.Resilience.MaxRetryAttempts = 0;
                c.Telemetry.RecordQueryText = recordQueryText;
            }).Services
            .ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => new StubHandler(request =>
                request.RequestUri!.AbsolutePath == "/services/oauth2/token"
                    ? Json(HttpStatusCode.OK, $$"""{"access_token":"t","instance_url":"https://{{host}}","id":"i","token_type":"Bearer","issued_at":"0","signature":"s"}""")
                    : respond(request))))
            .BuildServiceProvider();

    private static List<Activity> Listen(string host)
    {
        var activities = new List<Activity>();
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == SalesforceTelemetry.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (Equals(activity.GetTagItem("server.address"), host))
                {
                    lock (activities)
                    {
                        activities.Add(activity);
                    }
                }
            }
        };
        ActivitySource.AddActivityListener(listener);
        return activities;
    }

    [Fact]
    public void The_source_and_meter_are_named_after_the_library()
        // Constants are compiled into apps, and dashboards filter by them.
        => Assert.Equal(("Sussman.Salesforce", "Sussman.Salesforce"), (SalesforceTelemetry.ActivitySourceName, SalesforceTelemetry.MeterName));

    [Fact]
    public async Task Calls_are_traced_by_operation_and_object_without_the_query_text()
    {
        const string host = "trace.my.salesforce.com";
        var activities = Listen(host);
        await using var services = BuildServices(host, request => request.RequestUri!.AbsolutePath.Contains("/sobjects/")
            ? Json(HttpStatusCode.NotFound, """[{"message":"not found","errorCode":"NOT_FOUND"}]""")
            : Json(HttpStatusCode.OK, """{"totalSize":0,"done":true,"records":[]}"""));
        var client = services.GetRequiredService<ISalesforceClient>();

        await client.ExecuteSoqlAsync("SELECT Id FROM Account WHERE Name = 'Secret'");
        await Assert.ThrowsAsync<SalesforceApiException>(() => client.DescribeAsync("Invoice__c"));

        Assert.Equal(["query", "describe Invoice__c"], activities.Select(a => a.DisplayName));
        var query = activities[0];
        Assert.Equal(ActivityKind.Client, query.Kind);
        Assert.Equal("salesforce", query.GetTagItem("db.system.name"));
        Assert.Equal("query", query.GetTagItem("db.operation.name"));
        Assert.Equal("GET", query.GetTagItem("http.request.method"));
        Assert.Equal(200, query.GetTagItem("http.response.status_code"));
        Assert.Null(query.GetTagItem("db.query.text"));
        Assert.Equal(ActivityStatusCode.Unset, query.Status);

        var describe = activities[1];
        Assert.Equal("Invoice__c", describe.GetTagItem("db.collection.name"));
        Assert.Equal("404", describe.GetTagItem("error.type"));
        Assert.Equal(ActivityStatusCode.Error, describe.Status);
    }

    [Fact]
    public async Task The_query_text_is_recorded_when_enabled()
    {
        const string host = "text.my.salesforce.com";
        var activities = Listen(host);
        await using var services = BuildServices(host,
            _ => Json(HttpStatusCode.OK, """{"searchRecords":[{"attributes":{"type":"Account"},"Id":"001A"}]}"""),
            recordQueryText: true);
        var client = services.GetRequiredService<ISalesforceClient>();

        var result = await client.SearchAsync("FIND {acme*} IN ALL FIELDS RETURNING Account(Id)");

        Assert.Equal("001A", result.Records.Single().GetProperty("Id").GetString());
        Assert.True(result.Done);
        var search = activities.Single();
        Assert.Equal("search", search.DisplayName);
        Assert.Equal("FIND {acme*} IN ALL FIELDS RETURNING Account(Id)", search.GetTagItem("db.query.text"));
    }

    [Theory]
    [InlineData("/services/data/v67.0/query", "query", null)]
    [InlineData("/services/data/v67.0/query/01gXX-2000", "query", null)]
    [InlineData("/services/data/v67.0/queryAll", "queryAll", null)]
    [InlineData("/services/data/v67.0/sobjects/Account/001A/Body", "sobjects", "Account")]
    [InlineData("/services/data/v67.0/composite", "composite", null)]
    [InlineData("/services/data/v67.0/composite/graph", "composite.graph", null)]
    [InlineData("/services/data/v67.0/composite/sobjects", "composite.sobjects", null)]
    [InlineData("/services/data/v67.0/composite/sobjects/Contact", "composite.sobjects", "Contact")]
    [InlineData("/services/apexrest/orders/42", "apexrest", null)]
    public void Operations_are_named_from_the_URL(string path, string operation, string? objectName)
        => Assert.Equal((operation, objectName), SalesforceTelemetry.Describe(new Uri("https://x.my.salesforce.com" + path)));

    [Fact]
    public async Task Durations_and_API_usage_are_measured()
    {
        const string host = "metrics.my.salesforce.com";
        await using var services = BuildServices(host, _ =>
        {
            var response = Json(HttpStatusCode.OK, """{"totalSize":0,"done":true,"records":[]}""");
            response.Headers.Add("Sforce-Limit-Info", "api-usage=120/15000");
            return response;
        });
        var meterFactory = services.GetRequiredService<IMeterFactory>();
        var measurements = new List<(string Name, double Value, Dictionary<string, object?> Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == SalesforceTelemetry.MeterName && instrument.Meter.Scope == meterFactory)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
            measurements.Add((instrument.Name, value, tags.ToArray().ToDictionary(t => t.Key, t => t.Value))));
        listener.SetMeasurementEventCallback<int>((instrument, value, tags, _) =>
            measurements.Add((instrument.Name, value, tags.ToArray().ToDictionary(t => t.Key, t => t.Value))));
        listener.Start();

        var client = services.GetRequiredService<ISalesforceClient>();
        await client.ExecuteSoqlAsync("SELECT Id FROM Account");
        listener.RecordObservableInstruments();

        var duration = Assert.Single(measurements, m => m.Name == "salesforce.client.request.duration");
        Assert.True(duration.Value >= 0);
        Assert.Equal("query", duration.Tags["db.operation.name"]);
        Assert.Equal(200, duration.Tags["http.response.status_code"]);
        Assert.Equal(120, Assert.Single(measurements, m => m.Name == "salesforce.client.api.usage").Value);
        Assert.Equal(15000, Assert.Single(measurements, m => m.Name == "salesforce.client.api.limit").Value);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(Send(request, cancellationToken));

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = respond(request);
            response.RequestMessage = request;
            return response;
        }
    }
}
