using Microsoft.Extensions.DependencyInjection;
using Salesforce.Authentication;
using Salesforce.Configuration;

namespace Salesforce.Rest;

/// <summary>Registers <see cref="ISalesforceClient"/>.</summary>
public static class SalesforceRestBuilderExtensions
{
    /// <summary>Adds <see cref="ISalesforceClient"/> (the REST API) to the Salesforce connection.</summary>
    public static SalesforceBuilder AddRestClient(this SalesforceBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        // The user context (usually a singleton reading the current request) is read on every call.
        builder.AddApiClient<ISalesforceClient>((http, sp) => new SalesforceClient(http)
        {
            SupportsSynchronousIO = true,
            UserContext = sp.GetService<ISalesforceUserContext>()
        });
        return builder;
    }

    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers the Salesforce connection bound to the given configuration section and <see cref="ISalesforceClient"/>:
        /// shorthand for <c>services.AddSalesforce(section).AddRestClient()</c>.
        /// </summary>
        public SalesforceBuilder AddSalesforceClient(string configSectionName = "Salesforce")
            => services.AddSalesforce(configSectionName).AddRestClient();

        /// <summary>
        /// Registers the Salesforce connection configured in code and <see cref="ISalesforceClient"/>: shorthand for
        /// <c>services.AddSalesforce(configure).AddRestClient()</c>.
        /// </summary>
        public SalesforceBuilder AddSalesforceClient(Action<SalesforceConfig> configure)
            => services.AddSalesforce(configure).AddRestClient();
    }
}
