using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;
using Polly;
using Polly.Timeout;
using Salesforce.Authentication;
using Salesforce.Configuration;

namespace Salesforce;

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
                .BindConfiguration(configSectionName)
                .ValidateDataAnnotations();

            return services.AddSalesforceCore();
        }

        /// <summary>Registers the Salesforce connection configured in code, without requiring <c>IConfiguration</c>.</summary>
        public SalesforceBuilder AddSalesforce(Action<SalesforceConfig> configure)
        {
            ArgumentNullException.ThrowIfNull(configure);

            services.AddOptions<SalesforceConfig>()
                .Configure(configure)
                .ValidateDataAnnotations();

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

            services.TryAddKeyedScoped<ISalesforceAuthenticator, ClientCredentialsAuthenticator>(nameof(AuthenticationFlowType.ClientCredentials));
            services.TryAddKeyedScoped<ISalesforceAuthenticator, JwtBearerAuthenticator>(nameof(AuthenticationFlowType.JwtBearer));

            services.AddHybridCache();
            services.TryAddScoped<ISalesforceTokenProvider, SalesforceTokenProvider>();
            services.TryAddSingleton<SalesforceApiLimits>();
            services.TryAddSingleton(sp => new SalesforceClientMetrics(
                sp.GetRequiredService<SalesforceApiLimits>(), sp.GetService<System.Diagnostics.Metrics.IMeterFactory>()));

            return new SalesforceBuilder(services);
        }
    }
}

/// <summary>Adds Salesforce API clients that share the connection registered by <c>AddSalesforce()</c>.</summary>
public sealed class SalesforceBuilder(IServiceCollection services)
{
    public IServiceCollection Services { get; } = services;

    /// <summary>
    /// Registers an API client of type <typeparamref name="TClient"/> over an <see cref="HttpClient"/> with the Salesforce
    /// pipeline: base address <c>{DomainUrl}/services/data/v{ApiVersion}/</c>, tracing, API-limit tracking, retries and
    /// timeouts, and authentication (as the current user, see <see cref="ISalesforceUserContext"/>). For API packages.
    /// </summary>
    /// <param name="factory">Creates the client from its <see cref="HttpClient"/>, in the caller's scope.</param>
    public IHttpClientBuilder AddApiClient<TClient>(Func<HttpClient, IServiceProvider, TClient> factory)
        where TClient : class
    {
        ArgumentNullException.ThrowIfNull(factory);

        // Registered already (e.g. by a library and by the app): the pipeline is configured once.
        if (Services.Any(d => d.ServiceType == typeof(ApiClientRegistration<TClient>)))
        {
            return Services.AddHttpClient(HttpClientName<TClient>());
        }

        Services.AddSingleton<ApiClientRegistration<TClient>>();

        // Handler order (outermost first): tracing -> limit tracking -> retries/timeouts -> authentication.
        // Retries therefore go through authentication again, and limits are read from the final response.
        // Every handler below supports synchronous Send, so synchronous calls can use synchronous I/O.
        var client = Services.AddHttpClient(HttpClientName<TClient>(), (sp, c) =>
        {
            var options = sp.GetRequiredService<IOptions<SalesforceConfig>>().Value;

            c.BaseAddress = new UriBuilder(options.DomainUrl)
            {
                Path = $"/services/data/v{options.ApiVersion}/"
            }.Uri;

            // Timeouts are enforced by the resilience pipeline.
            c.Timeout = Timeout.InfiniteTimeSpan;
        });

        client.AddTypedClient(factory);

        // The API budget first: a request it refuses isn't sent, so isn't traced as a Salesforce call.
        client.AddHttpMessageHandler(sp => ActivatorUtilities.CreateInstance<SalesforceLimitInfoHandler>(sp));
        client.AddHttpMessageHandler(sp => ActivatorUtilities.CreateInstance<SalesforceTelemetryHandler>(sp));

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

                // POST/PATCH/DELETE may have been applied even if the response was lost; never resend them, nor requests
                // marked NoRetry (a GET with effects).
                retry.DisableForUnsafeHttpMethods();
                var shouldHandle = retry.ShouldHandle;
                retry.ShouldHandle = args => args.Context.GetRequestMessage() is { } request
                                             && request.Options.TryGetValue(SalesforceRequestOptions.NoRetry, out var noRetry) && noRetry
                    ? PredicateResult.False()
                    : shouldHandle(args);
                pipeline.AddRetry(retry);
            }

            pipeline.AddTimeout(new TimeoutStrategyOptions
            {
                TimeoutGenerator = args => ValueTask.FromResult(IsUpload(args.Context) ? resilience.UploadTimeout : resilience.AttemptTimeout)
            });
        });

        client.AddHttpMessageHandler(ActivatorUtilities.GetServiceOrCreateInstance<SalesforceAuthDelegatingHandler>);
        return client;
    }

    /// <summary>The name of the <see cref="HttpClient"/> of an API client registered with <see cref="AddApiClient{TClient}"/>.</summary>
    public static string HttpClientName<TClient>() => typeof(TClient).FullName ?? typeof(TClient).Name;

    /// <summary>Marks an API client type as registered.</summary>
    private sealed class ApiClientRegistration<TClient>;

    private static bool IsUpload(ResilienceContext context)
        => context.GetRequestMessage() is { } request
           && request.Options.TryGetValue(SalesforceRequestOptions.NotReplayable, out var notReplayable) && notReplayable;
}
