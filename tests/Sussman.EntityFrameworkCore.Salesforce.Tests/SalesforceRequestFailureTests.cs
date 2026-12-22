using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Polly.Timeout;
using Sussman.EntityFrameworkCore.Salesforce.Testing;
using Sussman.Salesforce;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Configuration;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>What queries and saves throw when a request fails (docs/errors.md), through the real HTTP pipeline.</summary>
public class SalesforceRequestFailureTests
{
    /// <summary>Answers a request, or null to never answer (until it's canceled).</summary>
    private Func<HttpRequestMessage, HttpResponseMessage?> _respond = _ => null;
    private readonly List<string> _requests = [];
    private Func<HttpResponseMessage?> _signIn = Token;

    private static HttpResponseMessage Token() => Json("""{"access_token":"t","instance_url":"https://acme.my.salesforce.com"}""");

    private ServiceProvider BuildServices(int? bulkThreshold = null, TimeSpan? timeout = null, bool collections = false)
        => new ServiceCollection()
            .AddSalesforceClient(c =>
            {
                c.DomainUrl = "https://acme.my.salesforce.com";
                c.Authentication = new SalesforceAuthenticationConfig { ClientId = "key", ClientSecret = "secret" };
                c.Resilience.MaxRetryAttempts = 0;
                c.Resilience.AttemptTimeout = timeout ?? TimeSpan.FromSeconds(2);   // enough for a slow machine to answer what a test answers
            }).AddBulkClient().Services
            .ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => new Handler(this)))
            .AddDbContext<CrmContext>(o => o.UseSalesforce(s =>
            {
                if (collections)
                {
                    s.UseCompositeGraphs(SalesforceCompositeGraphUsage.Never);
                }

                if (bulkThreshold is { } threshold)
                {
                    s.UseBulkApi(threshold);
                }
            }))
            .BuildServiceProvider();

    private static Task<int> SaveAsync(CrmContext context, bool async, CancellationToken cancellationToken = default)
        => async ? context.SaveChangesAsync(cancellationToken) : Task.FromResult(context.SaveChanges());

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_query_s_timeout_is_a_TimeoutException(bool async)
    {
        await using var services = BuildServices();
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CrmContext>();

        var exception = await Assert.ThrowsAsync<TimeoutException>(async () => _ = async ? await context.Accounts.ToListAsync() : context.Accounts.ToList());
        Assert.IsType<TimeoutRejectedException>(exception.InnerException);

        await Assert.ThrowsAsync<TimeoutException>(async () =>
        {
            await foreach (var _ in context.Accounts.AsAsyncEnumerable())
            {
            }
        });
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(1, false)]
    [InlineData(30, true)]    // a Composite Graph
    [InlineData(30, false)]
    public async Task A_save_s_timeout_is_a_DbUpdateException_whose_outcome_isn_t_known(int count, bool async)
    {
        await using var services = BuildServices();
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CrmContext>();
        context.Accounts.AddRange(Enumerable.Range(0, count).Select(i => new Account { Name = "A" + i }));

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => SaveAsync(context, async));

        var timeout = Assert.IsType<TimeoutException>(exception.InnerException);
        Assert.IsType<TimeoutRejectedException>(timeout.InnerException);
        Assert.Contains("may or may not have been saved", exception.Message);
        Assert.NotEmpty(exception.Entries);
        // Never sent twice by the pipeline, and left to save again once checked.
        Assert.Single(_requests);
        Assert.All(context.ChangeTracker.Entries(), e => Assert.Equal(EntityState.Added, e.State));
    }

    [Fact]
    public async Task A_canceled_save_is_an_OperationCanceledException_with_the_caller_s_token()
    {
        await using var services = BuildServices(timeout: TimeSpan.FromMinutes(1));
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CrmContext>();
        context.Accounts.Add(new Account { Name = "A" });
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SaveAsync(context, async: true, cancellation.Token));

        Assert.Equal(cancellation.Token, exception.CancellationToken);
    }

    [Theory]
    [InlineData(HttpRequestError.ConnectionError, false)]
    [InlineData(HttpRequestError.ResponseEnded, true)]
    public async Task A_network_failure_says_whether_the_save_may_have_been_applied(HttpRequestError error, bool unknown)
    {
        _respond = _ => throw new HttpRequestException(error, "network");
        await using var services = BuildServices(timeout: TimeSpan.FromMinutes(1));
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CrmContext>();
        context.Accounts.Add(new Account { Name = "A" });

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());

        Assert.IsType<HttpRequestException>(exception.InnerException);
        Assert.StartsWith("Saving changes to Salesforce failed: network.", exception.Message);   // a sentence, whatever follows it
        Assert.Equal(unknown, exception.Message.Contains("may or may not have been saved"));
    }

    [Theory]
    [InlineData(400, """[{"errorCode":"MALFORMED_ID","message":"bad id"}]""", false)]
    [InlineData(502, "<html>Bad gateway</html>", true)]
    [InlineData(200, "<html>Maintenance</html>", true)]
    public async Task An_error_or_unreadable_answer_to_a_save_is_a_DbUpdateException(int status, string body, bool unknown)
    {
        _respond = _ => Json(body, (HttpStatusCode)status);
        await using var services = BuildServices(timeout: TimeSpan.FromMinutes(1));
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CrmContext>();
        context.Accounts.Add(new Account { Name = "A" });

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());

        Assert.IsAssignableFrom<SalesforceException>(exception.InnerException);
        Assert.Equal(unknown, exception.Message.Contains("may or may not have been saved"));
    }

    [Fact]
    public async Task A_bulk_save_s_timeouts_mark_records_only_once_the_job_started()
    {
        await using var services = BuildServices(bulkThreshold: 2);

        // The job couldn't be created: nothing was sent, so saving again is safe.
        await using (var scope = services.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<CrmContext>();
            context.Accounts.AddRange(new Account { Name = "A" }, new Account { Name = "B" });
            var exception = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            Assert.IsType<TimeoutException>(exception.InnerException);
            exception = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            Assert.IsType<TimeoutException>(exception.InnerException);
            await Assert.ThrowsAsync<DbUpdateException>(() => context.Accounts.BulkInsertAsync([new Account { Name = "C" }]));
        }

        // The job ran, and reading its results timed out.
        _respond = r => r.RequestUri!.AbsolutePath.EndsWith("Results/", StringComparison.Ordinal) ? null
            : Json("""{"id":"750J","state":"JobComplete"}""");
        await using (var scope = services.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<CrmContext>();
            context.Accounts.AddRange(new Account { Name = "A" }, new Account { Name = "B" });
            var exception = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            Assert.Contains("unknown outcome", exception.Message);
            Assert.Equal("unanswered", await DocumentedErrorHandlingTests.HandleAsync(() => throw exception));
            Assert.Contains("outcome is unknown", (await Assert.ThrowsAsync<InvalidOperationException>(() => context.SaveChangesAsync())).Message);
        }
    }

    /// <summary>The headers came, and the body never does.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_stalled_body_is_a_timeout_of_the_query_or_save(bool async)
    {
        _respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StalledStream()) };
        await using var services = BuildServices(timeout: TimeSpan.FromSeconds(1));
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CrmContext>();

        await Assert.ThrowsAsync<TimeoutException>(async () => _ = async ? await context.Accounts.ToListAsync() : context.Accounts.ToList());

        context.Accounts.Add(new Account { Name = "A" });
        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => SaveAsync(context, async));
        Assert.IsType<TimeoutException>(exception.InnerException);
        Assert.Contains("may or may not have been saved", exception.Message);
    }

    /// <summary>Never returns from a read until it's canceled or disposed, as a connection's.</summary>
    private sealed class StalledStream : Stream
    {
        private readonly ManualResetEventSlim _disposed = new();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count)
        {
            _disposed.Wait();
            throw new IOException("disposed");
        }

        protected override void Dispose(bool disposing) => _disposed.Set();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static HttpResponseMessage Csv(string content)
        => new(HttpStatusCode.OK) { Content = new StringContent(content, System.Text.Encoding.UTF8, "text/csv") };

    /// <summary>
    /// A refused record that can't be matched to its entity: it wasn't saved when the results account for every record,
    /// and otherwise it can't be told from one whose outcome is unknown.
    /// </summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(0, true)]
    public async Task A_refused_record_that_isn_t_matched_can_be_saved_again_if_all_are_accounted_for(int unprocessed, bool unknown)
    {
        BulkJobFailing("none", "");
        var respond = _respond;
        _respond = r => r.RequestUri!.AbsolutePath.EndsWith("failedResults/", StringComparison.Ordinal)
                ? Csv("\"sf__Id\",\"sf__Error\",\"Name\"\n\"\",\"INVALID_FIELD:no:Name\",\"changed by Salesforce\"\n")
            : r.RequestUri.AbsolutePath.EndsWith("unprocessedrecords/", StringComparison.Ordinal) ? Csv("\"Name\"\n" + (unprocessed == 1 ? "\"C\"\n" : ""))
            : respond(r);
        await using var services = BuildServices(bulkThreshold: 2);
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CrmContext>();
        context.Accounts.AddRange(new Account { Name = "A" }, new Account { Name = "B" }, new Account { Name = "C" });

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());

        Assert.Contains("INVALID_FIELD:no", exception.Message);
        Assert.Equal(unknown, exception.Message.Contains("2 record(s) have an unknown outcome"));
        Assert.Equal(2, context.ChangeTracker.Entries().Count(e => e.State == EntityState.Added));
    }

    /// <summary>A bulk job that ran, then failed at a phase with a network error or a 503.</summary>
    private void BulkJobFailing(string phase, string how)
        => _respond = r =>
        {
            var path = r.RequestUri!.AbsolutePath;
            if (path.EndsWith("/query", StringComparison.Ordinal))
            {
                return Json("""{"totalSize":1,"done":true,"records":[{"attributes":{"type":"Account"},"Id":"001000000000001AAA"}]}""");
            }

            var at = r.Method == HttpMethod.Put ? "upload"
                : r.Method == HttpMethod.Get && path.EndsWith("/750J/", StringComparison.Ordinal) ? "state"
                : path.TrimEnd('/').Split('/')[^1];
            return at == phase
                ? how == "503" ? Json("Service Unavailable", HttpStatusCode.ServiceUnavailable) : throw new HttpRequestException(HttpRequestError.ResponseEnded, "network")
                : at switch
                {
                    "successfulResults" => Csv("\"sf__Id\",\"sf__Created\",\"Name\"\n\"001000000000001AAA\",\"true\",\"A\"\n"),
                    "failedResults" => Csv("\"sf__Id\",\"sf__Error\",\"Name\"\n"),
                    "unprocessedrecords" => Csv("\"Name\"\n"),
                    _ => Json("""{"id":"750J","state":"JobComplete"}""")
                };
        };

    [Theory]
    [InlineData("upload", "network", true, 0)]
    [InlineData("state", "network", true, 2)]
    [InlineData("state", "503", false, 2)]
    [InlineData("successfulResults", "503", true, 2)]
    [InlineData("failedResults", "network", true, 1)]     // the first record is known to be saved
    [InlineData("unprocessedrecords", "network", false, 1)]
    public async Task A_bulk_save_never_sends_again_what_a_started_job_may_have_saved(string phase, string how, bool async, int unknown)
    {
        BulkJobFailing(phase, how);
        await using var services = BuildServices(bulkThreshold: 2, timeout: TimeSpan.FromMinutes(1));
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CrmContext>();
        var first = new Account { Name = "A" };
        context.Accounts.AddRange(first, new Account { Name = "B" });

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => SaveAsync(context, async));

        Assert.IsType<SalesforceBulkException>(exception.InnerException);
        Assert.Contains("750J", exception.Message);
        Assert.Equal(unknown > 0, exception.Message.Contains($"{unknown} record(s) have an unknown outcome"));
        Assert.Equal(unknown == 1 ? EntityState.Unchanged : EntityState.Added, context.Entry(first).State);
        Assert.Equal(unknown == 1 ? "001000000000001AAA" : null, unknown == 1 ? first.Id : null);

        // Saving again is refused before anything is sent, unless the job never started.
        _requests.Clear();
        if (unknown > 0)
        {
            Assert.Contains("outcome is unknown", (await Assert.ThrowsAsync<InvalidOperationException>(() => SaveAsync(context, async))).Message);
            Assert.Empty(_requests);
        }
        else
        {
            await Assert.ThrowsAsync<DbUpdateException>(() => SaveAsync(context, async));
            Assert.NotEmpty(_requests);
        }
    }

    /// <summary>Results that were read, but don't mention every record: not proof that the others weren't saved.</summary>
    [Fact]
    public async Task Records_missing_from_a_bulk_job_s_results_have_an_unknown_outcome()
    {
        BulkJobFailing("none", "");
        await using var services = BuildServices(bulkThreshold: 2);
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CrmContext>();
        context.Accounts.AddRange(new Account { Name = "A" }, new Account { Name = "B" }, new Account { Name = "C" });
        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());

        Assert.Contains("2 record(s) have an unknown outcome", exception.Message);
    }

    [Theory]
    [InlineData("insert", "state", "network")]
    [InlineData("insert", "successfulResults", "503")]
    [InlineData("upsert", "state", "503")]
    [InlineData("upsert", "failedResults", "network")]
    [InlineData("update", "state", "network")]
    [InlineData("update", "successfulResults", "503")]
    [InlineData("delete", "state", "503")]
    [InlineData("delete", "failedResults", "network")]
    [InlineData("update sync", "state", "network")]
    [InlineData("delete sync", "successfulResults", "503")]
    public async Task Bulk_methods_say_that_a_started_job_s_outcome_isn_t_known(string method, string phase, string how)
    {
        BulkJobFailing(phase, how);
        await using var services = BuildServices(timeout: TimeSpan.FromMinutes(1));
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CrmContext>();
        var accounts = context.Accounts;
        var account = new Account { Name = "A" };
        var imported = new Imported { Name = "A" };

        var exception = await Assert.ThrowsAsync<DbUpdateException>(async () => _ = method switch
        {
            "insert" => await accounts.BulkInsertAsync([account]),
            "upsert" => await context.Imports.BulkUpsertAsync([imported]),
            "update" => await accounts.WithBulkApi().ExecuteUpdateAsync(s => s.SetProperty(a => a.Name, "A")),
            "delete" => await accounts.WithBulkApi().ExecuteDeleteAsync(),
            "update sync" => accounts.WithBulkApi().ExecuteUpdate(s => s.SetProperty(a => a.Name, "A")),
            _ => accounts.WithBulkApi().ExecuteDelete()
        });

        Assert.Contains("Whether job 750J processed", exception.Message);
        Assert.Contains("750J", Assert.IsType<SalesforceBulkException>(exception.InnerException).PartialResult.JobIds);
        // An inserted record whose result was read has its Id.
        Assert.Equal(method is "insert" or "upsert" && phase == "failedResults" ? "001000000000001AAA" : null, account.Id ?? imported.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_ExecuteUpdate_s_timeout_doesn_t_say_nothing_changed(bool async)
    {
        _respond = r => r.Method == HttpMethod.Get
            ? Json("""{"totalSize":1,"done":true,"records":[{"attributes":{"type":"Account"},"Id":"001000000000001AAA"}]}""")
            : null;
        await using var services = BuildServices();
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CrmContext>();

        var exception = await Assert.ThrowsAsync<DbUpdateException>(async () => _ = async
            ? await context.Accounts.ExecuteUpdateAsync(s => s.SetProperty(a => a.Name, "x"))
            : context.Accounts.ExecuteUpdate(s => s.SetProperty(a => a.Name, "x")));

        Assert.IsType<TimeoutException>(exception.InnerException);
        Assert.Contains("may or may not have been updated", exception.Message);
        Assert.DoesNotContain("No records were changed", exception.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_partial_save_whose_request_fails_carries_the_records_refused_before_it(bool async)
    {
        // The first request refuses its first record, the second never gets an answer.
        var saves = 0;
        _respond = r =>
        {
            if (r.Method == HttpMethod.Get || saves++ > 0)
            {
                return null;
            }

            using var sent = System.Text.Json.JsonDocument.Parse(r.Content!.ReadAsStringAsync().Result);
            var results = sent.RootElement.GetProperty("records").EnumerateArray().Select((_, i) => i == 0
                ? """{"success":false,"errors":[{"statusCode":"REQUIRED_FIELD_MISSING","message":"Name is missing","fields":["Name"]}]}"""
                : $$"""{"id":"001000000000{{i:D3}}AAA","success":true,"errors":[]}""");
            return Json("[" + string.Join(",", results) + "]");
        };
        await using var services = BuildServices();
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CrmContext>();
        var accounts = Enumerable.Range(0, 250).Select(i => new Account { Name = "A" + i }).ToList();
        context.Accounts.AddRange(accounts);

        var exception = await Assert.ThrowsAsync<SalesforcePartialSaveException>(async () => _ = async
            ? await context.SaveChangesPartialAsync()
            : context.SaveChangesPartial());

        var failure = Assert.Single(exception.Failures);
        Assert.Contains("Name is missing", failure.Message);
        // The cause, where any save's exception has it.
        Assert.IsType<TimeoutException>(exception.InnerException);
        Assert.Contains("may or may not have been saved", exception.Message);
        Assert.Equal("unanswered", await DocumentedErrorHandlingTests.HandleAsync(() => throw exception));
        Assert.Equal(50, exception.Entries.Count);
        Assert.Equal(51, context.ChangeTracker.Entries().Count(e => e.State == EntityState.Added));

        // Without refusals, the request's own exception.
        context.ChangeTracker.Clear();
        context.Accounts.Add(new Account { Name = "Z" });
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesPartialAsync());
    }

    [Fact]
    public async Task A_partial_save_exception_can_be_made_in_a_test()
    {
        await using var context = new CrmContext(new DbContextOptionsBuilder<CrmContext>().UseSalesforceInMemory(new InMemorySalesforceOrg()).Options);
        var entry = context.Add(new Account { Name = "A" });
        var cause = new TimeoutException();

        var exception = new SalesforcePartialSaveException("failed", [new SalesforceSaveFailure(entry, [new SalesforceError("DUPLICATE_VALUE", "dup")])], [entry], cause);

        Assert.Equal(("DUPLICATE_VALUE: dup", cause), (exception.Failures.Single().Message, exception.InnerException));
        Assert.Same(entry, exception.Entries.Single());
    }

    [Fact]
    public async Task A_record_refused_inside_a_successful_response_has_no_status()
    {
        _respond = r => Json("""[{"success":false,"errors":[{"statusCode":"REQUIRED_FIELD_MISSING","message":"missing","fields":[]}]}""" +
                             string.Concat(Enumerable.Repeat(""",{"id":"001000000000001AAA","success":true,"errors":[]}""", 199)) + "]");
        await using var services = BuildServices(timeout: TimeSpan.FromMinutes(1), collections: true);
        await using var scope = services.CreateAsyncScope();
        var client = scope.ServiceProvider.GetRequiredService<ISalesforceClient>();

        var results = await client.CreateRecordsAsync(Enumerable.Range(0, 200).Select(_ => new SalesforceNewRecord("Account", new Dictionary<string, object?>())).ToList());
        Assert.False(results[0].IsSuccess);

        var context = scope.ServiceProvider.GetRequiredService<CrmContext>();
        context.Accounts.AddRange(Enumerable.Range(0, 200).Select(i => new Account { Name = "A" + i }));
        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        Assert.Null(Assert.IsType<SalesforceApiException>(exception.InnerException).StatusCode);
    }

    /// <summary>How signing in fails: no answer, a server error, or something that isn't a token.</summary>
    private static Func<HttpResponseMessage?> SignInFailure(string how) => how switch
    {
        "timeout" => () => null,
        "503" => () => Json("Service Unavailable", HttpStatusCode.ServiceUnavailable),
        "malformed" => () => Json("<html>Maintenance</html>"),
        "refused" => () => Json("""{"error":"invalid_grant","error_description":"expired"}""", HttpStatusCode.BadRequest),
        _ => throw new HttpRequestException(HttpRequestError.ResponseEnded, "network")
    };

    public static TheoryData<string, bool> SignInFailures()
    {
        var data = new TheoryData<string, bool>();
        foreach (var how in new[] { "timeout", "503", "malformed", "refused", "network" })
        {
            data.Add(how, true);
            data.Add(how, false);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(SignInFailures))]
    public async Task A_save_that_couldn_t_sign_in_was_not_applied(string how, bool async)
    {
        _signIn = how == "network" ? () => SignInFailure(how)() : SignInFailure(how);
        await using var services = BuildServices(timeout: how == "timeout" ? null : TimeSpan.FromMinutes(1));
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CrmContext>();
        context.Accounts.Add(new Account { Name = "A" });

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => SaveAsync(context, async));

        Assert.True(exception.InnerException is SalesforceException or TimeoutException or HttpRequestException);
        Assert.DoesNotContain("may or may not have been saved", exception.Message);
        Assert.DoesNotContain("may still have been applied", exception.Message);
        Assert.Empty(_requests);
    }

    /// <summary>
    /// The first request is saved; the second is rejected with a 401, and signing in again fails: it wasn't applied either, but
    /// the first one's records are.
    /// </summary>
    [Theory]
    [MemberData(nameof(SignInFailures))]
    public async Task A_later_request_that_couldn_t_sign_in_again_still_says_what_was_saved_before(string how, bool async)
    {
        var saves = 0;
        _respond = r =>
        {
            if (r.Method == HttpMethod.Get)
            {
                return Json("[]");
            }

            if (saves++ > 0)
            {
                _signIn = () => SignInFailure(how)();
                return Json("""[{"errorCode":"INVALID_SESSION_ID","message":"expired"}]""", HttpStatusCode.Unauthorized);
            }

            using var sent = System.Text.Json.JsonDocument.Parse(r.Content!.ReadAsStringAsync().Result);
            return Json("[" + string.Join(",", sent.RootElement.GetProperty("records").EnumerateArray()
                .Select((_, i) => $$"""{"id":"001000000000{{i:D3}}AAA","success":true,"errors":[]}""")) + "]");
        };
        await using var services = BuildServices(timeout: how == "timeout" ? null : TimeSpan.FromMinutes(1), collections: true);
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CrmContext>();
        context.Accounts.AddRange(Enumerable.Range(0, 250).Select(i => new Account { Name = "A" + i }));

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => SaveAsync(context, async));

        Assert.DoesNotContain("may or may not have been saved", exception.Message);
        Assert.Contains("200", exception.Message);
        Assert.DoesNotContain("No changes were saved", exception.Message);
        Assert.Equal(50, exception.Entries.Count);
        Assert.Equal(50, context.ChangeTracker.Entries().Count(e => e.State == EntityState.Added));
    }

    [Theory]
    [InlineData("first", true)]
    [InlineData("first", false)]
    [InlineData("next", true)]
    [InlineData("next", false)]
    public async Task An_ExecuteDelete_whose_records_can_t_be_read_changed_nothing(string fails, bool async)
    {
        const string page = """{"totalSize":2,"done":false,"nextRecordsUrl":"/services/data/v67.0/query/01g-1","records":[{"attributes":{"type":"Account"},"Id":"001000000000001AAA"}]}""";
        await using var services = BuildServices();
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CrmContext>();

        foreach (var (failure, type) in new (Func<HttpResponseMessage?>, Type)[]
                 {
                     (() => null, typeof(TimeoutException)),
                     (() => throw new HttpRequestException(HttpRequestError.ResponseEnded, "network"), typeof(HttpRequestException)),
                     (() => Json("<html/>"), typeof(SalesforceException)),
                     (() => Json("""[{"errorCode":"INVALID_FIELD","message":"no such column"}]""", HttpStatusCode.BadRequest), typeof(SalesforceApiException))
                 })
        {
            _requests.Clear();
            _respond = r => fails == "first" || r.RequestUri!.AbsolutePath.Contains("/query/01g") ? failure() : Json(page);

            var exception = await Assert.ThrowsAsync<DbUpdateException>(async () => _ = async
                ? await context.Accounts.ExecuteDeleteAsync()
                : context.Accounts.ExecuteDelete());

            Assert.IsType(type, exception.InnerException);
            Assert.Contains("No records were changed", exception.Message);
            Assert.DoesNotContain("may or may not", exception.Message);
            Assert.Equal(fails == "first" ? 1 : 2, _requests.Count);
        }
    }

    [Fact]
    public async Task An_ExecuteUpdate_that_couldn_t_sign_in_again_changed_nothing()
    {
        _respond = r =>
        {
            if (r.Method == HttpMethod.Get)
            {
                return Json("""{"totalSize":1,"done":true,"records":[{"attributes":{"type":"Account"},"Id":"001000000000001AAA"}]}""");
            }

            _signIn = () => null;
            return Json("[]", HttpStatusCode.Unauthorized);
        };
        await using var services = BuildServices();
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CrmContext>();

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => context.Accounts.ExecuteUpdateAsync(s => s.SetProperty(a => a.Name, "x")));

        Assert.Contains("No records were changed", exception.Message);
        Assert.DoesNotContain("may or may not", exception.Message);
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class Handler(SalesforceRequestFailureTests test) : HttpMessageHandler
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

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
        public DbSet<Imported> Imports => Set<Imported>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Imported>().Property(i => i.Name).IsSalesforceExternalId();
    }

    private class Imported
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
    }
}
