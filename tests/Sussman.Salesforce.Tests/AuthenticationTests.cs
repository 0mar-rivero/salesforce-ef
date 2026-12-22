using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Sussman.Salesforce.Authentication;
using Sussman.Salesforce.Configuration;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;

namespace Sussman.Salesforce.Tests;

public class AuthenticationTests
{
    private static readonly RSA Key = RSA.Create(2048);
    private static readonly string PrivateKeyPem = Key.ExportPkcs8PrivateKeyPem();

    private static HttpResponseMessage Json(HttpStatusCode status, string json)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Token(string instanceUrl = "https://example.my.salesforce.com")
        => Json(HttpStatusCode.OK, $$"""{"access_token":"jwt-token","instance_url":"{{instanceUrl}}","token_type":"Bearer"}""");

    [Fact]
    public async Task A_private_key_file_that_cannot_be_read_fails_naming_the_setting()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "salesforce.key");
        await using var services = new ServiceCollection()
            .AddSalesforceClient(c =>
            {
                c.DomainUrl = "https://login.salesforce.com";
                c.Authentication = new SalesforceAuthenticationConfig
                {
                    Flow = SalesforceAuthenticationFlow.JwtBearer, ClientId = "consumer-key", Username = "integration@acme.com", PrivateKeyFile = path
                };
            }).Services.BuildServiceProvider();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => services.GetRequiredService<ISalesforceClient>().ExecuteSoqlAsync("SELECT Id FROM Account"));

        Assert.Contains("Salesforce:Authentication:PrivateKeyFile", exception.Message);
        Assert.IsAssignableFrom<IOException>(exception.InnerException);
    }

    [Fact]
    public void Jwt_assertion_is_signed_with_RS256_and_has_the_required_claims()
    {
        var now = new DateTimeOffset(2024, 1, 15, 10, 30, 0, TimeSpan.Zero);

        var jwt = JwtBearerAuthenticator.CreateAssertion("consumer-key", "user@example.com", "https://login.salesforce.com", now, PrivateKeyPem);

        var parts = jwt.Split('.');
        Assert.Equal(3, parts.Length);
        Assert.Equal("""{"alg":"RS256"}""", Encoding.UTF8.GetString(Base64Url.DecodeFromChars(parts[0])));

        using var claims = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1]));
        Assert.Equal("consumer-key", claims.RootElement.GetProperty("iss").GetString());
        Assert.Equal("user@example.com", claims.RootElement.GetProperty("sub").GetString());
        Assert.Equal("https://login.salesforce.com", claims.RootElement.GetProperty("aud").GetString());
        Assert.Equal(now.AddMinutes(3).ToUnixTimeSeconds(), claims.RootElement.GetProperty("exp").GetInt64());

        Assert.True(Key.VerifyData(
            Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]),
            Base64Url.DecodeFromChars(parts[2]),
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1));
    }

    [Fact]
    public void Invalid_private_key_gives_actionable_error()
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            JwtBearerAuthenticator.CreateAssertion("id", "user", "https://login.salesforce.com", DateTimeOffset.UtcNow, "not a key"));

        Assert.Contains("PEM", exception.Message);
    }

    [Theory]
    [InlineData("https://acme.my.salesforce.com", "https://login.salesforce.com")]
    [InlineData("https://login.salesforce.com", "https://login.salesforce.com")]
    [InlineData("https://acme--dev.sandbox.my.salesforce.com", "https://test.salesforce.com")]
    [InlineData("https://test.salesforce.com", "https://test.salesforce.com")]
    public void Jwt_audience_defaults_by_environment(string domainUrl, string expected)
        => Assert.Equal(expected, JwtBearerAuthenticator.GetDefaultAudience(domainUrl));

    [Fact]
    public async Task Jwt_bearer_flow_exchanges_the_assertion_and_uses_the_instance_url()
    {
        var requests = new List<(Uri Uri, string? Body, string? Authorization)>();
        var handler = new StubHandler(async request =>
        {
            requests.Add((request.RequestUri!, request.Content == null ? null : await request.Content.ReadAsStringAsync(),
                request.Headers.Authorization?.ToString()));

            return request.RequestUri!.AbsolutePath == "/services/oauth2/token"
                ? Token(instanceUrl: "https://acme.my.salesforce.com")
                : Json(HttpStatusCode.OK, """{"totalSize":0,"done":true,"records":[]}""");
        });

        await using var services = new ServiceCollection()
            .AddSalesforceClient(c =>
            {
                // Authenticate through the generic login host; data calls must go to the org's instance.
                c.DomainUrl = "https://login.salesforce.com";
                c.Authentication = new SalesforceAuthenticationConfig
                {
                    Flow = SalesforceAuthenticationFlow.JwtBearer,
                    ClientId = "consumer-key",
                    Username = "integration@acme.com",
                    PrivateKey = PrivateKeyPem
                };
            }).Services
            .ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => handler))
            .BuildServiceProvider();

        await services.GetRequiredService<ISalesforceClient>().ExecuteSoqlAsync("SELECT Id FROM Account");

        var (tokenUri, tokenBody, _) = requests[0];
        Assert.Equal("https://login.salesforce.com/services/oauth2/token", tokenUri.AbsoluteUri);
        var form = tokenBody!.Split('&').Select(p => p.Split('=')).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
        Assert.Equal(JwtBearerAuthenticator.GrantType, form["grant_type"]);
        Assert.Equal(3, form["assertion"].Split('.').Length);

        var (queryUri, _, authorization) = requests[1];
        Assert.Equal("acme.my.salesforce.com", queryUri.Host);
        Assert.Equal("/services/data/v67.0/query", queryUri.AbsolutePath);
        Assert.Equal("Bearer jwt-token", authorization);
    }

    [Fact]
    public void Synchronous_calls_go_through_auth_retries_and_limit_tracking_with_synchronous_IO()
    {
        var syncSends = new List<string>();
        var queries = 0;
        var handler = new SyncStubHandler(
            request => request.RequestUri!.AbsolutePath == "/services/oauth2/token"
                ? Token(instanceUrl: "https://acme.my.salesforce.com")
                : throw new InvalidOperationException("Data requests must be synchronous."),
            request =>
            {
                syncSends.Add($"{request.RequestUri!.Host}{request.RequestUri.AbsolutePath} {request.Headers.Authorization}");

                // The first attempt fails transiently; the resilience pipeline retries it synchronously.
                if (queries++ == 0)
                {
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                }

                var response = Json(HttpStatusCode.OK, """{"totalSize":0,"done":true,"records":[]}""");
                response.Headers.Add("Sforce-Limit-Info", "api-usage=42/15000");
                return response;
            });

        using var services = new ServiceCollection()
            .AddSalesforceClient(c =>
            {
                c.DomainUrl = "https://login.salesforce.com";
                c.Authentication = new SalesforceAuthenticationConfig
                {
                    Flow = SalesforceAuthenticationFlow.JwtBearer, ClientId = "consumer-key", Username = "integration@acme.com", PrivateKey = PrivateKeyPem
                };
                c.Resilience.RetryDelay = TimeSpan.FromMilliseconds(1);
            }).Services
            .ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => handler))
            .BuildServiceProvider();

        var client = (ISalesforceSyncClient)services.GetRequiredService<ISalesforceClient>();
        client.ExecuteSoql("SELECT Id FROM Account");

        Assert.Equal(2, syncSends.Count);
        Assert.All(syncSends, s => Assert.Equal("acme.my.salesforce.com/services/data/v67.0/query Bearer jwt-token", s));
        Assert.Equal(42, services.GetRequiredService<SalesforceApiLimits>().Used);
    }

    private sealed class SyncStubHandler(
        Func<HttpRequestMessage, HttpResponseMessage> respondAsync,
        Func<HttpRequestMessage, HttpResponseMessage> respondSync) : HttpMessageHandler
    {
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
            => respondSync(request);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respondAsync(request));
    }

    [Fact]
    public async Task QueryAll_uses_the_queryAll_resource()
    {
        Uri? requested = null;
        var handler = new StubHandler(request =>
        {
            requested = request.RequestUri;
            return Task.FromResult(Json(HttpStatusCode.OK, """{"totalSize":0,"done":true,"records":[]}"""));
        });
        var client = new SalesforceClient(new HttpClient(handler) { BaseAddress = new Uri("https://example.my.salesforce.com/services/data/v67.0/") });

        await client.ExecuteSoqlIncludingDeletedAsync("SELECT Id FROM Account WHERE IsDeleted = TRUE");

        Assert.Equal("/services/data/v67.0/queryAll", requested!.AbsolutePath);
    }

    [Fact]
    public void Invalid_configuration_reports_every_problem()
    {
        using var services = new ServiceCollection()
            .AddSalesforceClient(c =>
            {
                c.DomainUrl = "http://not-https.example.com";
                c.ApiVersion = "v67";
                c.Authentication = new SalesforceAuthenticationConfig { Flow = SalesforceAuthenticationFlow.JwtBearer };
            }).Services
            .BuildServiceProvider();

        var exception = Assert.Throws<OptionsValidationException>(() => services.GetRequiredService<IOptions<SalesforceConfig>>().Value);

        Assert.Contains(exception.Failures, f => f.Contains("https"));
        Assert.Contains(exception.Failures, f => f.Contains("ApiVersion"));
        Assert.Contains(exception.Failures, f => f.Contains("ClientId"));
        Assert.Contains(exception.Failures, f => f.Contains("Username"));
        Assert.Contains(exception.Failures, f => f.Contains("PrivateKey"));
    }

    [Fact]
    public void Missing_client_secret_is_reported_for_client_credentials()
    {
        using var services = new ServiceCollection()
            .AddSalesforceClient(c =>
            {
                c.DomainUrl = "https://example.my.salesforce.com";
                c.Authentication = new SalesforceAuthenticationConfig { ClientId = "id" };
            }).Services
            .BuildServiceProvider();

        var exception = Assert.Throws<OptionsValidationException>(() => services.GetRequiredService<IOptions<SalesforceConfig>>().Value);
        Assert.Contains(exception.Failures, f => f.Contains("ClientSecret"));
    }

    [Fact]
    public void Token_with_only_an_access_token_deserializes()
    {
        var token = JsonSerializer.Deserialize("""{"access_token":"abc"}""", SalesforceJson.Read.Info<SalesforceToken>())!;

        Assert.Equal("abc", token.AccessToken);
        Assert.Null(token.InstanceUrl);
    }

    [Fact]
    public async Task Access_tokens_are_never_written_to_a_distributed_cache()
    {
        var handler = new StubHandler(request => Task.FromResult(request.RequestUri!.AbsolutePath == "/services/oauth2/token"
            ? Token()
            : Json(HttpStatusCode.OK, """{"totalSize":0,"done":true,"records":[]}""")));
        var distributedCache = new RecordingDistributedCache();

        // An app that uses Redis (or any IDistributedCache) for its own HybridCache entries.
        await using var services = new ServiceCollection()
            .AddSingleton<IDistributedCache>(distributedCache)
            .AddSalesforceClient(c =>
            {
                c.DomainUrl = "https://example.my.salesforce.com";
                c.Authentication = new SalesforceAuthenticationConfig { ClientId = "id", ClientSecret = "secret" };
            }).Services
            .ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => handler))
            .BuildServiceProvider();

        var client = services.GetRequiredService<ISalesforceClient>();
        await client.ExecuteSoqlAsync("SELECT Id FROM Account");
        await client.ExecuteSoqlAsync("SELECT Id FROM Account");

        Assert.Empty(distributedCache.Writes);
        // HybridCache itself may check its tag-invalidation key; the token key must never be looked up.
        Assert.DoesNotContain(distributedCache.Reads, key => key.Contains("SalesforceToken"));
        // The token is still cached in memory: one token request for two queries.
        Assert.Equal(1, handler.Requests.Count(r => r.RequestUri!.AbsolutePath == "/services/oauth2/token"));
    }

    [Fact]
    public async Task A_token_response_without_a_token_says_so()
    {
        await using var services = new ServiceCollection()
            .AddSalesforceClient(c =>
            {
                c.DomainUrl = "https://example.my.salesforce.com";
                c.Authentication = new SalesforceAuthenticationConfig { ClientId = "id", ClientSecret = "secret" };
            }).Services
            .ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => new StubHandler(
                _ => Task.FromResult(Json(HttpStatusCode.OK, """{"token_type":"Bearer"}""")))))
            .BuildServiceProvider();

        var exception = await Assert.ThrowsAsync<SalesforceException>(
            () => services.GetRequiredService<ISalesforceClient>().ExecuteSoqlAsync("SELECT Id FROM Account"));

        Assert.Contains("without an access token", exception.Message);
    }

    private sealed class RecordingDistributedCache : IDistributedCache
    {
        public List<string> Reads { get; } = [];
        public List<string> Writes { get; } = [];

        public byte[]? Get(string key)
        {
            Reads.Add(key);
            return null;
        }

        public Task<byte[]?> GetAsync(string key, CancellationToken token = default) => Task.FromResult(Get(key));

        public void Set(string key, byte[] value, DistributedCacheEntryOptions options) => Writes.Add(key);

        public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default)
        {
            Set(key, value, options);
            return Task.CompletedTask;
        }

        public void Refresh(string key)
        {
        }

        public Task RefreshAsync(string key, CancellationToken token = default) => Task.CompletedTask;

        public void Remove(string key)
        {
        }

        public Task RemoveAsync(string key, CancellationToken token = default) => Task.CompletedTask;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return respond(request);
        }
    }
}
