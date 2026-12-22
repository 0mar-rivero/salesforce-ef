using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;
using Polly;
using Polly.Timeout;
using Sussman.Salesforce.Authentication;
using Sussman.Salesforce.Configuration;

namespace Sussman.Salesforce;

/// <summary>
/// Adds Salesforce API clients that share the connection registered by <c>AddSalesforce()</c> (or by
/// <c>AddKeyedSalesforce(key, ...)</c>, then resolved by its key).
/// </summary>
public sealed class SalesforceBuilder
{
    // Internal: AddSalesforce() returns it.
    internal SalesforceBuilder(IServiceCollection services) => Services = services;

    internal SalesforceBuilder(IServiceCollection connectionServices, IServiceCollection applicationServices, SalesforceKeyedConnection connection)
        : this(connectionServices)
    {
        ApplicationServices = applicationServices;
        Connection = connection;
    }

    /// <summary>The connection's services: the application's, or for a keyed connection, its own.</summary>
    public IServiceCollection Services { get; }

    /// <summary>For a keyed connection, the application's services (where its clients are resolved by key).</summary>
    internal IServiceCollection? ApplicationServices { get; }

    internal SalesforceKeyedConnection? Connection { get; }

    /// <summary>
    /// Makes a service of a keyed connection resolvable from the application, by the connection's key (each application
    /// scope with a scope of the connection's); for the default connection, nothing to do.
    /// </summary>
    internal void Expose<TService>()
        where TService : class
    {
        if (Connection is { } connection && ApplicationServices is { } application)
        {
            if (ReferenceEquals(connection.Key, KeyedService.AnyKey))
            {
                // AddSalesforceConnections: any key, except those of connections registered by key, which have only their own clients.
                application.TryAddKeyedScoped<TService>(connection.Key, (sp, key) =>
                    sp.GetService<SalesforceKeyedConnection.Registry>()?.Connections.ContainsKey(key!) == true
                        ? throw new InvalidOperationException(
                            $"The Salesforce connection '{key}' (AddKeyedSalesforce) has no {typeof(TService).Name}: add it to that connection's builder "
                            + $"(AddKeyedSalesforce(\"{key}\", ...)), as connections created by AddSalesforceConnections don't apply to registered keys.")
                        : sp.GetRequiredKeyedService<SalesforceKeyedScope>(key).Services.GetRequiredService<TService>());
                return;
            }

            application.TryAddKeyedScoped<TService>(connection.Key,
                (sp, key) => sp.GetRequiredKeyedService<SalesforceKeyedScope>(key).Services.GetRequiredService<TService>());
        }
    }

    /// <summary>
    /// Registers an API client of type <typeparamref name="TClient"/> over an <see cref="HttpClient"/> with the Salesforce
    /// pipeline: base address <c>{DomainUrl}/services/data/v{ApiVersion}/</c>, tracing, API-limit tracking, retries and
    /// timeouts, and authentication: as the user in the request's <see cref="SalesforceRequestOptions.UserContext"/> option, or
    /// as the configured one. For API packages, and your own clients of other Salesforce APIs.
    /// </summary>
    /// <param name="factory">Creates the client from its <see cref="HttpClient"/>, in the caller's scope.</param>
    public IHttpClientBuilder AddApiClient<TClient>(Func<HttpClient, IServiceProvider, TClient> factory)
        where TClient : class
    {
        ArgumentNullException.ThrowIfNull(factory);

        Expose<TClient>();

        // Registered already (e.g. by a library and by the app): the pipeline is configured once.
        if (Services.Any(d => d.ServiceType == typeof(ApiClientRegistration<TClient>)))
        {
            return Services.AddHttpClient(HttpClientName<TClient>());
        }

        Services.AddSingleton<ApiClientRegistration<TClient>>();

        // Handler order (outermost first): limit tracking -> tracing -> timeout translation -> retries/timeouts -> response body -> authentication.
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

        // Right outside the pipeline, whose retries look for Polly's own timeout exception.
        client.AddHttpMessageHandler(() => new SalesforceTimeoutHandler());

        client.AddResilienceHandler("salesforce", static (pipeline, context) =>
        {
            var resilience = context.ServiceProvider.GetRequiredService<IOptions<SalesforceConfig>>().Value.Resilience;

            // Streamed uploads (large files) are sent within the request: they get UploadTimeout instead. A request of
            // several queries gets the time each would have had on its own.
            pipeline.AddTimeout(new TimeoutStrategyOptions
            {
                TimeoutGenerator = args => ValueTask.FromResult(GetTimeout(args.Context, resilience, resilience.TotalTimeout))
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
                // marked NoRetry (a GET with effects). A POST that only runs queries has none.
                var isTransient = retry.ShouldHandle;
                retry.DisableForUnsafeHttpMethods();
                var shouldHandle = retry.ShouldHandle;
                retry.ShouldHandle = args => args.Context.GetRequestMessage() is { } request
                                             && request.Options.TryGetValue(SalesforceRequestOptions.NoRetry, out var noRetry) && noRetry
                    ? PredicateResult.False()
                    : QueryCount(args.Context) > 0
                        ? isTransient(args)
                        : shouldHandle(args);
                pipeline.AddRetry(retry);
            }

            pipeline.AddTimeout(new TimeoutStrategyOptions
            {
                TimeoutGenerator = args => ValueTask.FromResult(GetTimeout(args.Context, resilience, resilience.AttemptTimeout))
            });
        });

        client.AddHttpMessageHandler(sp => ActivatorUtilities.CreateInstance<SalesforceResponseBodyHandler>(sp));
        client.AddHttpMessageHandler(ActivatorUtilities.GetServiceOrCreateInstance<SalesforceAuthDelegatingHandler>);
        return client;
    }

    /// <summary>The name of the <see cref="HttpClient"/> of an API client registered with <see cref="AddApiClient{TClient}"/>.</summary>
    public static string HttpClientName<TClient>() => typeof(TClient).FullName ?? typeof(TClient).Name;

    /// <summary>Marks an API client type as registered.</summary>
    private sealed class ApiClientRegistration<TClient>;

    private static TimeSpan GetTimeout(ResilienceContext context, SalesforceResilienceConfig resilience, TimeSpan timeout)
        => IsUpload(context) ? resilience.UploadTimeout : timeout * Math.Max(1, QueryCount(context));

    /// <summary>The number of queries of a request that only runs queries (<see cref="SalesforceRequestOptions.Queries"/>), or 0.</summary>
    private static int QueryCount(ResilienceContext context)
        => context.GetRequestMessage() is { } request && request.Options.TryGetValue(SalesforceRequestOptions.Queries, out var queries) ? queries : 0;

    private static bool IsUpload(ResilienceContext context)
        => context.GetRequestMessage() is { } request
           && request.Options.TryGetValue(SalesforceRequestOptions.NotReplayable, out var notReplayable) && notReplayable;
}
