using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Sussman.Salesforce.Authentication;
using Sussman.Salesforce.Configuration;
using Sussman.Salesforce.Rest;
using Sussman.Salesforce;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers <see cref="ISalesforceClient"/>.</summary>
public static class SalesforceRestBuilderExtensions
{
    /// <summary>Adds <see cref="ISalesforceClient"/> (the REST API) to the Salesforce connection.</summary>
    public static SalesforceBuilder AddRestClient(this SalesforceBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        // One picklist cache per connection (its own services for a keyed one), read only when asked with a maximum age.
        builder.Services.TryAddSingleton(sp => new SalesforcePicklistCache(sp.GetService<TimeProvider>()));
        builder.Expose<SalesforcePicklistCache>();

        // The user context (usually a singleton reading the current request) is read on every call.
        builder.AddApiClient<ISalesforceClient>((http, sp) => new SalesforceClient(http)
        {
            SupportsSynchronousIO = true,
            UserContext = sp.GetService<ISalesforceUserContext>(),
            PicklistCache = sp.GetRequiredService<SalesforcePicklistCache>()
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

        /// <summary>
        /// Registers a Salesforce connection under <paramref name="key"/> (beside others) bound to the given configuration
        /// section, and its <see cref="ISalesforceClient"/>, resolved by the key (<c>[FromKeyedServices("eu")] ISalesforceClient</c>):
        /// shorthand for <c>services.AddKeyedSalesforce(key, section).AddRestClient()</c>.
        /// </summary>
        public SalesforceBuilder AddKeyedSalesforceClient(object key, string configSectionName)
            => services.AddKeyedSalesforce(key, configSectionName).AddRestClient();

        /// <summary>
        /// Registers a Salesforce connection under <paramref name="key"/> configured in code, and its
        /// <see cref="ISalesforceClient"/>: shorthand for <c>services.AddKeyedSalesforce(key, configure).AddRestClient()</c>.
        /// </summary>
        public SalesforceBuilder AddKeyedSalesforceClient(object key, Action<SalesforceConfig> configure)
            => services.AddKeyedSalesforce(key, configure).AddRestClient();
    }
}
