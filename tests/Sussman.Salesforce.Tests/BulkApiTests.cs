using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Sussman.Salesforce.Configuration;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;

namespace Sussman.Salesforce.Tests;

/// <summary>
/// The classes that run Bulk API ingest jobs of several records, one after another: some of their tests change
/// <see cref="SalesforceBulkClient.MaxBulkJobBytes"/>, which is static, so another's records would be split into other jobs.
/// </summary>
public static class BulkJobCollection
{
    public const string Name = "Bulk API jobs";
}

/// <summary>Bulk API 2.0 ingest jobs: create, upload CSV, close, poll, read results.</summary>
[Collection(BulkJobCollection.Name)]
public class BulkApiTests
{
    private readonly List<(HttpMethod Method, string Path, string? Body)> _requests = [];
    private int _polls;
    private int _jobs;
    private Func<HttpRequestMessage, HttpResponseMessage?> _override = _ => null;

    private ServiceProvider BuildServices(string failedResults = "\"sf__Id\",\"sf__Error\",\"Id\",\"Name\"\n")
        => new ServiceCollection()
            .AddSalesforceClient(c =>
            {
                c.DomainUrl = "https://acme.my.salesforce.com";
                c.Authentication = new SalesforceAuthenticationConfig { ClientId = "key", ClientSecret = "secret" };
            }).AddBulkClient().Services
            .ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => new StubHandler(async request =>
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path == "/services/oauth2/token")
                {
                    return Text(HttpStatusCode.OK, """{"access_token":"t","instance_url":"https://acme.my.salesforce.com"}""", "application/json");
                }

                var body = request.Content == null ? null : await request.Content.ReadAsStringAsync();
                lock (_requests)
                {
                    // Parallel downloads go through the handler at once.
                    _requests.Add((request.Method, path.Replace("/services/data/v67.0/", ""), body));
                }
                if (_override(request) is { } overridden)
                {
                    return overridden;
                }

                return (request.Method.Method, path.Replace("/services/data/v67.0/", "")) switch
                {
                    ("POST", "jobs/ingest/") => Text(HttpStatusCode.OK, _jobs++ == 0 ? """{"id":"750JOB","state":"Open"}""" : """{"id":"750JOB2","state":"Open"}""", "application/json"),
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
        var bulk = services.GetRequiredService<ISalesforceBulkClient>();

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
        var chunks = SalesforceBulkClient.Csv.Chunks("\"Id\"\n", ["\"1\"\n", "\"2\"\n", "\"3\"\n"], maxBytes: 13).ToList();

        Assert.Equal([("\"Id\"\n\"1\"\n\"2\"\n", 2), ("\"Id\"\n\"3\"\n", 1)], chunks);
    }

    [Fact]
    public void Results_CSV_is_parsed_with_quotes_commas_and_line_breaks()
    {
        var rows = SalesforceBulkClient.Csv.Parse("\"a\",\"b\"\n\"x, y\",\"line\nbreak \"\"quoted\"\"\"\n,\n");

        Assert.Equal([["a", "b"], ["x, y", "line\nbreak \"quoted\""], ["", ""]], rows);
    }

    [Fact]
    public async Task Inserts_leave_nulls_blank_and_upserts_need_an_external_Id()
    {
        await using var services = BuildServices();
        var bulk = services.GetRequiredService<ISalesforceBulkClient>();

        await bulk.RunBulkJobAsync(new SalesforceBulkJob("Account", SalesforceBulkOperation.Insert),
            [new Dictionary<string, object?> { ["Name"] = "a", ["Description"] = null }], new SalesforceBulkOptions { PollInterval = TimeSpan.FromMilliseconds(1) });

        Assert.Equal("\"Name\",\"Description\"\n\"a\",\n", _requests.Single(r => r.Method == HttpMethod.Put).Body);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            bulk.RunBulkJobAsync(new SalesforceBulkJob("Account", SalesforceBulkOperation.Upsert), [new Dictionary<string, object?> { ["Name"] = "a" }]));
    }

    [Fact]
    public void Dates_times_and_binary_are_written_in_Salesforce_formats()
    {
        Assert.Equal("2026-12-11T14:03:00.000Z", SalesforceBulkFormat.Format(new DateTime(2026, 12, 11, 14, 3, 0, DateTimeKind.Utc)));
        Assert.Equal("2026-12-11T13:03:00.000Z", SalesforceBulkFormat.Format(new DateTimeOffset(2026, 12, 11, 14, 3, 0, TimeSpan.FromHours(1))));
        Assert.Equal("2026-12-11", SalesforceBulkFormat.Format(new DateOnly(2026, 12, 11)));
        Assert.Equal("10:30:00.000Z", SalesforceBulkFormat.Format(new TimeOnly(10, 30)));
        Assert.Equal("AQI=", SalesforceBulkFormat.Format(new byte[] { 1, 2 }));
        Assert.Equal("1.5", SalesforceBulkFormat.Format(1.5m));
    }

    [Fact]
    public async Task A_failed_upload_aborts_the_job()
    {
        _override = request => request.Method == HttpMethod.Put
            ? Text(HttpStatusCode.BadRequest, """[{"errorCode":"INVALIDJOB","message":"bad CSV"}]""", "application/json")
            : null;
        await using var services = BuildServices();
        var bulk = services.GetRequiredService<ISalesforceBulkClient>();

        var exception = await Assert.ThrowsAsync<SalesforceBulkException>(() =>
            bulk.RunBulkJobAsync(new SalesforceBulkJob("Account", SalesforceBulkOperation.Insert), [new Dictionary<string, object?> { ["Name"] = "a" }]));

        Assert.IsType<SalesforceApiException>(exception.InnerException);
        Assert.Contains("\"Aborted\"", _requests.Single(r => r.Method == HttpMethod.Patch).Body);
    }

    [Fact]
    public async Task A_failure_in_a_later_job_reports_the_earlier_jobs_results()
    {
        // The second job's upload fails; the first one's records were applied.
        _override = request => request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.Contains("750JOB2")
            ? Text(HttpStatusCode.BadRequest, """[{"errorCode":"INVALIDJOB","message":"bad CSV"}]""", "application/json")
            : request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("750JOB2/")
                ? Text(HttpStatusCode.OK, """{"id":"750JOB2","state":"Failed"}""", "application/json")
                : null;
        await using var services = BuildServices();
        var bulk = services.GetRequiredService<ISalesforceBulkClient>();

        var previous = SalesforceBulkClient.MaxBulkJobBytes;
        SalesforceBulkClient.MaxBulkJobBytes = 30;
        try
        {
            var exception = await Assert.ThrowsAsync<SalesforceBulkException>(() => bulk.RunBulkJobAsync(
                new SalesforceBulkJob("Account", SalesforceBulkOperation.Update),
                [new Dictionary<string, object?> { ["Id"] = "001A", ["Name"] = "x" }, new Dictionary<string, object?> { ["Id"] = "001B", ["Name"] = "y" }],
                new SalesforceBulkOptions { PollInterval = TimeSpan.FromMilliseconds(1) }));

            Assert.Equal(["750JOB", "750JOB2"], exception.PartialResult.JobIds);
            Assert.Equal(2, exception.PartialResult.Successful.Count);
            Assert.Contains("weren't undone", exception.Message);
        }
        finally
        {
            SalesforceBulkClient.MaxBulkJobBytes = previous;
        }
    }

    [Fact]
    public async Task Options_must_be_positive_and_one_column_blank_rows_stay_rows()
    {
        await using var services = BuildServices();
        var bulk = services.GetRequiredService<ISalesforceBulkClient>();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => bulk.RunBulkJobAsync(new SalesforceBulkJob("Account", SalesforceBulkOperation.Insert),
            [new Dictionary<string, object?> { ["Name"] = "a" }], new SalesforceBulkOptions { PollInterval = TimeSpan.Zero }));
        Assert.Equal("\"\"\n", SalesforceBulkClient.Csv.Row(["Description"], new Dictionary<string, object?> { ["Description"] = null }, clearNulls: false));
    }

    private Func<HttpRequestMessage, HttpResponseMessage?> QueryJob(string finalState = "JobComplete")
        => request => (request.Method.Method, request.RequestUri!.PathAndQuery.Replace("/services/data/v67.0/", "")) switch
        {
            ("POST", "jobs/query/") => Text(HttpStatusCode.OK, """{"id":"750Q","state":"UploadComplete"}""", "application/json"),
            ("GET", "jobs/query/750Q/") => Text(HttpStatusCode.OK, _polls++ == 0
                ? """{"id":"750Q","state":"InProgress"}"""
                : $$"""{"id":"750Q","state":"{{finalState}}","errorMessage":"INVALID_FIELD: No such column 'Nope'"}""", "application/json"),
            ("GET", "jobs/query/750Q/results?maxRecords=2") => WithLocator(
                Text(HttpStatusCode.OK, "\"Id\",\"Name\",\"Account.Name\"\n\"003A\",\"Ada, \"\"the first\"\"\",\"Acme\"\n\"003B\",\"\",\"\"\n", "text/csv"), "LOC2"),
            ("GET", "jobs/query/750Q/results?maxRecords=2&locator=LOC2") => WithLocator(
                Text(HttpStatusCode.OK, "\"Id\",\"Name\",\"Account.Name\"\n\"003C\",\"Grace\",\"\"\n", "text/csv"), "null"),
            ("PATCH", "jobs/query/750Q/") => Text(HttpStatusCode.OK, """{"id":"750Q","state":"Aborted"}""", "application/json"),
            _ => null
        };

    private static HttpResponseMessage WithLocator(HttpResponseMessage response, string locator)
    {
        response.Headers.Add("Sforce-Locator", locator);
        return response;
    }

    [Fact]
    public async Task A_query_job_reads_its_results_page_by_page()
    {
        _override = QueryJob();
        await using var services = BuildServices();
        var bulk = services.GetRequiredService<ISalesforceBulkClient>();

        var rows = new List<IReadOnlyDictionary<string, string?>>();
        await foreach (var row in bulk.QueryAsync("SELECT Id, Name, Account.Name FROM Contact",
                           new SalesforceBulkQueryOptions { PageSize = 2, PollInterval = TimeSpan.FromMilliseconds(1), IncludeDeleted = true }))
        {
            rows.Add(row);
        }

        Assert.Equal(["003A", "003B", "003C"], rows.Select(r => r["Id"]));
        Assert.Equal("Ada, \"the first\"", rows[0]["Name"]);
        Assert.Equal("Acme", rows[0]["Account.Name"]);
        Assert.Null(rows[1]["Name"]);
        var create = _requests.Single(r => r.Method == HttpMethod.Post);
        Assert.Contains("\"operation\":\"queryAll\"", create.Body);
        Assert.Contains("SELECT Id, Name, Account.Name FROM Contact", create.Body);
    }

    private Func<HttpRequestMessage, HttpResponseMessage?> ParallelQueryJob(bool resultPagesExist = true, HttpStatusCode missing = HttpStatusCode.NotFound)
    {
        var serial = QueryJob();
        return request => (request.Method.Method, request.RequestUri!.PathAndQuery.Replace("/services/data/v67.0/", "")) switch
        {
            ("GET", "jobs/query/750Q/resultPages") => resultPagesExist
                ? Text(HttpStatusCode.OK, """
                    {"done":false,"nextRecordsUrl":"/services/data/v67.0/jobs/query/750Q/resultPages?locator=G2","resultPages":[
                      {"resultUrl":"/services/data/v67.0/jobs/query/750Q/results?locator=P1"},{"resultUrl":"/services/data/v67.0/jobs/query/750Q/results?locator=P2"},
                      {"resultUrl":"/services/data/v67.0/jobs/query/750Q/results?locator=P3"},{"resultUrl":null}]}
                    """, "application/json")
                : Text(missing, """[{"errorCode":"NOT_FOUND","message":"The requested resource does not exist"}]""", "application/json"),
            ("GET", "jobs/query/750Q/resultPages?locator=G2") => Text(HttpStatusCode.OK, """
                {"done":true,"nextRecordsUrl":null,"resultPages":[{"resultUrl":"/services/data/v67.0/jobs/query/750Q/results?locator=P4"}]}
                """, "application/json"),
            ("GET", var path) when path.StartsWith("jobs/query/750Q/results?locator=P", StringComparison.Ordinal) => WithLocator(
                Text(HttpStatusCode.OK, $"\"Id\"\n\"003{path[^1]}a\"\n\"003{path[^1]}b\"\n", "text/csv"), "null"),
            _ => serial(request)
        };
    }

    [Fact]
    public async Task Query_results_download_in_parallel_and_read_in_order()
    {
        _override = ParallelQueryJob();
        await using var services = BuildServices();
        var bulk = services.GetRequiredService<ISalesforceBulkClient>();
        var options = new SalesforceBulkQueryOptions { PollInterval = TimeSpan.FromMilliseconds(1), MaxParallelDownloads = 2 };

        var rows = new List<string?>();
        await foreach (var row in bulk.QueryAsync("SELECT Id FROM Contact", options))
        {
            rows.Add(row["Id"]);
        }

        Assert.Equal(["0031a", "0031b", "0032a", "0032b", "0033a", "0033b", "0034a", "0034b"], rows);
        // (The log has paths without their query: the pages' locators.)
        Assert.Equal(4, _requests.Count(r => r.Path.EndsWith("/results", StringComparison.Ordinal)));
        Assert.Equal(2, _requests.Count(r => r.Path.EndsWith("/resultPages", StringComparison.Ordinal)));

        // A reader that stops early leaves the pages beyond those downloading alone (2 ahead: P1 and P2, not P3 or the next group).
        _requests.Clear();
        await foreach (var _ in bulk.QueryAsync("SELECT Id FROM Contact", options))
        {
            break;
        }

        Assert.Equal(2, _requests.Count(r => r.Path.EndsWith("/results", StringComparison.Ordinal)));
        Assert.Equal(1, _requests.Count(r => r.Path.EndsWith("/resultPages", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Result_page_groups_that_repeat_fail_instead_of_looping()
    {
        var parallel = ParallelQueryJob();
        _override = request => request.RequestUri!.PathAndQuery.EndsWith("resultPages?locator=G2", StringComparison.Ordinal)
            ? Text(HttpStatusCode.OK, """{"done":false,"nextRecordsUrl":"/services/data/v67.0/jobs/query/750Q/resultPages?locator=G2","resultPages":[]}""", "application/json")
            : parallel(request);
        await using var services = BuildServices();
        var bulk = services.GetRequiredService<ISalesforceBulkClient>();

        var exception = await Assert.ThrowsAsync<SalesforceException>(async () =>
        {
            await foreach (var _ in bulk.QueryAsync("SELECT Id FROM Contact", new SalesforceBulkQueryOptions { PollInterval = TimeSpan.FromMilliseconds(1), MaxParallelDownloads = 2 }))
            {
            }
        });

        Assert.Contains("same group of result pages twice for Bulk API query job 750Q", exception.Message);
        Assert.Throws<ArgumentOutOfRangeException>(() => new SalesforceBulkOptions { MaxParallelDownloads = 0 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new SalesforceBulkQueryOptions { MaxParallelDownloads = 0 });
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task Without_result_pages_query_results_are_read_one_page_after_another(HttpStatusCode status)
    {
        _override = ParallelQueryJob(resultPagesExist: false, status);
        await using var services = BuildServices();
        var bulk = services.GetRequiredService<ISalesforceBulkClient>();

        var rows = new List<string?>();
        await foreach (var row in bulk.QueryAsync("SELECT Id FROM Contact",
                           new SalesforceBulkQueryOptions { PageSize = 2, PollInterval = TimeSpan.FromMilliseconds(1), MaxParallelDownloads = 4 }))
        {
            rows.Add(row["Id"]);
        }

        Assert.Equal(["003A", "003B", "003C"], rows);
    }

    /// <summary>Returns one character per read: every quote, doubled quote and line break falls on a read boundary.</summary>
    private sealed class OneCharReader(string text) : TextReader
    {
        private int _position;

        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            if (_position >= text.Length || buffer.Length == 0)
            {
                return ValueTask.FromResult(0);
            }

            buffer.Span[0] = text[_position++];
            return ValueTask.FromResult(1);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CSV_is_parsed_the_same_however_it_arrives(bool oneCharacterAtATime)
    {
        const string text = "\"Id\",\"Name\",\"Notes\"\r\n"
                            + "\"003A\",\"Ada, \"\"the first\"\"\",\"line one\nline two\"\r\n"
                            + "\"003B\",,\"\"\"\"\n"
                            + "\"003C\",Grace,\",\"";
        var rows = new List<List<string>>();
        await foreach (var row in SalesforceBulkClient.Csv.ReadAsync(oneCharacterAtATime ? new OneCharReader(text) : new StringReader(text), CancellationToken.None))
        {
            rows.Add(row);
        }

        Assert.Equal(4, rows.Count);
        Assert.Equal(["003A", "Ada, \"the first\"", "line one\nline two"], rows[1]);
        Assert.Equal(["003B", "", "\""], rows[2]);
        Assert.Equal(["003C", "Grace", ","], rows[3]);
        Assert.Equal(rows, SalesforceBulkClient.Csv.Parse(text));
    }

    /// <summary>A response stream that breaks (as a dropped connection does) after some bytes.</summary>
    private sealed class BreakingStream(byte[] content, int breakAfter) : MemoryStream(content)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position >= breakAfter)
            {
                throw new IOException("The response ended prematurely.");
            }

            // Small reads, so the break comes after some rows were yielded.
            return base.ReadAsync(buffer[..Math.Min(buffer.Length, Math.Max(1, breakAfter - (int)Position))], cancellationToken);
        }
    }

    private Func<HttpRequestMessage, HttpResponseMessage?> ResultsJob(Func<int, HttpContent> page)
    {
        var job = QueryJob();
        var pages = 0;
        return request => request.RequestUri!.AbsolutePath.EndsWith("/results", StringComparison.Ordinal)
            ? WithLocator(new HttpResponseMessage(HttpStatusCode.OK) { Content = page(pages++) }, "null")
            : job(request);
    }

    private async Task<List<string?>> ReadIdsAsync(string column = "Id")
    {
        await using var services = BuildServices();
        var bulk = services.GetRequiredService<ISalesforceBulkClient>();
        var values = new List<string?>();
        await foreach (var row in bulk.QueryAsync("SELECT Id FROM Contact", new SalesforceBulkQueryOptions { PollInterval = TimeSpan.FromMilliseconds(1) }))
        {
            values.Add(row[column]);
        }

        return values;
    }

    [Fact]
    public async Task A_page_that_breaks_off_is_read_again_from_where_it_broke()
    {
        var bytes = Encoding.UTF8.GetBytes("\"Id\"\n\"003A\"\n\"003B\"\n\"003C\"\n");
        _override = ResultsJob(attempt => new StreamContent(attempt == 0 ? new BreakingStream(bytes, bytes.Length - 8) : new MemoryStream(bytes)));

        Assert.Equal(["003A", "003B", "003C"], await ReadIdsAsync());
        Assert.Equal(2, _requests.Count(r => r.Path.EndsWith("/results", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_page_that_keeps_breaking_off_fails_saying_what_was_read()
    {
        var bytes = Encoding.UTF8.GetBytes("\"Id\"\n\"003A\"\n\"003B\"\n\"003C\"\n");
        // Breaks before the last line ends: two records were complete.
        _override = ResultsJob(_ => new StreamContent(new BreakingStream(bytes, bytes.Length - 1)));

        var exception = await Assert.ThrowsAsync<SalesforceException>(() => ReadIdsAsync());

        Assert.Contains("broke off after 2 records of a page, 3 times", exception.Message);
        Assert.Contains(". Records already read were returned", exception.Message);
        Assert.DoesNotContain("..", exception.Message);
        Assert.IsType<IOException>(exception.InnerException);
    }

    [Fact]
    public async Task One_column_nulls_and_declared_charsets_are_read()
    {
        _override = ResultsJob(_ => new StringContent("\"Description\"\n\"a\"\n\n\"b\"\n", Encoding.UTF8, "text/csv"));
        Assert.Equal(["a", null, "b"], await ReadIdsAsync("Description"));

        _requests.Clear();
        _polls = 0;
        _override = ResultsJob(_ => new ByteArrayContent(Encoding.Latin1.GetBytes("Name\nZoë\n"))
        {
            Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/csv") { CharSet = "ISO-8859-1" } }
        });
        Assert.Equal(["Zoë"], await ReadIdsAsync("Name"));
    }

    [Fact]
    public async Task A_failed_query_job_reports_why()
    {
        _override = QueryJob("Failed");
        await using var services = BuildServices();

        var exception = await Assert.ThrowsAsync<SalesforceException>(async () =>
        {
            await foreach (var _ in services.GetRequiredService<ISalesforceBulkClient>().QueryAsync(
                               "SELECT Nope FROM Contact", new SalesforceBulkQueryOptions { PollInterval = TimeSpan.FromMilliseconds(1) }))
            {
            }
        });

        Assert.Contains("750Q failed", exception.Message);
        Assert.Contains("No such column 'Nope'", exception.Message);
    }

    [Fact]
    public async Task A_query_job_canceled_while_being_created_is_aborted()
    {
        using var cancel = new CancellationTokenSource();
        _override = request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                cancel.Cancel();
            }

            return QueryJob()(request);
        };
        await using var services = BuildServices();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in services.GetRequiredService<ISalesforceBulkClient>().QueryAsync("SELECT Id FROM Contact", cancellationToken: cancel.Token))
            {
            }
        });

        Assert.Contains(_requests, r => r.Method == HttpMethod.Patch && r.Path == "jobs/query/750Q/" && r.Body!.Contains("Aborted"));
    }

    [Fact]
    public async Task A_canceled_query_job_is_aborted()
    {
        using var cancel = new CancellationTokenSource();
        _override = request =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("jobs/query/750Q/"))
            {
                cancel.Cancel();
                return Text(HttpStatusCode.OK, """{"id":"750Q","state":"InProgress"}""", "application/json");
            }

            return QueryJob()(request);
        };
        await using var services = BuildServices();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in services.GetRequiredService<ISalesforceBulkClient>().QueryAsync(
                               "SELECT Id FROM Contact", new SalesforceBulkQueryOptions { PollInterval = TimeSpan.FromSeconds(5) }, cancel.Token))
            {
            }
        });

        Assert.Contains(_requests, r => r.Method == HttpMethod.Patch && r.Path == "jobs/query/750Q/" && r.Body!.Contains("Aborted"));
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
