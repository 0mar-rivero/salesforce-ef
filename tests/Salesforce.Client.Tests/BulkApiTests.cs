using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Salesforce.Client.Configuration;

namespace Salesforce.Client.Tests;

/// <summary>Bulk API 2.0 ingest jobs: create, upload CSV, close, poll, read results.</summary>
public class BulkApiTests
{
    private readonly List<(HttpMethod Method, string Path, string? Body)> _requests = [];
    private int _polls;

    private ServiceProvider BuildServices(string failedResults = "\"sf__Id\",\"sf__Error\",\"Id\",\"Name\"\n")
        => new ServiceCollection()
            .AddSalesforceClient(c =>
            {
                c.DomainUrl = "https://acme.my.salesforce.com";
                c.Authentication = new SalesforceAuthenticationConfig { ClientId = "key", ClientSecret = "secret" };
            })
            .ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => new StubHandler(async request =>
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path == "/services/oauth2/token")
                {
                    return Text(HttpStatusCode.OK, """{"access_token":"t","instance_url":"https://acme.my.salesforce.com"}""", "application/json");
                }

                _requests.Add((request.Method, path.Replace("/services/data/v67.0/", ""), request.Content == null ? null : await request.Content.ReadAsStringAsync()));
                return (request.Method.Method, path.Replace("/services/data/v67.0/", "")) switch
                {
                    ("POST", "jobs/ingest/") => Text(HttpStatusCode.OK, """{"id":"750JOB","state":"Open"}""", "application/json"),
                    ("PUT", "jobs/ingest/750JOB/batches") => new HttpResponseMessage(HttpStatusCode.Created),
                    ("PATCH", "jobs/ingest/750JOB/") => Text(HttpStatusCode.OK, """{"id":"750JOB","state":"UploadComplete"}""", "application/json"),
                    ("GET", "jobs/ingest/750JOB/") => Text(HttpStatusCode.OK,
                        _polls++ == 0 ? """{"id":"750JOB","state":"InProgress"}""" : """{"id":"750JOB","state":"JobComplete","numberRecordsProcessed":3}""",
                        "application/json"),
                    ("GET", "jobs/ingest/750JOB/successfulResults/")
                        => Text(HttpStatusCode.OK, "\"sf__Id\",\"sf__Created\",\"Id\",\"Name\"\n\"001A\",\"false\",\"001A\",\"Acme, \"\"Inc\"\"\"\n\"001B\",\"false\",\"001B\",\"#N/A\"\n", "text/csv"),
                    ("GET", "jobs/ingest/750JOB/failedResults/") => Text(HttpStatusCode.OK, failedResults, "text/csv"),
                    ("GET", "jobs/ingest/750JOB/unprocessedrecords/") => Text(HttpStatusCode.OK, "\"Id\",\"Name\"\n", "text/csv"),
                    _ => new HttpResponseMessage(HttpStatusCode.NotFound)
                };
            })))
            .BuildServiceProvider();

    [Fact]
    public async Task A_job_uploads_CSV_waits_and_reads_its_results()
    {
        await using var services = BuildServices(
            "\"sf__Id\",\"sf__Error\",\"Id\",\"Name\"\n\"001C\",\"ENTITY_IS_DELETED:entity is deleted:--\",\"001C\",\"x\"\n");
        var bulk = (ISalesforceBulkClient)services.GetRequiredService<ISalesforceClient>();

        var result = await bulk.RunBulkJobAsync(new SalesforceBulkJob("Account", SalesforceBulkOperation.Update),
        [
            new Dictionary<string, object?> { ["Id"] = "001A", ["Name"] = "Acme, \"Inc\"" },
            new Dictionary<string, object?> { ["Id"] = "001B", ["Name"] = null },
            new Dictionary<string, object?> { ["Id"] = "001C", ["Name"] = "x", ["NumberOfEmployees"] = 12 }
        ], new SalesforceBulkOptions { PollInterval = TimeSpan.FromMilliseconds(1) });

        Assert.Equal(["750JOB"], result.JobIds);
        Assert.Equal(["001A", "001B"], result.Successful.Select(r => r.Id));
        Assert.Equal("Acme, \"Inc\"", result.Successful[0].Fields["Name"]);
        Assert.Equal("ENTITY_IS_DELETED:entity is deleted:--", result.Failed.Single().Error);

        var create = _requests.Single(r => r.Method == HttpMethod.Post);
        Assert.Contains("\"operation\":\"update\"", create.Body);
        Assert.Contains("\"object\":\"Account\"", create.Body);
        // Null clears the field in an update (#N/A); a column a record doesn't have is left empty (unchanged).
        Assert.Equal("\"Id\",\"Name\",\"NumberOfEmployees\"\n\"001A\",\"Acme, \"\"Inc\"\"\",\n\"001B\",#N/A,\n\"001C\",\"x\",\"12\"\n",
            _requests.Single(r => r.Method == HttpMethod.Put).Body);
        Assert.Contains("UploadComplete", _requests.Single(r => r.Method == HttpMethod.Patch).Body);
        Assert.Equal(2, _polls);
    }

    [Fact]
    public void Large_data_is_split_into_several_jobs_each_with_the_header()
    {
        var chunks = SalesforceClient.Csv.Chunks("\"Id\"\n", ["\"1\"\n", "\"2\"\n", "\"3\"\n"], maxBytes: 13).ToList();

        Assert.Equal(["\"Id\"\n\"1\"\n\"2\"\n", "\"Id\"\n\"3\"\n"], chunks);
    }

    [Fact]
    public void Results_CSV_is_parsed_with_quotes_commas_and_line_breaks()
    {
        var rows = SalesforceClient.Csv.Parse("\"a\",\"b\"\n\"x, y\",\"line\nbreak \"\"quoted\"\"\"\n,\n");

        Assert.Equal([["a", "b"], ["x, y", "line\nbreak \"quoted\""], ["", ""]], rows);
    }

    [Fact]
    public async Task Inserts_leave_nulls_blank_and_upserts_need_an_external_Id()
    {
        await using var services = BuildServices();
        var bulk = (ISalesforceBulkClient)services.GetRequiredService<ISalesforceClient>();

        await bulk.RunBulkJobAsync(new SalesforceBulkJob("Account", SalesforceBulkOperation.Insert),
            [new Dictionary<string, object?> { ["Name"] = "a", ["Description"] = null }], new SalesforceBulkOptions { PollInterval = TimeSpan.FromMilliseconds(1) });

        Assert.Equal("\"Name\",\"Description\"\n\"a\",\n", _requests.Single(r => r.Method == HttpMethod.Put).Body);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            bulk.RunBulkJobAsync(new SalesforceBulkJob("Account", SalesforceBulkOperation.Upsert), [new Dictionary<string, object?> { ["Name"] = "a" }]));
    }

    private static HttpResponseMessage Text(HttpStatusCode status, string text, string mediaType)
        => new(status) { Content = new StringContent(text, Encoding.UTF8, mediaType) };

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
