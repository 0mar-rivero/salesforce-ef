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
            Assert.Contains("outcome is unknown", (await Assert.ThrowsAsync<InvalidOperationException>(() => context.SaveChangesAsync())).Message);
        }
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
        var request = Assert.IsType<DbUpdateException>(exception.InnerException);
        Assert.IsType<TimeoutException>(request.InnerException);
        Assert.Equal(50, exception.Entries.Count);
        Assert.Equal(request.Entries, exception.Entries);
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
        var cause = new DbUpdateException("failed", new TimeoutException());

        var exception = new SalesforcePartialSaveException("failed", [new SalesforceSaveFailure(entry, [new SalesforceError("DUPLICATE_VALUE", "dup")])], cause);

        Assert.Equal(("DUPLICATE_VALUE: dup", cause), (exception.Failures.Single().Message, exception.InnerException));
        Assert.Throws<ArgumentNullException>(() => new SalesforcePartialSaveException("failed", [], null!));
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

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class Handler(SalesforceRequestFailureTests test) : HttpMessageHandler
    {
        private HttpResponseMessage? Respond(HttpRequestMessage request)
        {
            if (request.RequestUri!.AbsolutePath == "/services/oauth2/token")
            {
                return Json("""{"access_token":"t","instance_url":"https://acme.my.salesforce.com"}""");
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
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
    }
}
