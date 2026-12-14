using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;

namespace Sussman.Salesforce.Tests;

/// <summary>Registering API clients on the shared connection.</summary>
public class RegistrationTests
{
    [Fact]
    public void Registering_a_client_twice_configures_its_pipeline_once()
    {
        var services = new ServiceCollection();
        services.AddSalesforce(c => c.DomainUrl = "https://acme.my.salesforce.com").AddRestClient().AddRestClient().AddBulkClient();
        services.AddSalesforceClient(c => c.DomainUrl = "https://acme.my.salesforce.com");
        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>();
        var rest = options.Get(SalesforceBuilder.HttpClientName<ISalesforceClient>());
        var bulk = options.Get(SalesforceBuilder.HttpClientName<ISalesforceBulkClient>());

        // One configuration of each client's base address and handlers.
        Assert.Single(rest.HttpClientActions);
        Assert.Single(bulk.HttpClientActions);
        Assert.Equal(rest.HttpMessageHandlerBuilderActions.Count, bulk.HttpMessageHandlerBuilderActions.Count);
        Assert.NotEqual(SalesforceBuilder.HttpClientName<ISalesforceClient>(), SalesforceBuilder.HttpClientName<ISalesforceBulkClient>());
    }
}
