using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Configuration;
using Sussman.Salesforce.Rest;

namespace Sussman.Salesforce.Tests;

/// <summary>AddSalesforceConnections: a connection per key (tenant), created on first use from the factory's details.</summary>
public class DynamicConnectionTests
{
    private readonly List<string> _requests = [];
    private readonly List<object> _asked = [];

    private HttpResponseMessage Respond(HttpRequestMessage request)
    {
        var host = request.RequestUri!.Host;
        lock (_requests)
        {
            _requests.Add($"{host} {request.RequestUri.AbsolutePath}");
        }

        return request.RequestUri.AbsolutePath == "/services/oauth2/token"
            ? Json($$"""{"access_token":"token-{{host}}","instance_url":"https://{{host}}","id":"i","token_type":"Bearer","issued_at":"0","signature":"s"}""")
            : Json($$"""{"totalSize":1,"done":true,"records":[{"Name":"{{host}}"}]}""");
    }

    private static HttpResponseMessage Json(string json)
        => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private ServiceProvider BuildServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new TenantStore(new Dictionary<string, string> { ["acme"] = "acme.my.salesforce.com", ["globex"] = "globex.my.salesforce.com" }));
        services.AddSalesforceConnections((sp, tenant) =>
            {
                lock (_asked)
                {
                    _asked.Add(tenant);
                }

                return sp.GetRequiredService<TenantStore>().Hosts.TryGetValue((string)tenant, out var host)
                    ? new SalesforceConfig { DomainUrl = $"https://{host}", Authentication = new SalesforceAuthenticationConfig { ClientId = "id", ClientSecret = "secret" } }
                    : null;
            })
            .AddRestClient()
            .AddBulkClient()
            .Services.ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => new StubHandler(Respond)));

        // A connection registered by key takes precedence for it.
        services.AddKeyedSalesforce("fixed", c =>
            {
                c.DomainUrl = "https://fixed.my.salesforce.com";
                c.Authentication = new SalesforceAuthenticationConfig { ClientId = "id", ClientSecret = "secret" };
            })
            .AddRestClient()
            .Services.ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => new StubHandler(Respond)));
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private sealed record TenantStore(Dictionary<string, string> Hosts);

    [Fact]
    public async Task Each_tenant_gets_its_own_connection_once()
    {
        await using var services = BuildServices();

        foreach (var _ in Enumerable.Range(0, 2))
        {
            await using var scope = services.CreateAsyncScope();
            foreach (var tenant in new[] { "acme", "globex", "fixed" })
            {
                var result = await scope.ServiceProvider.GetRequiredKeyedService<ISalesforceClient>(tenant).ExecuteSoqlAsync("SELECT Name FROM Account");
                Assert.Equal($"{tenant}.my.salesforce.com", result.Records[0].GetProperty("Name").GetString());
            }
        }

        // The details are asked for once per tenant; each signs in once (its own token cache).
        Assert.Equal(["acme", "globex"], _asked);
        Assert.Equal(3, _requests.Count(r => r.EndsWith("/services/oauth2/token")));
        Assert.Equal("https://acme.my.salesforce.com", services.GetRequiredKeyedService<SalesforceConfig>("acme").DomainUrl);
        Assert.NotSame(services.GetRequiredKeyedService<SalesforceApiLimits>("acme"), services.GetRequiredKeyedService<SalesforceApiLimits>("globex"));
        await using var bulkScope = services.CreateAsyncScope();
        Assert.NotNull(bulkScope.ServiceProvider.GetRequiredKeyedService<ISalesforceBulkClient>("acme"));
    }

    [Fact]
    public async Task An_unknown_tenant_fails_clearly_and_is_asked_again()
    {
        await using var services = BuildServices();
        await using var scope = services.CreateAsyncScope();

        var exception = Assert.Throws<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredKeyedService<ISalesforceClient>("initech"));
        Assert.Contains("no Salesforce connection for 'initech'", exception.Message);

        // Added since: found on the next resolution.
        services.GetRequiredService<TenantStore>().Hosts["initech"] = "initech.my.salesforce.com";
        await using var next = services.CreateAsyncScope();
        Assert.NotNull(next.ServiceProvider.GetRequiredKeyedService<ISalesforceClient>("initech"));
        Assert.Equal(["initech", "initech"], _asked);
    }

    [Fact]
    public async Task The_factory_runs_in_a_scope_of_its_own_whatever_resolves_first()
    {
        var services = new ServiceCollection();
        services.AddScoped<ScopedStore>();
        services.AddSalesforceConnections((sp, tenant) => sp.GetRequiredService<ScopedStore>().Config((string)tenant)).AddRestClient();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        // A singleton first (e.g. a limits endpoint), not a scope: the scoped store still resolves, and is disposed.
        Assert.Equal("https://acme.my.salesforce.com", provider.GetRequiredKeyedService<SalesforceConfig>("acme").DomainUrl);
        Assert.Equal(1, ScopedStore.Disposed);
    }

    [Fact]
    public async Task Invalid_details_aren_t_kept()
    {
        var calls = 0;
        var services = new ServiceCollection();
        services.AddSalesforceConnections((_, _) => new SalesforceConfig
            {
                DomainUrl = ++calls == 1 ? "not a url" : "https://acme.my.salesforce.com",
                Authentication = new SalesforceAuthenticationConfig { ClientId = "id", ClientSecret = "secret" }
            })
            .AddRestClient();
        await using var provider = services.BuildServiceProvider();

        Assert.ThrowsAny<Exception>(() => provider.GetRequiredKeyedService<SalesforceConfig>("acme"));
        Assert.Equal("https://acme.my.salesforce.com", provider.GetRequiredKeyedService<SalesforceConfig>("acme").DomainUrl);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task A_registered_key_has_only_its_own_clients()
    {
        await using var services = BuildServices();
        await using var scope = services.CreateAsyncScope();

        // "fixed" (AddKeyedSalesforce) has no bulk client; the factory's connections have one.
        var exception = Assert.Throws<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredKeyedService<ISalesforceBulkClient>("fixed"));
        Assert.Contains("'fixed' (AddKeyedSalesforce) has no ISalesforceBulkClient", exception.Message);
    }

    [Fact]
    public async Task No_connection_is_created_after_disposal()
    {
        var services = BuildServices();
        var connections = services.GetRequiredService<SalesforceDynamicConnections>();
        await services.DisposeAsync();

        Assert.Throws<ObjectDisposedException>(() => connections.Host("acme"));
    }

    private sealed class ScopedStore : IDisposable
    {
        public static int Disposed;

        public SalesforceConfig Config(string tenant)
            => new() { DomainUrl = $"https://{tenant}.my.salesforce.com", Authentication = new SalesforceAuthenticationConfig { ClientId = "id", ClientSecret = "secret" } };

        public void Dispose() => Interlocked.Increment(ref Disposed);
    }

    [Fact]
    public void One_factory_per_application()
    {
        var services = new ServiceCollection();
        services.AddSalesforceConnections((_, _) => null);
        Assert.Contains("one factory", Assert.Throws<InvalidOperationException>(() => services.AddSalesforceConnections((_, _) => null)).Message);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request);
    }
}
