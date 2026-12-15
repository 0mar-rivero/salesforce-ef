using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Sussman.Salesforce.Authentication;
using Sussman.Salesforce.Configuration;
using Sussman.Salesforce.Rest;

namespace Sussman.Salesforce.Tests;

/// <summary>GetPicklistValuesAsync(..., maxAge): picklist values cached per connection, org, API version, user, object and record type.</summary>
public class PicklistCacheTests
{
    private readonly List<string> _requests = [];
    private readonly ManualTimeProvider _time = new();

    private HttpResponseMessage Respond(HttpRequestMessage request)
    {
        var host = request.RequestUri!.Host;
        if (request.RequestUri.AbsolutePath == "/services/oauth2/token")
        {
            return Json($$"""{"access_token":"token-{{host}}","instance_url":"https://{{host}}","id":"i","token_type":"Bearer","issued_at":"0","signature":"s"}""");
        }

        lock (_requests)
        {
            _requests.Add($"{host} {request.RequestUri.AbsolutePath}");
        }

        return Json($$$$"""
            {"picklistFieldValues":{"Industry":{"controllerValues":{},"defaultValue":null,
              "values":[{"label":"{{{{host}}}}","validFor":[],"value":"Banking"}]}}}
            """);
    }

    private static HttpResponseMessage Json(string json)
        => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static SalesforceConfig Config(string host, string apiVersion = "67.0")
        => new() { DomainUrl = $"https://{host}", ApiVersion = apiVersion, Authentication = new SalesforceAuthenticationConfig { ClientId = "id", ClientSecret = "secret" } };

    private ServiceProvider BuildServices(Func<HttpRequestMessage, Task<HttpResponseMessage>>? respond = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(_time);

        services.AddSalesforceClient(c =>
            {
                c.DomainUrl = "https://acme.my.salesforce.com";
                c.Authentication = new SalesforceAuthenticationConfig { ClientId = "id", ClientSecret = "secret" };
            })
            .Services.ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(
                () => new StubHandler(respond ?? (r => Task.FromResult(Respond(r))))));
        return services.BuildServiceProvider();
    }

    private static readonly TimeSpan TenMinutes = TimeSpan.FromMinutes(10);

    [Fact]
    public async Task Values_read_again_within_their_age_come_from_the_cache()
    {
        await using var services = BuildServices();

        // Clients are transient: the cache is the connection's.
        var first = await services.GetRequiredService<ISalesforceClient>().GetPicklistValuesAsync("Account", "012A", TenMinutes);
        var second = await services.GetRequiredService<ISalesforceClient>().GetPicklistValuesAsync("account", "012A", TenMinutes);

        Assert.Single(_requests);
        Assert.Same(first, second);
        Assert.Equal("Banking", second["industry"].Values.Single().Value);
        Assert.Same(services.GetRequiredService<SalesforcePicklistCache>(), ((SalesforceClient)services.GetRequiredService<ISalesforceClient>()).PicklistCache);
    }

    [Fact]
    public async Task Values_aren_t_cached_by_default()
    {
        await using var services = BuildServices();
        var client = services.GetRequiredService<ISalesforceClient>();

        await client.GetPicklistValuesAsync("Account", "012A");
        await client.GetPicklistValuesAsync("Account", "012A");
        await client.GetPicklistValuesAsync("Account", "012A", TenMinutes);

        // The plain overload neither reads from nor fills the cache.
        Assert.Equal(3, _requests.Count);
        Assert.Equal(1, services.GetRequiredService<SalesforcePicklistCache>().Count);
    }

    [Fact]
    public async Task Values_older_than_the_caller_accepts_are_read_again()
    {
        await using var services = BuildServices();
        var client = services.GetRequiredService<ISalesforceClient>();

        await client.GetPicklistValuesAsync("Account", null, TenMinutes);
        _time.Advance(TimeSpan.FromMinutes(9));
        await client.GetPicklistValuesAsync("Account", null, TenMinutes);
        Assert.Single(_requests);

        // A caller that accepts less reads again; the values it read are then the cached ones.
        await client.GetPicklistValuesAsync("Account", null, TimeSpan.FromMinutes(5));
        Assert.Equal(2, _requests.Count);

        _time.Advance(TimeSpan.FromMinutes(10));
        await client.GetPicklistValuesAsync("Account", null, TenMinutes);
        await client.GetPicklistValuesAsync("Account", null, TenMinutes);
        Assert.Equal(3, _requests.Count);

        services.GetRequiredService<SalesforcePicklistCache>().Clear();
        await client.GetPicklistValuesAsync("Account", null, TenMinutes);
        Assert.Equal(4, _requests.Count);
        Assert.Throws<ArgumentOutOfRangeException>(() => client.GetPicklistValuesAsync("Account", null, TimeSpan.Zero).GetAwaiter().GetResult());
    }

    [Fact]
    public async Task Each_record_type_and_object_has_its_own_entry()
    {
        await using var services = BuildServices();
        var client = services.GetRequiredService<ISalesforceClient>();

        foreach (var _ in Enumerable.Range(0, 2))
        {
            await client.GetPicklistValuesAsync("Account", null, TenMinutes);
            await client.GetPicklistValuesAsync("Account", SalesforceClient.MasterRecordTypeId, TenMinutes);
            await client.GetPicklistValuesAsync("Account", "012A", TenMinutes);
            await client.GetPicklistValuesAsync("Contact", "012A", TenMinutes);
        }

        // The master record type is the default.
        Assert.Equal(
            ["acme.my.salesforce.com /services/data/v67.0/ui-api/object-info/Account/picklist-values/012000000000000AAA",
             "acme.my.salesforce.com /services/data/v67.0/ui-api/object-info/Account/picklist-values/012A",
             "acme.my.salesforce.com /services/data/v67.0/ui-api/object-info/Contact/picklist-values/012A"],
            _requests);
    }

    [Fact]
    public async Task Tenants_never_share_entries()
    {
        var services = new ServiceCollection();
        services.AddSalesforceConnections((_, tenant) => (string)tenant switch
            {
                "acme" => Config("acme.my.salesforce.com"),
                "globex" => Config("globex.my.salesforce.com"),
                // Another integration user's connection to acme's org.
                _ => Config("acme.my.salesforce.com")
            })
            .AddRestClient()
            .Services.ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => new StubHandler(r => Task.FromResult(Respond(r)))));
        services.AddKeyedSalesforce("acme-v66", c =>
            {
                c.DomainUrl = "https://acme.my.salesforce.com";
                c.ApiVersion = "66.0";
                c.Authentication = new SalesforceAuthenticationConfig { ClientId = "id", ClientSecret = "secret" };
            })
            .AddRestClient()
            .Services.ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => new StubHandler(r => Task.FromResult(Respond(r)))));
        await using var provider = services.BuildServiceProvider();

        foreach (var _ in Enumerable.Range(0, 2))
        {
            await using var scope = provider.CreateAsyncScope();
            foreach (var tenant in new[] { "acme", "globex", "acme-other-user", "acme-v66" })
            {
                var values = await scope.ServiceProvider.GetRequiredKeyedService<ISalesforceClient>(tenant).GetPicklistValuesAsync("Account", "012A", TenMinutes);
                Assert.Equal(tenant.StartsWith("globex") ? "globex.my.salesforce.com" : "acme.my.salesforce.com", values["Industry"].Values[0].Label);
            }
        }

        // One read per connection, each from its own org and API version.
        Assert.Equal(
            ["acme.my.salesforce.com /services/data/v67.0/ui-api/object-info/Account/picklist-values/012A",
             "globex.my.salesforce.com /services/data/v67.0/ui-api/object-info/Account/picklist-values/012A",
             "acme.my.salesforce.com /services/data/v67.0/ui-api/object-info/Account/picklist-values/012A",
             "acme.my.salesforce.com /services/data/v66.0/ui-api/object-info/Account/picklist-values/012A"],
            _requests);

        // Each connection's cache can be cleared (resolved by its key).
        await using var clearScope = provider.CreateAsyncScope();
        var acme = clearScope.ServiceProvider.GetRequiredKeyedService<SalesforcePicklistCache>("acme");
        Assert.NotSame(acme, clearScope.ServiceProvider.GetRequiredKeyedService<SalesforcePicklistCache>("globex"));
        Assert.NotSame(acme, clearScope.ServiceProvider.GetRequiredKeyedService<SalesforcePicklistCache>("acme-v66"));
        acme.Clear();
        await clearScope.ServiceProvider.GetRequiredKeyedService<ISalesforceClient>("acme").GetPicklistValuesAsync("Account", "012A", TenMinutes);
        await clearScope.ServiceProvider.GetRequiredKeyedService<ISalesforceClient>("globex").GetPicklistValuesAsync("Account", "012A", TenMinutes);
        Assert.Equal(5, _requests.Count);
    }

    [Fact]
    public async Task Each_user_has_their_own_entries()
    {
        // Built by hand: the stub stands for the pipeline, which acts as the user.
        var user = new SwitchableUser();
        var client = new SalesforceClient(new HttpClient(new StubHandler(r => Task.FromResult(Respond(r))))
        {
            BaseAddress = new Uri("https://acme.my.salesforce.com/services/data/v67.0/")
        })
        {
            UserContext = user
        };

        // Their own token (by its identity URL, or else the token), by username (case-insensitively), and the configured user.
        user.Token = new SalesforceToken("a", Id: "https://login.salesforce.com/id/00D/005A");
        await client.GetPicklistValuesAsync("Account", null, TenMinutes);
        user.Token = new SalesforceToken("b", Id: "https://login.salesforce.com/id/00D/005B");
        await client.GetPicklistValuesAsync("Account", null, TenMinutes);
        user.Token = new SalesforceToken("c");
        await client.GetPicklistValuesAsync("Account", null, TenMinutes);
        user.Token = new SalesforceToken("a2", Id: "https://login.salesforce.com/id/00D/005A");
        await client.GetPicklistValuesAsync("Account", null, TenMinutes);
        Assert.Equal(3, _requests.Count);

        user.Token = null;
        user.Username = "ana@example.com";
        await client.GetPicklistValuesAsync("Account", null, TenMinutes);
        user.Username = "ANA@example.com";
        await client.GetPicklistValuesAsync("Account", null, TenMinutes);
        user.Username = null;
        await client.GetPicklistValuesAsync("Account", null, TenMinutes);
        Assert.Equal(5, _requests.Count);
    }

    [Fact]
    public async Task Concurrent_reads_of_the_same_values_make_one_request()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var services = BuildServices(async request =>
        {
            if (request.RequestUri!.AbsolutePath != "/services/oauth2/token")
            {
                await release.Task;
            }

            return Respond(request);
        });

        // One caller giving up doesn't cancel the others' read.
        using var canceled = new CancellationTokenSource();
        var reads = Enumerable.Range(0, 20)
            .Select(_ => Task.Run(() => services.GetRequiredService<ISalesforceClient>().GetPicklistValuesAsync("Account", "012A", TenMinutes)))
            .ToList();
        var givenUp = services.GetRequiredService<ISalesforceClient>().GetPicklistValuesAsync("Account", "012A", TenMinutes, canceled.Token);
        await canceled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => givenUp);

        release.SetResult();
        var results = await Task.WhenAll(reads);

        Assert.Single(_requests);
        Assert.All(results, r => Assert.Same(results[0], r));
    }

    [Fact]
    public async Task A_failed_read_isn_t_kept()
    {
        var fail = true;
        await using var services = BuildServices(request => Task.FromResult(
            fail && request.RequestUri!.AbsolutePath != "/services/oauth2/token"
                ? new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""[{"errorCode":"NOT_FOUND","message":"No such record type"}]""", Encoding.UTF8, "application/json") }
                : Respond(request)));
        var client = services.GetRequiredService<ISalesforceClient>();

        await Assert.ThrowsAsync<SalesforceApiException>(() => client.GetPicklistValuesAsync("Account", "012A", TenMinutes));
        fail = false;
        Assert.Equal("Banking", (await client.GetPicklistValuesAsync("Account", "012A", TenMinutes))["Industry"].Values[0].Value);
    }

    [Fact]
    public async Task Cached_values_are_read_only()
    {
        await using var services = BuildServices();
        var values = await services.GetRequiredService<ISalesforceClient>().GetPicklistValuesAsync("Account", null, TenMinutes);

        Assert.False(values is IDictionary<string, SalesforcePicklistField> { IsReadOnly: false });
        var industry = values["Industry"];
        Assert.True(((ICollection<SalesforcePicklistEntry>)industry.Values).IsReadOnly);
        Assert.True(((ICollection<int>)industry.Values[0].ValidFor).IsReadOnly);
        Assert.False(industry.ControllerValues is IDictionary<string, int> { IsReadOnly: false });
    }

    [Fact]
    public async Task A_client_built_by_hand_has_a_cache_of_its_own()
    {
        var handler = new StubHandler(r => Task.FromResult(Respond(r)));
        var client = new SalesforceClient(new HttpClient(handler) { BaseAddress = new Uri("https://acme.my.salesforce.com/services/data/v67.0/") });

        await client.GetPicklistValuesAsync("Account", null, TenMinutes);
        await client.GetPicklistValuesAsync("Account", null, TenMinutes);

        Assert.Single(_requests);
        Assert.Same(client.PicklistCache, client.PicklistCache);
    }

    private sealed class SwitchableUser : ISalesforceUserContext
    {
        public string? Username { get; set; }
        public SalesforceToken? Token { get; set; }
        public ValueTask<SalesforceToken?> GetAccessTokenAsync(CancellationToken cancellationToken) => ValueTask.FromResult(Token);
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public void Advance(TimeSpan by) => _now += by;
        public override DateTimeOffset GetUtcNow() => _now;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request);
    }
}
