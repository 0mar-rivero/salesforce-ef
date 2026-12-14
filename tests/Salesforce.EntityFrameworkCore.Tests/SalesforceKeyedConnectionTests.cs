using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Salesforce.Bulk;
using Salesforce.EntityFrameworkCore.Aspire;
using Salesforce.Rest;

namespace Salesforce.EntityFrameworkCore.Tests;

/// <summary>A context per org: UseSalesforce(s => s.UseConnection(key)) over AddKeyedSalesforce connections.</summary>
public class SalesforceKeyedConnectionTests
{
    private readonly List<string> _requests = [];

    private HttpResponseMessage Respond(HttpRequestMessage request)
    {
        var host = request.RequestUri!.Host;
        lock (_requests)
        {
            _requests.Add($"{host} {request.Method} {request.RequestUri.AbsolutePath}");
        }

        return request.RequestUri.AbsolutePath == "/services/oauth2/token"
            ? Json($$"""{"access_token":"t","instance_url":"https://{{host}}","id":"i","token_type":"Bearer","issued_at":"0","signature":"s"}""")
            : Json($$"""{"totalSize":1,"done":true,"records":[{"attributes":{"type":"Account"},"Id":"001000000000001AAA","Name":"{{host}}"}]}""");
    }

    private static HttpResponseMessage Json(string json)
        => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static void Configure(Configuration.SalesforceConfig config, string host)
    {
        config.DomainUrl = $"https://{host}";
        config.Authentication = new Configuration.SalesforceAuthenticationConfig { ClientId = "id", ClientSecret = "secret" };
    }

    [Fact]
    public async Task Each_context_queries_its_own_org()
    {
        var services = new ServiceCollection();
        services.AddSalesforceClient(c => Configure(c, "us.my.salesforce.com"))
            .Services.ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => new StubHandler(Respond)));
        services.AddKeyedSalesforceClient("eu", c => Configure(c, "eu.my.salesforce.com"))
            .AddBulkClient()
            .Services.ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => new StubHandler(Respond)));
        services.AddDbContext<UsContext>(o => o.UseSalesforce());
        services.AddDbContext<EuContext>(o => o.UseSalesforce(s => s.UseConnection("eu").UseBulkApi(1000)));
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        var us = await scope.ServiceProvider.GetRequiredService<UsContext>().Accounts.SingleAsync();
        var eu = await scope.ServiceProvider.GetRequiredService<EuContext>().Accounts.SingleAsync();

        Assert.Equal(("us.my.salesforce.com", "eu.my.salesforce.com"), (us.Name, eu.Name));
        Assert.Contains("eu.my.salesforce.com GET /services/data/v67.0/query", _requests);
        // The context's Bulk API client is the connection's (the app has no default one).
        Assert.Null(scope.ServiceProvider.GetService<ISalesforceBulkClient>());
        Assert.NotNull(((Microsoft.EntityFrameworkCore.Infrastructure.IInfrastructure<IServiceProvider>)scope.ServiceProvider.GetRequiredService<EuContext>())
            .Instance.GetRequiredService<Storage.Internal.SalesforceBulkClientAccessor>().Client);
    }

    [Fact]
    public void A_connection_that_isn_t_registered_fails_clearly()
    {
        var services = new ServiceCollection();
        services.AddDbContext<EuContext>(o => o.UseSalesforce(s => s.UseConnection("eu")));
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var context = scope.ServiceProvider.GetRequiredService<EuContext>();
        Assert.Contains("AddKeyedSalesforce(\"eu\"", Assert.Throws<InvalidOperationException>(() => context.Accounts.ToList()).Message);

        // With a configuration of its own, the context has no application connection to pick.
        Assert.Contains("UseConnection(key)", Assert.Throws<InvalidOperationException>(() =>
        {
            using var both = new EuContext(new DbContextOptionsBuilder<EuContext>()
                .UseSalesforce(c => Configure(c, "eu.my.salesforce.com"), s => s.UseConnection("eu")).Options);
            return both.Accounts.ToQueryString();
        }).Message);
    }

    [Fact]
    public void Aspire_contexts_over_two_connections_use_the_second_beside_the_first()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:us"] = "DomainUrl=https://us.my.salesforce.com;ClientId=key;ClientSecret=secret",
            ["ConnectionStrings:eu"] = "DomainUrl=https://eu.my.salesforce.com;ClientId=key;ClientSecret=secret"
        });

        builder.AddSalesforceDbContext<UsContext>("us");
        builder.AddSalesforceDbContext<EuContext>("eu");
        using var host = builder.Build();
        using var scope = host.Services.CreateScope();

        Assert.Equal("https://eu.my.salesforce.com", host.Services.GetRequiredKeyedService<Configuration.SalesforceConfig>("eu").DomainUrl);
        Assert.NotNull(scope.ServiceProvider.GetRequiredKeyedService<ISalesforceClient>("eu"));
        Assert.Equal("SELECT Id, Name FROM Account", scope.ServiceProvider.GetRequiredService<EuContext>().Accounts.ToQueryString());
        Assert.Equal(["salesforce", "salesforce-eu"],
            host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckServiceOptions>>()
                .Value.Registrations.Select(r => r.Name).Order());
    }

    private class UsContext(DbContextOptions<UsContext> options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
    }

    private class EuContext(DbContextOptions<EuContext> options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request);
    }
}
