using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;
using Polly.Timeout;
using Polly;
using Sussman.Salesforce.Authentication;
using Sussman.Salesforce.Configuration;
using Sussman.Salesforce;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registers the shared Salesforce infrastructure (configuration, authentication, the HTTP pipeline); the API packages
/// add their clients to the returned builder: <c>services.AddSalesforce().AddRestClient().AddBulkClient()</c>.
/// </summary>
public static class SalesforceServiceCollectionExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>Registers the Salesforce connection bound to the given configuration section.</summary>
        public SalesforceBuilder AddSalesforce(string configSectionName = "Salesforce")
        {
            services.AddOptions<SalesforceConfig>()
                .BindConfiguration(configSectionName);

            return services.AddSalesforceCore();
        }

        /// <summary>Registers the Salesforce connection configured in code, without requiring <c>IConfiguration</c>.</summary>
        public SalesforceBuilder AddSalesforce(Action<SalesforceConfig> configure)
        {
            ArgumentNullException.ThrowIfNull(configure);

            services.AddOptions<SalesforceConfig>()
                .Configure(configure);

            return services.AddSalesforceCore();
        }

        private SalesforceBuilder AddSalesforceCore()
        {
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<SalesforceConfig>, SalesforceConfigValidator>());

            services.AddHttpClient(
                    SalesforceTokenEndpoint.HttpClientName, (sp, c) =>
                    {
                        var options = sp.GetRequiredService<IOptions<SalesforceConfig>>().Value;
                        c.BaseAddress = new Uri(options.DomainUrl);
                    })
                .AddAsKeyed();

            services.TryAddKeyedScoped<ISalesforceAuthenticator, ClientCredentialsAuthenticator>(nameof(SalesforceAuthenticationFlow.ClientCredentials));
            services.TryAddKeyedScoped<ISalesforceAuthenticator, JwtBearerAuthenticator>(nameof(SalesforceAuthenticationFlow.JwtBearer));

            services.AddHybridCache();
            services.TryAddSingleton<Microsoft.Extensions.Caching.Hybrid.IHybridCacheSerializer<Sussman.Salesforce.Authentication.SalesforceToken>, SalesforceJson.TokenSerializer>();
            services.TryAddScoped<ISalesforceTokenProvider, SalesforceTokenProvider>();
            services.TryAddSingleton<SalesforceApiLimits>();
            services.TryAddSingleton(sp => new SalesforceClientMetrics(
                sp.GetRequiredService<SalesforceApiLimits>(), sp.GetService<System.Diagnostics.Metrics.IMeterFactory>()));

            return new SalesforceBuilder(services);
        }
    }
}
