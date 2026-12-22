using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using OpenTelemetry.Trace;
using Sussman.Salesforce.Configuration;
using Sussman.Aspire.Salesforce;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;
using Sussman.Salesforce;

namespace Sussman.Salesforce.Tests;

/// <summary>The Aspire client integration (AddSalesforceClient) and the AppHost resource (AddSalesforce).</summary>
public class AspireTests
{
    private static HostApplicationBuilder Builder(params (string Key, string? Value)[] settings)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration.AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value)));
        return builder;
    }

    [Fact]
    public void The_connection_string_configures_the_connection_over_the_Salesforce_section()
    {
        var builder = Builder(
            ("ConnectionStrings:salesforce", "DomainUrl=https://acme.my.salesforce.com;ClientId=key;ClientSecret=secret"),
            ("Salesforce:ApiVersion", "66.0"),
            ("Salesforce:Resilience:MaxRetryAttempts", "1"));

        builder.AddSalesforceClient("salesforce").AddBulkClient();
        using var host = builder.Build();

        var config = host.Services.GetRequiredService<IOptions<SalesforceConfig>>().Value;
        Assert.Equal(("https://acme.my.salesforce.com", "66.0", 1), (config.DomainUrl, config.ApiVersion, config.Resilience.MaxRetryAttempts));
        Assert.Equal((SalesforceAuthenticationFlow.ClientCredentials, "key", "secret"),
            (config.Authentication!.Flow, config.Authentication.ClientId, config.Authentication.ClientSecret));
        Assert.NotNull(host.Services.GetRequiredService<ISalesforceClient>());
        Assert.NotNull(host.Services.GetRequiredService<Sussman.Salesforce.Bulk.ISalesforceBulkClient>());
        Assert.Contains(host.Services.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations, r => r.Name == "salesforce");
        Assert.NotNull(host.Services.GetService<TracerProvider>());
    }

    [Fact]
    public void The_JWT_bearer_flow_comes_from_the_connection_string_too()
    {
        var builder = Builder(("ConnectionStrings:sf", "Endpoint=https://acme.my.salesforce.com;ClientId=key;Flow=JwtBearer;Username=api@acme.com;PrivateKeyFile=key.pem"));

        builder.AddSalesforceClient("sf", s => s.DisableHealthChecks = true);
        using var host = builder.Build();

        var authentication = host.Services.GetRequiredService<IOptions<SalesforceConfig>>().Value.Authentication!;
        Assert.Equal((SalesforceAuthenticationFlow.JwtBearer, "api@acme.com", "key.pem"), (authentication.Flow, authentication.Username, authentication.PrivateKeyFile));
        Assert.DoesNotContain(host.Services.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations, r => r.Name == "salesforce");
    }

    [Theory]
    [InlineData("DomainUrl=https://acme.my.salesforce.com;Password=x", "unknown keys (Password)")]
    [InlineData("DomainUrl=https://acme.my.salesforce.com;ClientId=key;Flow=Magic", "Flow=Magic")]
    [InlineData("DomainUrl=https://acme.my.salesforce.com;ClientId=key;Flow=5", "Flow=5")]
    public void Wrong_connection_strings_fail_clearly(string connectionString, string message)
    {
        var builder = Builder(("ConnectionStrings:salesforce", connectionString));
        builder.AddSalesforceClient("salesforce");
        using var host = builder.Build();

        Assert.Contains(message, Assert.Throws<InvalidOperationException>(() => host.Services.GetRequiredService<IOptions<SalesforceConfig>>().Value).Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_second_client_or_context_reuses_the_connection_and_its_health_check()
    {
        var builder = Builder(("ConnectionStrings:salesforce", "DomainUrl=https://acme.my.salesforce.com;ClientId=key;ClientSecret=secret"));
        builder.Services.AddHealthChecks().AddSalesforce();

        builder.AddSalesforceClient("salesforce");
        builder.AddSalesforceClient("salesforce").AddBulkClient();
        using var host = builder.Build();

        Assert.Single(host.Services.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations, r => r.Name == "salesforce");
        Assert.NotNull(host.Services.GetRequiredService<ISalesforceBulkClient>());

        // Another org would share the one connection's options: refused.
        Assert.Contains("AddKeyedSalesforceClient(\"sandbox\")", Assert.Throws<InvalidOperationException>(() => builder.AddSalesforceClient("sandbox")).Message);
    }

    [Fact]
    public void A_missing_connection_names_where_to_set_it()
        => Assert.Contains("ConnectionStrings:salesforce",
            Assert.Throws<InvalidOperationException>(() => Builder().AddSalesforceClient("salesforce")).Message);

#if !NET11_0_OR_GREATER
    [Fact]
    public async Task The_AppHost_resource_s_connection_string_comes_from_its_parameters()
    {
        var builder = global::Aspire.Hosting.DistributedApplication.CreateBuilder();
        builder.Configuration["Parameters:salesforce-domain-url"] = "https://acme.my.salesforce.com";
        builder.Configuration["Parameters:salesforce-client-id"] = "key";
        builder.Configuration["Parameters:salesforce-client-secret"] = "se;cr et";

        var salesforce = global::Aspire.Hosting.SalesforceResourceBuilderExtensions.AddSalesforce(builder, "salesforce");

        Assert.True(salesforce.Resource.ClientSecret.Secret);
        var connectionString = await salesforce.Resource.ConnectionStringExpression.GetValueAsync(default);
        Assert.Equal("Flow=ClientCredentials;DomainUrl=\"https://acme.my.salesforce.com\";ClientId=\"key\";ClientSecret=\"se;cr et\"", connectionString);

        // The client reads it back intact, whatever flow its own section names.
        var client = Builder(("ConnectionStrings:salesforce", connectionString), ("Salesforce:Authentication:Flow", "JwtBearer"));
        client.AddSalesforceClient("salesforce");
        using var host = client.Build();
        var authentication = host.Services.GetRequiredService<IOptions<SalesforceConfig>>().Value.Authentication!;
        Assert.Equal((SalesforceAuthenticationFlow.ClientCredentials, "se;cr et"), (authentication.Flow, authentication.ClientSecret));
    }
#endif
}
