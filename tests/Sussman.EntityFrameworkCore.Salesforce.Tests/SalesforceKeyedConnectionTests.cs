using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sussman.Salesforce.Bulk;
using NSubstitute;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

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

    private static void Configure(Sussman.Salesforce.Configuration.SalesforceConfig config, string host)
    {
        config.DomainUrl = $"https://{host}";
        config.Authentication = new Sussman.Salesforce.Configuration.SalesforceAuthenticationConfig { ClientId = "id", ClientSecret = "secret" };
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
    public void Aspire_contexts_over_two_connections_use_the_keyed_one_beside_the_default()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:us"] = "DomainUrl=https://us.my.salesforce.com;ClientId=key;ClientSecret=secret",
            ["ConnectionStrings:eu"] = "DomainUrl=https://eu.my.salesforce.com;ClientId=key;ClientSecret=secret"
        });

        builder.AddSalesforceDbContext<UsContext>("us");
        builder.AddKeyedSalesforceDbContext<EuContext>("eu", configureDbContextOptions: TestContextOptions.IgnoreManyServiceProviders);
        using var host = builder.Build();
        using var scope = host.Services.CreateScope();

        Assert.Equal("https://eu.my.salesforce.com", host.Services.GetRequiredKeyedService<Sussman.Salesforce.Configuration.SalesforceConfig>("eu").DomainUrl);
        Assert.NotNull(scope.ServiceProvider.GetRequiredKeyedService<ISalesforceClient>("eu"));
        Assert.Equal("SELECT Id, Name FROM Account", scope.ServiceProvider.GetRequiredService<EuContext>().Accounts.ToQueryString());
        Assert.Equal(["salesforce", "salesforce-eu"],
            host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckServiceOptions>>()
                .Value.Registrations.Select(r => r.Name).Order());
    }

    [Fact]
    public void Contexts_of_every_Aspire_connection_scope_and_host_share_one_service_provider()
    {
        // What ManyServiceProvidersCreatedWarning is about: EF Core's internal service provider isn't built per context,
        // connection or host. The Aspire contexts here ignore the warning only for the suite's other contexts.
        Microsoft.EntityFrameworkCore.Infrastructure.IModelSource? shared = null;
        for (var h = 0; h < 5; h++)
        {
            var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
            builder.Configuration.AddInMemoryCollection(new[] { "us", "eu", "asia" }.Select(name =>
                KeyValuePair.Create<string, string?>("ConnectionStrings:" + name, $"DomainUrl=https://{name}{h}.my.salesforce.com;ClientId=key;ClientSecret=secret")));
            builder.AddSalesforceDbContext<UsContext>("us", configureDbContextOptions: TestContextOptions.IgnoreManyServiceProviders);
            builder.AddKeyedSalesforceDbContext<EuContext>("eu", configureSalesforce: s => s.UseBulkApi(5000), configureDbContextOptions: TestContextOptions.IgnoreManyServiceProviders);
            builder.AddKeyedSalesforceDbContext<OtherEuContext>("asia", configureDbContextOptions: TestContextOptions.IgnoreManyServiceProviders);
            using var host = builder.Build();
            for (var i = 0; i < 10; i++)
            {
                using var scope = host.Services.CreateScope();
                foreach (var context in new DbContext[]
                         {
                             scope.ServiceProvider.GetRequiredService<UsContext>(), scope.ServiceProvider.GetRequiredService<EuContext>(),
                             scope.ServiceProvider.GetRequiredService<OtherEuContext>()
                         })
                {
                    var modelSource = Microsoft.EntityFrameworkCore.Infrastructure.AccessorExtensions.GetService<Microsoft.EntityFrameworkCore.Infrastructure.IModelSource>(context);
                    Assert.Same(shared ??= modelSource, modelSource);
                }
            }
        }
    }

    [Fact]
    public async Task Pub_Sub_goes_through_the_context_s_connection()
    {
        var eu = NSubstitute.Substitute.For<Sussman.Salesforce.PubSub.ISalesforcePubSubClient>();
        var us = NSubstitute.Substitute.For<Sussman.Salesforce.PubSub.ISalesforcePubSubClient>();
        await using var provider = new ServiceCollection()
            .AddScoped(_ => us)
            .AddKeyedScoped("eu", (_, _) => eu)
            .AddKeyedScoped("eu", (_, _) => NSubstitute.Substitute.For<ISalesforceClient>())
            .AddDbContext<EventContext>(o => o.UseSalesforce(s => s.UseConnection("eu")))
            .BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        await scope.ServiceProvider.GetRequiredService<EventContext>().Shipments.PublishAsync([new Shipped { Number = "1" }]);

        await eu.ReceivedWithAnyArgs(1).PublishAsync(default!, default!, default);
        await us.DidNotReceiveWithAnyArgs().PublishAsync(default!, default!, default);
    }

    [Fact]
    public void A_bulk_client_of_its_own_beside_a_connection_is_refused()
    {
        var options = new DbContextOptionsBuilder<EuContext>()
            .UseSalesforce(s => s.UseConnection("eu").UseBulkClient(NSubstitute.Substitute.For<ISalesforceBulkClient>())).Options;

        Assert.Contains("uses the connection's own Bulk API client", Assert.Throws<InvalidOperationException>(() => new EuContext(options).Accounts.ToQueryString()).Message);
    }

    [Fact]
    public void Aspire_names_are_case_insensitive_and_a_check_added_by_the_app_is_kept_once()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:us"] = "DomainUrl=https://us.my.salesforce.com;ClientId=key;ClientSecret=secret",
            ["ConnectionStrings:Eu"] = "DomainUrl=https://eu.my.salesforce.com;ClientId=key;ClientSecret=secret"
        });

        builder.AddSalesforceDbContext<UsContext>("us");
        builder.AddKeyedSalesforceDbContext<EuContext>("Eu", configureDbContextOptions: TestContextOptions.IgnoreManyServiceProviders);
        builder.Services.AddHealthChecks().AddSalesforce("Eu", "salesforce-Eu");
        builder.AddKeyedSalesforceDbContext<OtherEuContext>("eu", configureDbContextOptions: TestContextOptions.IgnoreManyServiceProviders);
        using var host = builder.Build();
        using var scope = host.Services.CreateScope();

        // The third context is over the same connection, as it was registered ("Eu").
        Assert.Equal("SELECT Id, Name FROM Account", scope.ServiceProvider.GetRequiredService<OtherEuContext>().Accounts.ToQueryString());
        Assert.Equal("https://eu.my.salesforce.com", host.Services.GetRequiredKeyedService<Sussman.Salesforce.Configuration.SalesforceConfig>("Eu").DomainUrl);
        Assert.Equal(["salesforce", "salesforce-Eu"],
            host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckServiceOptions>>()
                .Value.Registrations.Select(r => r.Name).Order());
    }

    private class EventContext(DbContextOptions<EventContext> options) : DbContext(options)
    {
        public DbSet<Shipped> Shipments => Set<Shipped>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Shipped>(b =>
            {
                b.ToSalesforceObject("Order_Shipped__e");
                b.Property(e => e.Number).HasSalesforceFieldName("Order_Number__c");
            });
    }

    private class Shipped
    {
        public string? Id { get; set; }
        public string? Number { get; set; }
    }

    private class OtherEuContext(DbContextOptions<OtherEuContext> options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
    }

    [Fact]
    public void A_second_default_connection_is_refused_pointing_to_the_keyed_method()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:us"] = "DomainUrl=https://us.my.salesforce.com;ClientId=key;ClientSecret=secret",
            ["ConnectionStrings:eu"] = "DomainUrl=https://eu.my.salesforce.com;ClientId=key;ClientSecret=secret"
        });
        builder.AddSalesforceDbContext<UsContext>("us");
        builder.AddSalesforceDbContext<OtherEuContext>("us");   // the same connection: reused

        Assert.Contains("AddKeyedSalesforceDbContext<TContext>(\"eu\")",
            Assert.Throws<InvalidOperationException>(() => builder.AddSalesforceDbContext<EuContext>("eu")).Message);
        Assert.Contains("is registered already", Assert.Throws<InvalidOperationException>(() => builder.AddKeyedSalesforceDbContext<UsContext>("eu")).Message);
        Assert.Contains("default Salesforce connection already", Assert.Throws<InvalidOperationException>(() => builder.AddKeyedSalesforceDbContext<EuContext>("US")).Message);
    }

    [Fact]
    public async Task A_context_the_app_registered_is_enriched_with_a_health_check()
    {
        var org = new Sussman.EntityFrameworkCore.Salesforce.Testing.InMemorySalesforceOrg();
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        Assert.Contains("isn't registered", Assert.Throws<InvalidOperationException>(() => builder.EnrichSalesforceDbContext<UsContext>()).Message);

        builder.Services.AddDbContext<UsContext>(o => o.UseSalesforceInMemory(org));
        builder.EnrichSalesforceDbContext<UsContext>();
        builder.EnrichSalesforceDbContext<UsContext>();   // once

        // A pooled factory's context is checked through the factory; a check of the same name the app added is kept once.
        builder.Services.AddPooledDbContextFactory<EuContext>(o => o.UseSalesforceInMemory(org));
        builder.Services.AddHealthChecks().AddCheck("salesforce-EuContext", () => Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Healthy());
        builder.EnrichSalesforceDbContext<EuContext>();
        using var host = builder.Build();

        var report = await host.Services.GetRequiredService<Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckService>().CheckHealthAsync();

        Assert.Equal(["salesforce-EuContext", "salesforce-UsContext"], report.Entries.Keys.Order());
        Assert.Equal(Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Healthy, report.Status);
    }

    [Fact]
    public async Task A_context_picking_its_connection_per_scope_isn_t_checked_in_a_scope_of_its_own()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.AddDbContext<UsContext>(o => o.UseSalesforce(s => s.UseConnection(_ => throw new InvalidOperationException("no request"))));
        builder.EnrichSalesforceDbContext<UsContext>();
        using var host = builder.Build();

        var report = await host.Services.GetRequiredService<Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckService>().CheckHealthAsync();

        Assert.Equal(Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Healthy, report.Status);
        Assert.Contains("picks its Salesforce connection per scope", report.Entries["salesforce-UsContext"].Description);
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
