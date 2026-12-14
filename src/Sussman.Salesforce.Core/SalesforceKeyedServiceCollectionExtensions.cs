using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sussman.Salesforce.Authentication;
using Sussman.Salesforce.Configuration;
using Sussman.Salesforce;

namespace Microsoft.Extensions.DependencyInjection;

public static class SalesforceKeyedServiceCollectionExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers a Salesforce connection under <paramref name="key"/>, beside others (several orgs, or one org as
        /// different integration users), bound to the given configuration section; add its clients to the returned
        /// builder and resolve them by key, e.g. <c>services.AddKeyedSalesforce("eu", "Salesforce:Eu").AddRestClient()</c>
        /// then <c>[FromKeyedServices("eu")] ISalesforceClient</c>.
        /// </summary>
        /// <remarks>
        /// The connection has its own tokens, API-limit tracking (<c>GetRequiredKeyedService&lt;SalesforceApiLimits&gt;(key)</c>)
        /// and HTTP pipeline. Calls act as the user of an <see cref="ISalesforceUserContext"/> registered with the same key,
        /// or of the default one. Services for the connection alone (e.g. an authenticator) go in the builder's
        /// <see cref="SalesforceBuilder.Services"/>.
        /// </remarks>
        public SalesforceBuilder AddKeyedSalesforce(object key, string configSectionName)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(configSectionName);
            var builder = services.AddKeyedSalesforceCore(key);
            builder.Services.AddOptions<SalesforceConfig>().BindConfiguration(configSectionName).ValidateDataAnnotations();
            return builder;
        }

        /// <inheritdoc cref="AddKeyedSalesforce(IServiceCollection, object, string)"/>
        public SalesforceBuilder AddKeyedSalesforce(object key, Action<SalesforceConfig> configure)
        {
            ArgumentNullException.ThrowIfNull(configure);
            var builder = services.AddKeyedSalesforceCore(key);
            builder.Services.AddOptions<SalesforceConfig>().Configure(configure).ValidateDataAnnotations();
            return builder;
        }

        private SalesforceBuilder AddKeyedSalesforceCore(object key)
        {
            ArgumentNullException.ThrowIfNull(key);

            var registry = SalesforceKeyedConnection.Registry.Find(services);
            if (registry == null)
            {
                registry = new SalesforceKeyedConnection.Registry();
                services.AddSingleton(registry);
            }

            if (registry.Connections.TryGetValue(key, out var existing))
            {
                return new SalesforceBuilder(existing.Services, services, existing);
            }

            var connection = new SalesforceKeyedConnection(key);
            registry.Connections[key] = connection;

            // Hosted per application provider (and disposed with it).
            services.AddKeyedSingleton(key, (sp, _) => new SalesforceKeyedConnectionHost(connection, sp));
            services.AddKeyedScoped(key, (sp, k) => new SalesforceKeyedScope(sp.GetRequiredKeyedService<SalesforceKeyedConnectionHost>(k), sp));
            services.AddKeyedSingleton(key, (sp, k) => sp.GetRequiredKeyedService<SalesforceKeyedConnectionHost>(k).Services.GetRequiredService<SalesforceApiLimits>());
            services.AddKeyedSingleton(key, (sp, k) => sp.GetRequiredKeyedService<SalesforceKeyedConnectionHost>(k).Services.GetRequiredService<IOptions<SalesforceConfig>>().Value);

            // The connection's metrics: tagged with its key, apart from the other connections'.
            connection.Services.AddSingleton(sp => new SalesforceClientMetrics(
                sp.GetRequiredService<SalesforceApiLimits>(), sp.GetService<System.Diagnostics.Metrics.IMeterFactory>(), key.ToString()));
            connection.Services.AddSalesforce(_ => { });
            return new SalesforceBuilder(connection.Services, services, connection);
        }
    }

    /// <summary>The keyed connection registered under <paramref name="key"/>, or null.</summary>
    internal static SalesforceKeyedConnection? FindKeyedSalesforce(this IServiceCollection services, object key)
        => SalesforceKeyedConnection.Registry.Find(services)?.Connections.GetValueOrDefault(key);
}
