using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Sussman.Salesforce.Authentication;
using Sussman.Salesforce.Configuration;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;

namespace Sussman.Salesforce.Tests;

/// <summary>Calling Salesforce as the current user (ISalesforceUserContext), and the health check.</summary>
public class UserContextAndHealthTests
{
    private static readonly string PrivateKeyPem = RSA.Create(2048).ExportPkcs8PrivateKeyPem();

    private readonly List<string> _tokenRequestsFor = [];
    private readonly List<string?> _dataAuthorizations = [];
    private Func<HttpRequestMessage, HttpResponseMessage> _respond = _ => Json(HttpStatusCode.OK, """{"totalSize":0,"done":true,"records":[]}""");

    private ServiceProvider BuildServices(SalesforceAuthenticationFlow flow, Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection()
            .AddSalesforceClient(c =>
            {
                c.DomainUrl = "https://acme.my.salesforce.com";
                c.Authentication = flow == SalesforceAuthenticationFlow.JwtBearer
                    ? new SalesforceAuthenticationConfig { Flow = flow, ClientId = "key", Username = "integration@acme.com", PrivateKey = PrivateKeyPem }
                    : new SalesforceAuthenticationConfig { Flow = flow, ClientId = "key", ClientSecret = "secret" };
                c.Resilience.MaxRetryAttempts = 0;
            }).Services
            .ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => new StubHandler(async request =>
            {
                if (request.RequestUri!.AbsolutePath == "/services/oauth2/token")
                {
                    // The token is named after the user the JWT assertion is for (or the app, for client credentials).
                    var form = await request.Content!.ReadAsStringAsync();
                    var subject = "app";
                    if (form.Split('&').FirstOrDefault(p => p.StartsWith("assertion=")) is { } assertion)
                    {
                        using var claims = JsonDocument.Parse(Base64Url.DecodeFromChars(Uri.UnescapeDataString(assertion[10..]).Split('.')[1]));
                        subject = claims.RootElement.GetProperty("sub").GetString()!;
                    }

                    lock (_tokenRequestsFor)
                    {
                        _tokenRequestsFor.Add(subject);
                    }

                    return Json(HttpStatusCode.OK, $$"""{"access_token":"token-{{subject}}","instance_url":"https://acme.my.salesforce.com"}""");
                }

                lock (_dataAuthorizations)
                {
                    _dataAuthorizations.Add(request.Headers.Authorization?.Parameter);
                }

                return _respond(request);
            })));
        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task Each_request_acts_as_its_user_with_tokens_cached_per_user()
    {
        var user = new TestUserContext();
        await using var services = BuildServices(SalesforceAuthenticationFlow.JwtBearer, s => s.AddSingleton<ISalesforceUserContext>(user));

        // One client, as a singleton or a pooled context would hold it: the user is read on every call.
        var client = services.GetRequiredService<ISalesforceClient>();
        foreach (var name in new[] { "jane@acme.com", "bob@acme.com", "JANE@acme.com", null })
        {
            user.Current = name;
            await client.ExecuteSoqlAsync("SELECT Id FROM Account");
        }

        Assert.Equal(["token-jane@acme.com", "token-bob@acme.com", "token-jane@acme.com", "token-integration@acme.com"], _dataAuthorizations);
        Assert.Equal(["jane@acme.com", "bob@acme.com", "integration@acme.com"], _tokenRequestsFor);
    }

    [Fact]
    public async Task The_health_check_runs_as_the_integration_user()
    {
        _respond = _ => Json(HttpStatusCode.OK, """{"DailyApiRequests":{"Max":15000,"Remaining":14000}}""");
        var user = new TestUserContext { Current = "jane@acme.com" };
        await using var services = BuildServices(SalesforceAuthenticationFlow.JwtBearer,
            s => s.AddSingleton<ISalesforceUserContext>(user).AddHealthChecks().AddSalesforce());

        var report = await services.GetRequiredService<HealthCheckService>().CheckHealthAsync();

        Assert.Equal(HealthStatus.Healthy, report.Status);
        Assert.Equal(["token-integration@acme.com"], _dataAuthorizations);
    }

    [Fact]
    public async Task A_token_the_user_supplies_is_used_as_is_and_not_refreshed()
    {
        _respond = _ => Json(HttpStatusCode.Unauthorized, """[{"message":"Session expired or invalid","errorCode":"INVALID_SESSION_ID"}]""");
        await using var services = BuildServices(SalesforceAuthenticationFlow.ClientCredentials, s => s.AddSingleton<ISalesforceUserContext>(
            new TestUserContext { Token = new SalesforceToken { AccessToken = "user-session", InstanceUrl = "https://acme.my.salesforce.com" } }));

        var exception = await Assert.ThrowsAsync<SalesforceApiException>(() =>
            services.GetRequiredService<ISalesforceClient>().ExecuteSoqlAsync("SELECT Id FROM Account"));

        Assert.Equal("INVALID_SESSION_ID", exception.ErrorCode);
        Assert.Equal(["user-session"], _dataAuthorizations);
        Assert.Empty(_tokenRequestsFor);
    }

    [Fact]
    public async Task Acting_as_a_user_needs_the_JWT_bearer_flow()
    {
        await using var services = BuildServices(SalesforceAuthenticationFlow.ClientCredentials, s => s.AddSingleton<ISalesforceUserContext>(
            new TestUserContext { Current = "jane@acme.com" }));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            services.GetRequiredService<ISalesforceClient>().ExecuteSoqlAsync("SELECT Id FROM Account"));

        Assert.Contains("requires the JWT bearer flow", exception.Message);
    }

    [Fact]
    public async Task Synchronous_calls_act_as_the_user_too()
    {
        await using var services = BuildServices(SalesforceAuthenticationFlow.JwtBearer, s => s.AddSingleton<ISalesforceUserContext>(
            new TestUserContext { Current = "jane@acme.com" }));

        ((ISalesforceSyncClient)services.GetRequiredService<ISalesforceClient>()).ExecuteSoql("SELECT Id FROM Account");

        Assert.Equal(["token-jane@acme.com"], _dataAuthorizations);
    }

    [Theory]
    [InlineData("""{"DailyApiRequests":{"Max":15000,"Remaining":14000},"DataStorageMB":{"Max":5,"Remaining":5}}""", HealthStatus.Healthy, "14000 of 15000")]
    [InlineData("""{"DailyApiRequests":{"Max":15000,"Remaining":1000}}""", HealthStatus.Degraded, "14000 of 15000 requests (93%)")]
    [InlineData("""{"DataStorageMB":{"Max":5,"Remaining":5}}""", HealthStatus.Healthy, "reachable")]
    public async Task Health_check_reports_API_usage(string limits, HealthStatus status, string description)
    {
        _respond = request => request.RequestUri!.AbsolutePath.EndsWith("/limits")
            ? Json(HttpStatusCode.OK, limits)
            : Json(HttpStatusCode.NotFound, "[]");
        await using var services = BuildServices(SalesforceAuthenticationFlow.ClientCredentials, s => s.AddHealthChecks().AddSalesforce());

        var report = await services.GetRequiredService<HealthCheckService>().CheckHealthAsync();

        var entry = report.Entries["salesforce"];
        Assert.Equal(status, entry.Status);
        Assert.Contains(description, entry.Description);
    }

    [Fact]
    public async Task Health_check_fails_when_Salesforce_rejects_the_call()
    {
        _respond = _ => Json(HttpStatusCode.Forbidden, """[{"message":"API is disabled for this user","errorCode":"API_DISABLED_FOR_ORG"}]""");
        await using var services = BuildServices(SalesforceAuthenticationFlow.ClientCredentials,
            s => s.AddHealthChecks().AddSalesforce(failureStatus: HealthStatus.Degraded, tags: ["ready"]));

        var report = await services.GetRequiredService<HealthCheckService>().CheckHealthAsync();

        var entry = report.Entries["salesforce"];
        Assert.Equal(HealthStatus.Degraded, entry.Status);
        Assert.Contains("API is disabled", entry.Description);
        Assert.Equal(["ready"], entry.Tags);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    /// <summary>Like a context reading the current web request: the user is ambient (async-local), not per instance.</summary>
    private sealed class TestUserContext : ISalesforceUserContext
    {
        private readonly AsyncLocal<string?> _current = new();

        public string? Current { get => _current.Value; set => _current.Value = value; }
        public string? Username => Current;
        public SalesforceToken? Token { get; init; }

        public ValueTask<SalesforceToken?> GetAccessTokenAsync(CancellationToken cancellationToken) => ValueTask.FromResult(Token);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await respond(request);
            response.RequestMessage = request;
            return response;
        }

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
            => SendAsync(request, cancellationToken).GetAwaiter().GetResult();
    }
}

