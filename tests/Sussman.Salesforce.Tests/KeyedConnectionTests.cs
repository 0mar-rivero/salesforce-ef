using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Sussman.Salesforce.Authentication;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;

namespace Sussman.Salesforce.Tests;

/// <summary>Several connections in one app: AddKeyedSalesforce, resolved by key beside the default one.</summary>
public class KeyedConnectionTests
{
    private readonly List<string> _requests = [];

    private HttpResponseMessage Respond(HttpRequestMessage request)
    {
        var host = request.RequestUri!.Host;
        lock (_requests)
        {
            _requests.Add($"{host} {request.RequestUri.AbsolutePath}");
        }

        if (request.RequestUri.AbsolutePath == "/services/oauth2/token")
        {
            return Json($$"""{"access_token":"token-{{host}}","instance_url":"https://{{host}}","id":"i","token_type":"Bearer","issued_at":"0","signature":"s"}""");
        }

        Assert.Equal($"token-{host}", request.Headers.Authorization?.Parameter);
        var response = request.RequestUri.AbsolutePath.EndsWith("/limits")
            ? Json("""{"DailyApiRequests":{"Max":1000,"Remaining":900}}""")
            : Json($$"""{"totalSize":1,"done":true,"records":[{"Name":"{{host}}"}]}""");
        response.Headers.Add("Sforce-Limit-Info", host.StartsWith("eu") ? "api-usage=10/1000" : "api-usage=20/1000");
        return response;
    }

    private static HttpResponseMessage Json(string json)
        => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private ServiceProvider BuildServices(Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSalesforceClient(c => Configure(c, "us.my.salesforce.com"))
            .Services.ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => new StubHandler(Respond)));

        // Each keyed connection has its own HTTP pipeline: the handler goes in its services.
        services.AddKeyedSalesforceClient("eu", c => Configure(c, "eu.my.salesforce.com"))
            .AddBulkClient()
            .Services.ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => new StubHandler(Respond)));
        services.AddKeyedSalesforce("apac", c => Configure(c, "apac.my.salesforce.com"))
            .AddRestClient()
            .Services.ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => new StubHandler(Respond)));
        configure?.Invoke(services);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static void Configure(Sussman.Salesforce.Configuration.SalesforceConfig config, string host)
    {
        config.DomainUrl = $"https://{host}";
        config.Authentication = new Sussman.Salesforce.Configuration.SalesforceAuthenticationConfig { ClientId = "id", ClientSecret = "secret" };
    }

    [Fact]
    public async Task Each_connection_has_its_own_org_tokens_and_limits()
    {
        await using var services = BuildServices();
        await using var scope = services.CreateAsyncScope();

        var us = await scope.ServiceProvider.GetRequiredService<ISalesforceClient>().ExecuteSoqlAsync("SELECT Name FROM Account");
        var eu = await scope.ServiceProvider.GetRequiredKeyedService<ISalesforceClient>("eu").ExecuteSoqlAsync("SELECT Name FROM Account");
        var apac = await scope.ServiceProvider.GetRequiredKeyedService<ISalesforceClient>("apac").ExecuteSoqlAsync("SELECT Name FROM Account");

        Assert.Equal(["us.my.salesforce.com", "eu.my.salesforce.com", "apac.my.salesforce.com"],
            new[] { us, eu, apac }.Select(r => r.Records[0].GetProperty("Name").GetString()));
        Assert.Equal(3, _requests.Count(r => r.EndsWith("/services/oauth2/token")));
        Assert.Equal(20, services.GetRequiredService<SalesforceApiLimits>().Used);
        Assert.Equal(10, services.GetRequiredKeyedService<SalesforceApiLimits>("eu").Used);
        Assert.Equal("https://eu.my.salesforce.com", services.GetRequiredKeyedService<Sussman.Salesforce.Configuration.SalesforceConfig>("eu").DomainUrl);

        // Only the clients a connection added are resolvable for it.
        Assert.NotNull(scope.ServiceProvider.GetKeyedService<ISalesforceBulkClient>("eu"));
        Assert.Null(scope.ServiceProvider.GetKeyedService<ISalesforceBulkClient>("apac"));
        Assert.Null(scope.ServiceProvider.GetService<ISalesforceBulkClient>());
    }

    [Fact]
    public async Task Calls_act_as_the_application_scope_s_user()
    {
        var euUser = new FixedUser("eu-user");
        var defaultUser = new FixedUser("default-user");
        await using var services = BuildServices(s =>
        {
            s.AddScoped<ISalesforceUserContext>(_ => defaultUser);
            s.AddKeyedScoped<ISalesforceUserContext>("eu", (_, _) => euUser);
        });
        await using var scope = services.CreateAsyncScope();

        // The connection's scope, per application scope: the user registered for its key, or the default one.
        Assert.Same(euUser, scope.ServiceProvider.GetRequiredKeyedService<SalesforceKeyedScope>("eu").Services.GetService<ISalesforceUserContext>());
        Assert.Same(defaultUser, scope.ServiceProvider.GetRequiredKeyedService<SalesforceKeyedScope>("apac").Services.GetService<ISalesforceUserContext>());
        await using var other = services.CreateAsyncScope();
        Assert.NotSame(scope.ServiceProvider.GetRequiredKeyedService<SalesforceKeyedScope>("eu").Services,
            other.ServiceProvider.GetRequiredKeyedService<SalesforceKeyedScope>("eu").Services);
    }

    [Fact]
    public async Task Each_connection_has_its_health_check_and_logs_to_the_app()
    {
        var logs = new List<string>();
        await using var services = BuildServices(s =>
        {
            s.AddLogging(b => b.AddProvider(new ListLoggerProvider(logs)));
            s.AddHealthChecks().AddSalesforce().AddSalesforce("eu", "salesforce-eu");
        });

        var report = await services.GetRequiredService<HealthCheckService>().CheckHealthAsync();

        Assert.Equal(["salesforce", "salesforce-eu"], report.Entries.Keys.Order());
        Assert.All(report.Entries.Values, e => Assert.Equal(HealthStatus.Healthy, e.Status));
        Assert.Contains("eu.my.salesforce.com /services/data/v67.0/limits", _requests);
        // The connection's HTTP calls are logged through the app's logging.
        Assert.Contains(logs, l => l.Contains("eu.my.salesforce.com"));
    }

    [Fact]
    public void A_health_check_of_an_unknown_connection_fails_clearly()
    {
        var services = new ServiceCollection();

        Assert.Contains("AddKeyedSalesforce(\"eu\"", Assert.Throws<InvalidOperationException>(() => services.AddHealthChecks().AddSalesforce("eu", "salesforce-eu")).Message);
    }

    [Fact]
    public async Task The_connection_is_hosted_per_app_provider_and_disposed_with_it()
    {
        var collection = new ServiceCollection();
        collection.AddKeyedSalesforceClient("eu", c => Configure(c, "eu.my.salesforce.com"))
            .Services.ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => new StubHandler(Respond)));
        var first = collection.BuildServiceProvider();
        await using var second = collection.BuildServiceProvider();

        var host = first.GetRequiredKeyedService<SalesforceKeyedConnectionHost>("eu");
        await using (var scope = first.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredKeyedService<ISalesforceClient>("eu").ExecuteSoqlAsync("SELECT Name FROM Account");
        }

        await first.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => host.Services);

        // Another provider of the same services (e.g. a second test host) has a connection of its own.
        await using var other = second.CreateAsyncScope();
        await other.ServiceProvider.GetRequiredKeyedService<ISalesforceClient>("eu").ExecuteSoqlAsync("SELECT Name FROM Account");
    }

    [Fact]
    public async Task Each_connection_s_metrics_are_tagged_with_its_key()
    {
        await using var services = BuildServices(s => s.AddMetrics());
        var usage = new List<(int Value, string? Connection)>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "salesforce.client.api.usage")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<int>((_, value, tags, _) =>
        {
            string? connection = null;
            foreach (var tag in tags)
            {
                connection = tag.Key == "salesforce.connection" ? tag.Value as string : connection;
            }

            usage.Add((value, connection));
        });
        listener.Start();

        await using (var scope = services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<ISalesforceClient>().ExecuteSoqlAsync("SELECT Name FROM Account");
            await scope.ServiceProvider.GetRequiredKeyedService<ISalesforceClient>("eu").ExecuteSoqlAsync("SELECT Name FROM Account");
        }

        // The connections' metrics exist once used (their providers are built on first use).
        services.GetRequiredService<SalesforceClientMetrics>();
        services.GetRequiredKeyedService<SalesforceKeyedConnectionHost>("eu").Services.GetRequiredService<SalesforceClientMetrics>();
        listener.RecordObservableInstruments();

        Assert.Contains((20, (string?)null), usage);
        Assert.Contains((10, "eu"), usage);
    }

    private sealed class FixedUser(string name) : ISalesforceUserContext
    {
        public string? Username => name;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request);
    }

    private sealed class ListLoggerProvider(List<string> messages) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new ListLogger(messages);

        public void Dispose()
        {
        }

        private sealed class ListLogger(List<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (messages)
                {
                    messages.Add(formatter(state, exception));
                }
            }
        }
    }
}
