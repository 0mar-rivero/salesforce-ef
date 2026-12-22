using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Polly;
using Polly.Timeout;
using Sussman.Salesforce.Authentication;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Configuration;
using Sussman.Salesforce.GraphQL;
using Sussman.Salesforce.Reports;
using Sussman.Salesforce.Rest;
using Sussman.Salesforce.Tooling;

namespace Sussman.Salesforce.Tests;

/// <summary>What the clients throw (docs/errors.md), through the real HTTP pipeline.</summary>
[Collection(BulkJobCollection.Name)]
public class ExceptionTests
{
    private const string Query = "SELECT Id FROM Account WHERE Name = 'Confidential'";

    /// <summary>Answers a request, or null to never answer (until it's canceled).</summary>
    private Func<HttpRequestMessage, HttpResponseMessage?> _respond = _ => null;
    private readonly List<string> _requests = [];

    private ServiceProvider BuildServices(TimeSpan? timeout = null, int retries = 0, Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddSalesforce(c =>
            {
                c.DomainUrl = "https://example.my.salesforce.com";
                c.Authentication = new SalesforceAuthenticationConfig { ClientId = "id", ClientSecret = "the-secret" };
                c.Resilience.MaxRetryAttempts = retries;
                c.Resilience.RetryDelay = TimeSpan.FromMilliseconds(1);
                c.Resilience.AttemptTimeout = timeout ?? TimeSpan.FromMinutes(1);
            })
            .AddRestClient().Services.AddSalesforce(_ => { }).AddBulkClient().AddReportsClient().AddToolingClient().AddGraphQLClient();
        services.ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => new Handler(this)));
        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }

    // Long enough for a slow machine to answer a request the test does answer.
    private static readonly TimeSpan Short = TimeSpan.FromSeconds(2);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_timeout_is_a_TimeoutException_after_the_retries(bool async)
    {
        await using var services = BuildServices(Short, retries: 1);
        var client = services.GetRequiredService<ISalesforceClient>();

        var exception = await Assert.ThrowsAsync<TimeoutException>(async () =>
            _ = async ? await client.ExecuteSoqlAsync(Query) : ((ISalesforceSyncClient)client).ExecuteSoql(Query));

        Assert.IsType<TimeoutRejectedException>(exception.InnerException);
        Assert.Contains("(GET query)", exception.Message);
        Assert.DoesNotContain("applied", exception.Message);
        Assert.DoesNotContain("Confidential", exception.ToString());
        Assert.Equal(2, _requests.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_write_that_timed_out_says_it_may_have_been_applied(bool async)
    {
        await using var services = BuildServices(Short, retries: 1);
        var client = services.GetRequiredService<ISalesforceClient>();

        var exception = await Assert.ThrowsAsync<TimeoutException>(async () =>
            _ = async ? await client.DeleteRecordsAsync(["001A"]) : ((ISalesforceSyncClient)client).DeleteRecords(["001A"]));

        Assert.Contains("may still have been applied", exception.Message);
        Assert.Single(_requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_caller_s_cancellation_stays_an_OperationCanceledException_with_its_token(bool async)
    {
        await using var services = BuildServices(retries: 1);
        var client = services.GetRequiredService<ISalesforceClient>();
        using var cancellation = new CancellationTokenSource(Short);

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            _ = async ? await client.ExecuteSoqlAsync(Query, cancellation.Token) : ((ISalesforceSyncClient)client).ExecuteSoql(Query, cancellation.Token));

        Assert.Equal(cancellation.Token, exception.CancellationToken);
    }

    /// <summary>
    /// The check of the org's usage before refusing a request signs in too: when that fails there's no new reading, and the
    /// request is refused as over budget.
    /// </summary>
    [Theory]
    [InlineData("<html/>", 200, true)]
    [InlineData("<html/>", 200, false)]
    [InlineData("{}", 200, true)]
    [InlineData("busy", 503, true)]
    [InlineData(null, 0, true)]
    [InlineData(null, 0, false)]
    public async Task A_budget_check_that_can_t_sign_in_still_refuses_over_budget(string? answer, int status, bool async)
    {
        _signIn = () => answer == null ? null : new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(answer, Encoding.UTF8, "application/json") };
        await using var services = BuildServices(answer == null ? Short : null,
            configure: s => s.Configure<SalesforceConfig>(c => c.Resilience.ApiUsageLimit = 0.9));
        services.GetRequiredService<SalesforceApiLimits>().Update(950, 1000, DateTimeOffset.UtcNow - TimeSpan.FromHours(1));
        var client = services.GetRequiredService<ISalesforceClient>();

        var exception = await Assert.ThrowsAsync<SalesforceApiException>(async () =>
            _ = async ? await client.ExecuteSoqlAsync(Query) : ((ISalesforceSyncClient)client).ExecuteSoql(Query));

        Assert.Equal(SalesforceErrorCodes.ApiBudgetExceeded, exception.ErrorCode);
        Assert.Empty(_requests);
    }

    private sealed class OwnClient(HttpClient http)
    {
        public Task<string> GetAsync() => http.GetStringAsync("own/resource");
    }

    [Fact]
    public async Task An_app_s_own_API_client_gets_TimeoutExceptions_too()
    {
        await using var services = BuildServices(Short, configure: s => s.AddSalesforce(_ => { }).AddApiClient((http, _) => new OwnClient(http)));

        Assert.IsType<TimeoutRejectedException>((await Assert.ThrowsAsync<TimeoutException>(() => services.GetRequiredService<OwnClient>().GetAsync())).InnerException);
    }

    [Fact]
    public async Task Timeouts_of_a_resilience_handler_the_app_adds_to_every_HttpClient_are_TimeoutExceptions()
    {
        await using var services = BuildServices(configure: s => s.ConfigureHttpClientDefaults(b => b.AddResilienceHandler("app", p => p.AddTimeout(Short))));

        await Assert.ThrowsAsync<TimeoutException>(() => services.GetRequiredService<ISalesforceClient>().ExecuteSoqlAsync(Query));

        // Signing in outside the pipeline, as the Pub/Sub client does.
        _signIn = () => null;
        await Assert.ThrowsAsync<TimeoutException>(() => services.GetRequiredService<ISalesforceTokenProvider>().GetTokenAsync(forceRefresh: true).AsTask());
    }

    [Fact]
    public async Task A_sign_in_that_times_out_is_a_TimeoutException_and_canceled_an_OperationCanceledException()
    {
        _signIn = () => null;
        await using var services = BuildServices(configure: s => s.ConfigureHttpClientDefaults(b => b.ConfigureHttpClient(c => c.Timeout = Short)));
        var tokens = services.GetRequiredService<ISalesforceTokenProvider>();

        var exception = await Assert.ThrowsAsync<TimeoutException>(() => tokens.GetTokenAsync(forceRefresh: true).AsTask());
        Assert.DoesNotContain("the-secret", exception.ToString());

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tokens.GetTokenAsync(forceRefresh: true, cancellationToken: cancellation.Token).AsTask());
    }

    [Fact]
    public async Task Streamed_reads_that_time_out_are_TimeoutExceptions()
    {
        await using var services = BuildServices(Short);

        await Assert.ThrowsAsync<TimeoutException>(() => services.GetRequiredService<ISalesforceClient>().OpenBlobAsync("ContentVersion", "068A", "VersionData"));

        // A bulk query's results page: the job is done, so its Id isn't needed to go on.
        _respond = r => r.Method == HttpMethod.Post ? Json("""{"id":"750Q"}""")
            : r.RequestUri!.AbsolutePath.EndsWith("/results", StringComparison.Ordinal) ? null
            : Json("""{"id":"750Q","state":"JobComplete"}""");
        await Assert.ThrowsAsync<TimeoutException>(() => ReadAsync(services));
    }

    private static async Task ReadAsync(IServiceProvider services, SalesforceBulkQueryOptions? options = null)
    {
        await foreach (var _ in services.GetRequiredService<ISalesforceBulkClient>().QueryAsync(Query, options))
        {
        }
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("null", true)]
    [InlineData("null", false)]
    [InlineData("<html>Down for maintenance</html>", true)]
    [InlineData("<html>Down for maintenance</html>", false)]
    public async Task An_empty_or_malformed_answer_is_a_SalesforceException(string body, bool async)
    {
        _respond = _ => Json(body);
        await using var services = BuildServices();
        var client = services.GetRequiredService<ISalesforceClient>();

        var exception = await Assert.ThrowsAsync<SalesforceException>(async () =>
            _ = async ? await client.ExecuteSoqlAsync(Query) : ((ISalesforceSyncClient)client).ExecuteSoql(Query));

        Assert.False(exception.IsTransient);
        Assert.DoesNotContain("Confidential", exception.ToString());
        if (body != "null")
        {
            Assert.IsAssignableFrom<JsonException>(exception.InnerException);
        }
    }

    [Fact]
    public async Task The_other_clients_malformed_answers_are_SalesforceExceptions()
    {
        _respond = _ => Json("<html/>");
        await using var services = BuildServices();
        var rest = services.GetRequiredService<ISalesforceClient>();
        var reports = services.GetRequiredService<ISalesforceReportsClient>();
        var tooling = services.GetRequiredService<ISalesforceToolingClient>();

        await Assert.ThrowsAsync<SalesforceException>(() => rest.CallApexAsync<Dictionary<string, string>>(HttpMethod.Get, "echo"));
        await Assert.ThrowsAsync<SalesforceException>(() => services.GetRequiredService<ISalesforceGraphQLClient>().ExecuteAsync("query { x }"));
        await Assert.ThrowsAsync<SalesforceException>(() => reports.DescribeReportAsync("00O1"));
        await Assert.ThrowsAsync<SalesforceException>(() => tooling.QueryAsync("SELECT Id FROM ApexClass"));
        await Assert.ThrowsAsync<SalesforceException>(() => tooling.SendDataAsync(HttpMethod.Get, "limits"));
        await Assert.ThrowsAsync<SalesforceException>(() => tooling.RetrieveMetadataAsync([new("ApexClass", "A")]));

        // JSON, without what the resource always returns.
        _respond = _ => Json("{}");
        await Assert.ThrowsAsync<SalesforceException>(() => rest.ExecuteCompositeAsync([new("GET", "limits", "l")]));
        await Assert.ThrowsAsync<SalesforceException>(() => reports.RunReportAsync("00O1", new SalesforceReportRunOptions { Asynchronous = true }));
        await Assert.ThrowsAsync<SalesforceException>(() => reports.RunReportAsync("00O1", new SalesforceReportRunOptions { BooleanFilter = "1" }));
        await Assert.ThrowsAsync<SalesforceException>(() => reports.CreateReportAsync(new SalesforceReportMetadata("New", "AccountList")));
    }

    /// <summary>Work that goes on in Salesforce: it isn't done in time, or the checks' own requests time out.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_timeout_of_work_that_goes_on_has_its_Id(bool checksTimeOut)
    {
        HttpResponseMessage? Check(string json) => checksTimeOut ? null : Json(json);
        _respond = r => (r.Method.Method, r.RequestUri!.AbsolutePath.Replace("/services/data/v67.0/", "")) switch
        {
            ("POST", "jobs/query/") => Json("""{"id":"750Q"}"""),
            ("GET", "jobs/query/750Q/") => Check("""{"id":"750Q","state":"InProgress"}"""),
            ("POST", "analytics/reports/00O1/instances") => Json("""{"id":"0LG1"}"""),
            ("GET", "analytics/reports/00O1/instances/0LG1") => Check("""{"attributes":{"status":"Running"}}"""),
            ("POST", "metadata/deployRequest") => Json("""{"id":"0Af1"}"""),
            ("GET", "metadata/deployRequest/0Af1") => Check("""{"deployResult":{"status":"InProgress"}}"""),
            ("POST", "tooling/runTestsAsynchronous") => Json("\"707000000000001\""),
            ("GET", "tooling/query") => Check("""{"done":true,"records":[{"Status":"Queued"}]}"""),
            ("POST", var soap) when soap.Contains("/Soap/m/") => r.Content!.ReadAsStringAsync().Result.Contains("checkRetrieveStatus")
                ? checksTimeOut ? null : Soap("<checkRetrieveStatusResponse><result><done>false</done><status>InProgress</status></result></checkRetrieveStatusResponse>")
                : Soap("<retrieveResponse><result><id>09S1</id></result></retrieveResponse>"),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        };
        await using var services = BuildServices(Short);
        var tooling = services.GetRequiredService<ISalesforceToolingClient>();
        var poll = TimeSpan.FromMilliseconds(5);
        var wait = TimeSpan.FromMilliseconds(checksTimeOut ? 60_000 : 30);

        async Task TimesOut(string id, Func<Task> call)
        {
            var exception = await Assert.ThrowsAsync<SalesforceOperationTimeoutException>(call);
            Assert.Equal(id, exception.OperationId);
            Assert.Contains(id, exception.Message);
            Assert.Equal(checksTimeOut, exception.InnerException is TimeoutException);
        }

        await TimesOut("750Q", () => ReadAsync(services, new SalesforceBulkQueryOptions { PollInterval = poll, Timeout = wait }));
        await TimesOut("0LG1", () => services.GetRequiredService<ISalesforceReportsClient>()
            .RunReportAsync("00O1", new SalesforceReportRunOptions { Asynchronous = true, PollInterval = poll, Timeout = wait }));
        await TimesOut("0Af1", () => tooling.DeployMetadataAsync(
            new Dictionary<string, string> { ["package.xml"] = "<Package/>" }, new SalesforceDeployOptions { PollInterval = poll, Timeout = wait }));
        await TimesOut("707000000000001", () => tooling.RunLocalTestsAsync(new SalesforceTestRunOptions { PollInterval = poll, Timeout = wait }));
        await TimesOut("09S1", () => tooling.RetrieveMetadataAsync([new("ApexClass", "A")], new SalesforceRetrieveOptions { PollInterval = poll, Timeout = wait }));
    }

    [Theory]
    [InlineData("jobs/ingest/", false, false)]       // creating it: nothing was sent
    [InlineData("batches", false, true)]             // uploading: not started
    [InlineData("check", true, false)]               // running: it goes on, and isn't stopped
    [InlineData("successfulResults/", true, false)]  // finished, without knowing which records
    [InlineData("job", true, false)]                 // not done in time
    public async Task A_bulk_job_s_timeout_says_whether_records_may_have_been_applied(string timesOut, bool unknown, bool aborted)
    {
        var bodies = new List<string>();
        _respond = r =>
        {
            var path = r.RequestUri!.AbsolutePath.Replace("/services/data/v67.0/", "");
            if (r.Method == HttpMethod.Patch)
            {
                bodies.Add(r.Content!.ReadAsStringAsync().Result);
                return Json("""{"id":"750J"}""");
            }

            var check = r.Method == HttpMethod.Get && path == "jobs/ingest/750J/";
            return timesOut == "check" ? check ? null : Json("""{"id":"750J"}""")
                : timesOut == "jobs/ingest/" ? null
                : path.EndsWith(timesOut, StringComparison.Ordinal) ? null
                : check ? Json($$"""{"id":"750J","state":"{{(timesOut == "job" ? "InProgress" : "JobComplete")}}"}""")
                : Json("""{"id":"750J"}""");
        };
        await using var services = BuildServices(Short);

        var exception = await Record.ExceptionAsync(() => services.GetRequiredService<ISalesforceBulkClient>().RunBulkJobAsync(
            new SalesforceBulkJob("Account", SalesforceBulkOperation.Insert), [new Dictionary<string, object?> { ["Name"] = "a" }],
            new SalesforceBulkOptions { PollInterval = TimeSpan.FromMilliseconds(5), Timeout = timesOut == "job" ? TimeSpan.FromMilliseconds(30) : TimeSpan.FromMinutes(1) }));

        if (timesOut == "jobs/ingest/")
        {
            Assert.IsType<TimeoutException>(exception);
            return;
        }

        var failure = Assert.IsType<SalesforceBulkException>(exception);
        Assert.Equal(unknown, failure.OutcomeUnknown);
        Assert.Equal(aborted, bodies.Any(b => b.Contains("Aborted")));
        Assert.Equal(timesOut == "job" ? "750J" : null, (failure.InnerException as SalesforceOperationTimeoutException)?.OperationId);
        // Running the job again would apply it twice; another failed request may pass.
        Assert.Equal(timesOut != "job", failure.IsTransient);
    }

    private static HttpResponseMessage Csv(string content)
        => new(HttpStatusCode.OK) { Content = new StringContent(content, System.Text.Encoding.UTF8, "text/csv") };

    private static HttpResponseMessage? Fail(string how) => how switch
    {
        "page" => Json("<html>Maintenance</html>"),
        "page as CSV" => Csv("<html>\nMaintenance\n</html>\n"),
        "timeout" => null,
        "503" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("Service Unavailable") },
        "error" => new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("""[{"errorCode":"UNKNOWN_EXCEPTION","message":"oops"}]""") },
        "malformed" => Json("<html>Maintenance</html>"),
        "refused" => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("""[{"errorCode":"INVALIDJOB","message":"no"}]""") },
        _ => throw new HttpRequestException(HttpRequestError.ResponseEnded, "network")
    };

    /// <summary>One record per job: the first job completes, and the second fails at a phase.</summary>
    [Theory]
    [InlineData("create", "network", false, 1)]
    [InlineData("create", "503", false, 1)]
    [InlineData("upload", "network", false, 1)]
    [InlineData("upload", "503", false, 1)]
    [InlineData("close", "refused", false, 1)]       // Salesforce said no: never closed, never processed
    [InlineData("state", "network", true, 2)]
    [InlineData("state", "503", true, 2)]
    [InlineData("state", "malformed", true, 2)]
    [InlineData("state", "refused", true, 2)]
    [InlineData("successfulResults", "network", true, 2)]
    [InlineData("successfulResults", "503", true, 2)]
    [InlineData("successfulResults", "malformed", true, 2)]
    [InlineData("failedResults", "network", true, 2)]
    [InlineData("unprocessedrecords", "503", true, 2)]
    [InlineData("unprocessedrecords", "page", true, 2)]
    [InlineData("unprocessedrecords", "page as CSV", true, 2)]
    [InlineData("failedResults", "page as CSV", true, 2)]
    public async Task Records_of_a_job_that_was_started_have_an_unknown_outcome_whatever_failed(string phase, string how, bool unknown, int started)
    {
        const string results = "\"sf__Id\",\"sf__Created\",\"Name\"\n\"001A\",\"true\",\"a\"\n";
        var jobs = 0;
        var reads = 0;
        _respond = r =>
        {
            var path = r.RequestUri!.AbsolutePath.Replace("/services/data/v67.0/jobs/ingest/", "");
            var at = r.Method.Method switch
            {
                "POST" => "create",
                "PUT" => "upload",
                "PATCH" => r.Content!.ReadAsStringAsync().Result.Contains("Aborted") ? "abort" : "close",
                _ => path.Split('/')[1] is { Length: > 0 } kind ? kind : "state"
            };
            if (at == phase && (at == "create" ? jobs == 1 : path.StartsWith("750B")))
            {
                reads++;
                return Fail(how);
            }

            return at switch
            {
                "create" => Json(jobs++ == 0 ? """{"id":"750A"}""" : """{"id":"750B"}"""),
                "state" => Json($$"""{"id":"x","state":"{{(phase == "close" && path.StartsWith("750B") ? "Open" : "JobComplete")}}"}"""),
                "successfulResults" => Csv(results),
                "failedResults" => Csv("\"sf__Id\",\"sf__Error\",\"Name\"\n"),
                "unprocessedrecords" => Csv("\"Name\"\n"),
                "abort" when unknown => throw new Xunit.Sdk.XunitException("A job that may have started was aborted."),
                _ => Json("{}")
            };
        };
        await using var services = BuildServices(retries: 2);

        var previous = SalesforceBulkClient.MaxBulkJobBytes;
        SalesforceBulkClient.MaxBulkJobBytes = 11;
        SalesforceBulkException failure;
        try
        {
            failure = await Assert.ThrowsAsync<SalesforceBulkException>(() => services.GetRequiredService<ISalesforceBulkClient>().RunBulkJobAsync(
                new SalesforceBulkJob("Account", SalesforceBulkOperation.Insert),
                [new Dictionary<string, object?> { ["Name"] = "a" }, new Dictionary<string, object?> { ["Name"] = "b" }, new Dictionary<string, object?> { ["Name"] = "c" }],
                new SalesforceBulkOptions { PollInterval = TimeSpan.FromMilliseconds(1) }));
        }
        finally
        {
            SalesforceBulkClient.MaxBulkJobBytes = previous;
        }

        Assert.Equal((unknown, started), (failure.OutcomeUnknown, failure.StartedRecords));
        Assert.Equal(phase == "create" ? ["750A"] : ["750A", "750B"], failure.PartialResult.JobIds);
        Assert.Equal(unknown, failure.Message.Contains("Whether job 750B processed"));
        // What was read before the failure counts.
        Assert.Equal(phase is "failedResults" or "unprocessedrecords" ? 2 : 1, failure.PartialResult.Successful.Count);
        // The reads are retried by the pipeline first; the writes never.
        Assert.Equal(started == 2 && how is "network" or "503" && unknown ? 3 : 1, reads);
    }

    /// <summary>Closing the job got no answer: the job's own state tells whether it was closed.</summary>
    [Theory]
    [InlineData("network", "JobComplete", 1)]
    [InlineData("timeout", "JobComplete", 1)]
    [InlineData("503", "Open", 2)]
    [InlineData("error", "Open", 2)]
    [InlineData("refused", "JobComplete", 1)] // by an app's own retry of a request that was applied
    [InlineData("503", "Open, then closed", 2)] // the first request is applied late: the second is refused
    public async Task A_job_whose_closing_got_no_answer_goes_on(string how, string state, int closes)
    {
        var closed = 0;
        _respond = r =>
        {
            var path = r.RequestUri!.AbsolutePath;
            if (r.Method == HttpMethod.Patch)
            {
                Assert.DoesNotContain("Aborted", r.Content!.ReadAsStringAsync().Result);
                return closed++ == 0 ? Fail(how) : state == "Open" ? Json("{}") : Fail("refused");
            }

            return path.EndsWith("Results/", StringComparison.Ordinal)
                ? Csv(path.Contains("successful") ? "\"sf__Id\",\"sf__Created\",\"Name\"\n\"001A\",\"true\",\"a\"\n" : "\"sf__Id\",\"sf__Error\",\"Name\"\n")
                : path.EndsWith("unprocessedrecords/", StringComparison.Ordinal) ? Csv("\"Name\"\n")
                : Json($$"""{"id":"750A","state":"{{(closed > 1 ? "JobComplete" : state.Split(',')[0])}}"}""");
        };
        await using var services = BuildServices(how == "timeout" ? Short : null);

        var result = await services.GetRequiredService<ISalesforceBulkClient>().RunBulkJobAsync(
            new SalesforceBulkJob("Account", SalesforceBulkOperation.Insert), [new Dictionary<string, object?> { ["Name"] = "a" }],
            new SalesforceBulkOptions { PollInterval = TimeSpan.FromMilliseconds(1) });

        Assert.Equal(("001A", closes), (result.Successful.Single().Id, closed));
    }

    /// <summary>Closing it fails twice, and it's still open: a request may still be applied.</summary>
    [Theory]
    [InlineData("503")]
    [InlineData("network")]
    public async Task A_job_that_may_have_been_closed_is_not_aborted(string how)
    {
        var states = new List<string>();
        _respond = r =>
        {
            if (r.Method != HttpMethod.Patch)
            {
                return Json("""{"id":"750A","state":"Open"}""");
            }

            states.Add(r.Content!.ReadAsStringAsync().Result);
            return Fail(how);
        };
        await using var services = BuildServices();

        var failure = await Assert.ThrowsAsync<SalesforceBulkException>(() => services.GetRequiredService<ISalesforceBulkClient>().RunBulkJobAsync(
            new SalesforceBulkJob("Account", SalesforceBulkOperation.Insert), [new Dictionary<string, object?> { ["Name"] = "a" }]));

        Assert.True(failure.OutcomeUnknown);
        Assert.Equal(2, states.Count);
        Assert.All(states, s => Assert.Contains("UploadComplete", s));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_canceled_job_is_aborted_only_before_it_is_started(bool started)
    {
        using var cancellation = new CancellationTokenSource();
        var aborted = false;
        _respond = r =>
        {
            aborted |= r.Method == HttpMethod.Patch && r.Content!.ReadAsStringAsync().Result.Contains("Aborted");
            if (r.Method == (started ? HttpMethod.Get : HttpMethod.Put))
            {
                cancellation.Cancel();
                return started ? Json("""{"id":"750A","state":"InProgress"}""") : null;
            }

            return Json("""{"id":"750A"}""");
        };
        await using var services = BuildServices();

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => services.GetRequiredService<ISalesforceBulkClient>().RunBulkJobAsync(
            new SalesforceBulkJob("Account", SalesforceBulkOperation.Insert), [new Dictionary<string, object?> { ["Name"] = "a" }],
            cancellationToken: cancellation.Token));

        Assert.Equal(!started, aborted);
        Assert.Equal(started, exception.Message.Contains("750A"));
        Assert.Equal(cancellation.Token, exception.CancellationToken);
    }

    [Theory]
    [InlineData("Failed", ",\"numberRecordsProcessed\":0", false)]
    [InlineData("Failed", "", true)]
    [InlineData("Aborted", ",\"numberRecordsProcessed\":0", true)]
    public async Task Only_a_failed_job_that_counts_no_processed_records_has_a_known_outcome(string state, string count, bool unknown)
    {
        _respond = _ => Json($$"""{"id":"750A","state":"{{state}}","errorMessage":"InvalidBatch"{{count}}}""");
        await using var services = BuildServices();

        var failure = await Assert.ThrowsAsync<SalesforceBulkException>(() => services.GetRequiredService<ISalesforceBulkClient>().RunBulkJobAsync(
            new SalesforceBulkJob("Account", SalesforceBulkOperation.Insert), [new Dictionary<string, object?> { ["Name"] = "a" }]));

        Assert.Equal((unknown, unknown ? 1 : 0), (failure.OutcomeUnknown, failure.StartedRecords));
        Assert.Contains(unknown ? "Whether job 750A processed its records isn't known" : "None of the records of job 750A were processed", failure.Message);
    }

    [Theory]
    [InlineData(503, "SERVER_UNAVAILABLE", "", true)]
    [InlineData(500, null, "", true)]
    [InlineData(429, null, "", true)]
    [InlineData(400, "UNABLE_TO_LOCK_ROW", "", true)]
    [InlineData(null, "UNABLE_TO_LOCK_ROW", "", true)]
    [InlineData(403, "REQUEST_LIMIT_EXCEEDED", "ConcurrentPerOrgLongTxn Limit exceeded.", true)]
    [InlineData(403, "REQUEST_LIMIT_EXCEEDED", "TotalRequests Limit exceeded.", false)]
    [InlineData(400, "MALFORMED_QUERY", "", false)]
    [InlineData(401, "INVALID_SESSION_ID", "", false)]
    [InlineData(null, "API_BUDGET_EXCEEDED", "", false)]
    public void Transient_failures_are_told_from_others(int? status, string? code, string message, bool transient)
    {
        var exception = new SalesforceApiException((HttpStatusCode?)status, code == null ? [] : [new SalesforceError(code, message)]);

        Assert.Equal(transient, exception.IsTransient);
        Assert.Equal(status != null, exception.Message.Contains("status"));
        Assert.Equal(transient, new SalesforceBulkException("failed", new SalesforceBulkResult([], [], [], 0), exception).IsTransient);
    }

    [Fact]
    public void A_SOAP_fault_s_500_isn_t_transient()
    {
        const string fault = """
            <soapenv:Envelope xmlns:soapenv="http://schemas.xmlsoap.org/soap/envelope/"><soapenv:Body><soapenv:Fault>
            <faultcode>sf:INVALID_FIELD</faultcode><faultstring>No such column</faultstring></soapenv:Fault></soapenv:Body></soapenv:Envelope>
            """;

        Assert.False(new SalesforceApiException(HttpStatusCode.InternalServerError, [new SalesforceError("INVALID_FIELD", "No such column")], fault).IsTransient);
        Assert.True(new SalesforceApiException(HttpStatusCode.InternalServerError, [], "<html>").IsTransient);
    }

    private Func<HttpResponseMessage?> _signIn = () => Json("""{"access_token":"the-token","instance_url":"https://example.my.salesforce.com"}""");

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Soap(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent($"""<e:Envelope xmlns:e="http://schemas.xmlsoap.org/soap/envelope/" xmlns="http://soap.sforce.com/2006/04/metadata"><e:Body>{body}</e:Body></e:Envelope>""", Encoding.UTF8, "text/xml")
    };

    private sealed class Handler(ExceptionTests test) : HttpMessageHandler
    {
        private HttpResponseMessage? Respond(HttpRequestMessage request)
        {
            if (request.RequestUri!.AbsolutePath == "/services/oauth2/token")
            {
                return test._signIn();
            }

            lock (test._requests)
            {
                test._requests.Add(request.RequestUri.AbsolutePath);
            }

            return test._respond(request);
        }

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Respond(request) is { } response)
            {
                response.RequestMessage = request;
                return response;
            }

            cancellationToken.WaitHandle.WaitOne();
            throw new OperationCanceledException(cancellationToken);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Respond(request) is { } response)
            {
                response.RequestMessage = request;
                return response;
            }

            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException();
        }
    }
}
