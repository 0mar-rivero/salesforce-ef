using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;
using Polly;
using Polly.Timeout;
using Salesforce.Client.Auth;
using Salesforce.Client.Configuration;

namespace Salesforce.Client;

public static class ServiceCollectionSalesforceClientExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers <see cref="ISalesforceClient"/> bound to the given configuration section.
        /// </summary>
        public IServiceCollection AddSalesforceClient(string configSectionName = "Salesforce")
        {
            services.AddOptions<SalesforceConfig>()
                .BindConfiguration(configSectionName)
                .ValidateDataAnnotations();

            return services.AddSalesforceClientCore();
        }

        /// <summary>
        /// Registers <see cref="ISalesforceClient"/> configured in code, without requiring <c>IConfiguration</c>.
        /// </summary>
        public IServiceCollection AddSalesforceClient(Action<SalesforceConfig> configure)
        {
            ArgumentNullException.ThrowIfNull(configure);

            services.AddOptions<SalesforceConfig>()
                .Configure(configure)
                .ValidateDataAnnotations();

            return services.AddSalesforceClientCore();
        }

        private IServiceCollection AddSalesforceClientCore()
        {
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<SalesforceConfig>, SalesforceConfigValidator>());

            services.AddHttpClient(
                    SalesforceTokenEndpoint.HttpClientName, (sp, c) =>
                    {
                        var options = sp.GetRequiredService<IOptions<SalesforceConfig>>().Value;
                        c.BaseAddress = new Uri(options.DomainUrl);
                    })
                .AddAsKeyed();

            services.TryAddKeyedScoped<ISalesforceAuthenticator, ClientCredentialsAuthenticator>(nameof(AuthenticationFlowType.ClientCredentials));
            services.TryAddKeyedScoped<ISalesforceAuthenticator, JwtBearerAuthenticator>(nameof(AuthenticationFlowType.JwtBearer));

            services.AddHybridCache();
            services.TryAddSingleton<SalesforceApiLimits>();
            services.TryAddSingleton(sp => new SalesforceClientMetrics(
                sp.GetRequiredService<SalesforceApiLimits>(), sp.GetService<System.Diagnostics.Metrics.IMeterFactory>()));

            // Handler order (outermost first): tracing -> limit tracking -> retries/timeouts -> authentication.
            // Retries therefore go through authentication again, and limits are read from the final response.
            // Every handler below supports synchronous Send, so synchronous EF Core calls can use synchronous I/O.
            var client = services.AddHttpClient(nameof(ISalesforceClient), (sp, c) =>
                {
                    var options = sp.GetRequiredService<IOptions<SalesforceConfig>>().Value;

                    c.BaseAddress = new UriBuilder(options.DomainUrl)
                    {
                        Path = $"/services/data/v{options.ApiVersion}/"
                    }.Uri;

                    // Timeouts are enforced by the resilience pipeline.
                    c.Timeout = Timeout.InfiniteTimeSpan;
                });

            // The user context (usually a singleton reading the current request) is read on every call.
            client.AddTypedClient<ISalesforceClient>((http, sp) => new SalesforceClient(http)
            {
                SupportsSynchronousIO = true,
                UserContext = sp.GetService<ISalesforceUserContext>()
            });

            client.AddHttpMessageHandler(sp => ActivatorUtilities.CreateInstance<SalesforceTelemetryHandler>(sp));
            client.AddHttpMessageHandler(sp => ActivatorUtilities.CreateInstance<SalesforceLimitInfoHandler>(sp));

            client.AddResilienceHandler("salesforce", static (pipeline, context) =>
                {
                    var resilience = context.ServiceProvider.GetRequiredService<IOptions<SalesforceConfig>>().Value.Resilience;

                    // Streamed uploads (large files) are sent within the request: they get UploadTimeout instead.
                    pipeline.AddTimeout(new TimeoutStrategyOptions
                    {
                        TimeoutGenerator = args => ValueTask.FromResult(IsUpload(args.Context) ? resilience.UploadTimeout : resilience.TotalTimeout)
                    });

                    if (resilience.MaxRetryAttempts > 0)
                    {
                        var retry = new HttpRetryStrategyOptions
                        {
                            MaxRetryAttempts = resilience.MaxRetryAttempts,
                            Delay = resilience.RetryDelay,
                            BackoffType = DelayBackoffType.Exponential,
                            UseJitter = true
                        };

                        // POST/PATCH/DELETE may have been applied even if the response was lost; never resend them.
                        retry.DisableForUnsafeHttpMethods();
                        pipeline.AddRetry(retry);
                    }

                    pipeline.AddTimeout(new TimeoutStrategyOptions
                    {
                        TimeoutGenerator = args => ValueTask.FromResult(IsUpload(args.Context) ? resilience.UploadTimeout : resilience.AttemptTimeout)
                    });
                });

            client.AddHttpMessageHandler(ActivatorUtilities.GetServiceOrCreateInstance<SalesforceAuthDelegatingHandler>);

            return services;
        }
    }

    private static bool IsUpload(ResilienceContext context)
        => context.GetRequestMessage() is { } request
           && request.Options.TryGetValue(SalesforceRequestOptions.NotReplayable, out var notReplayable) && notReplayable;
}
