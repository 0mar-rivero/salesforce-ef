using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Salesforce.Client.Configuration;

namespace Salesforce.Client.Auth;

/// <summary>
/// Attaches a cached bearer token to each request, refreshes it once on 401, and sends data requests to the
/// token's <c>instance_url</c> (so <see cref="SalesforceConfig.DomainUrl"/> may be a login host such as
/// <c>https://login.salesforce.com</c>).
/// </summary>
public class SalesforceAuthDelegatingHandler(
    IOptions<SalesforceConfig> options,
    IServiceProvider serviceProvider,
    HybridCache cache)
    : DelegatingHandler
{
    // Salesforce sessions typically last at least an hour; refresh a little earlier. A 401 also forces a refresh.
    // Access tokens are credentials: keep them in this process's memory only, never in a distributed cache
    // (e.g. Redis) the application may have registered for HybridCache.
    private readonly HybridCacheEntryOptions _cacheOptions = new()
    {
        Expiration = TimeSpan.FromMinutes(55),
        LocalCacheExpiration = TimeSpan.FromMinutes(55),
        Flags = HybridCacheEntryFlags.DisableDistributedCache
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var authenticator = GetAuthenticator();
        var cacheKey = GetCacheKey(authenticator);

        var token = await cache.GetOrCreateAsync(
            cacheKey,
            authenticator,
            static async (state, ct) => await state.GetTokenAsync(ct).ConfigureAwait(false),
            _cacheOptions,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        Authorize(request, token);

        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (response.StatusCode is not HttpStatusCode.Unauthorized || IsNotReplayable(request))
        {
            return response;
        }

        // The cached token was most likely revoked or expired early; refresh it and retry once.
        response.Dispose();

        token = await authenticator.GetTokenAsync(cancellationToken).ConfigureAwait(false);
        await cache.SetAsync(cacheKey, token, _cacheOptions, cancellationToken: cancellationToken).ConfigureAwait(false);

        // A request message can only be sent once, so the retry needs a copy.
        var retry = CloneRequest(request);
        Authorize(retry, token);

        return await base.SendAsync(retry, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Synchronous sends (from synchronous EF Core calls). Only a token request (on a cache miss or a 401, about once
    /// an hour) blocks on asynchronous work.
    /// </summary>
    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var authenticator = GetAuthenticator();
        var cacheKey = GetCacheKey(authenticator);

        // Started on the thread pool, so continuations of a token request (whose code may not use ConfigureAwait(false))
        // never need this thread's synchronization context. On a cache hit this completes immediately.
        var token = Wait(() => cache.GetOrCreateAsync(
            cacheKey,
            authenticator,
            static async (state, ct) => await state.GetTokenAsync(ct).ConfigureAwait(false),
            _cacheOptions,
            cancellationToken: cancellationToken).AsTask(), cancellationToken);

        Authorize(request, token);

        var response = base.Send(request, cancellationToken);
        if (response.StatusCode is not HttpStatusCode.Unauthorized || IsNotReplayable(request))
        {
            return response;
        }

        response.Dispose();

        token = Wait(() => authenticator.GetTokenAsync(cancellationToken), cancellationToken);
        Wait(() => cache.SetAsync(cacheKey, token, _cacheOptions, cancellationToken: cancellationToken).AsTask(), cancellationToken);

        var retry = CloneRequest(request);
        Authorize(retry, token);

        return base.Send(retry, cancellationToken);
    }

    // The work starts on the thread pool (inside Task.Run), so blocking can't deadlock under a synchronization context.
    private static T Wait<T>(Func<Task<T>> start, CancellationToken cancellationToken)
        => Task.Run(start, cancellationToken).GetAwaiter().GetResult();

    private static void Wait(Func<Task> start, CancellationToken cancellationToken)
        => Task.Run(start, cancellationToken).GetAwaiter().GetResult();

    private static void Authorize(HttpRequestMessage request, SalesforceToken token)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);

        // Data must be requested from the org's instance, which the token response names. This differs from the
        // configured domain when authenticating through login.salesforce.com or test.salesforce.com.
        if (request.RequestUri is { IsAbsoluteUri: true } uri
            && Uri.TryCreate(token.InstanceUrl, UriKind.Absolute, out var instance)
            && !string.Equals(uri.Authority, instance.Authority, StringComparison.OrdinalIgnoreCase))
        {
            request.RequestUri = new UriBuilder(uri) { Scheme = instance.Scheme, Host = instance.Host, Port = instance.Port }.Uri;
        }
    }

    /// <summary>A streamed upload: its content was consumed, so a retry would send nothing.</summary>
    private static bool IsNotReplayable(HttpRequestMessage request)
        => request.Options.TryGetValue(SalesforceRequestOptions.NotReplayable, out var notReplayable) && notReplayable;

    private static HttpRequestMessage CloneRequest(HttpRequestMessage request)
    {
        var clone = new HttpRequestMessage(request.Method, request.RequestUri)
        {
            Content = request.Content,
            Version = request.Version,
            VersionPolicy = request.VersionPolicy
        };

        foreach (var header in request.Headers)
        {
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        foreach (var option in request.Options)
        {
            clone.Options.Set(new HttpRequestOptionsKey<object?>(option.Key), option.Value);
        }

        return clone;
    }

    private ISalesforceAuthenticator GetAuthenticator()
        => options.Value.Authentication switch
        {
            null => serviceProvider.GetService<ISalesforceAuthenticator>()
                    ?? throw new InvalidOperationException(
                        "No Salesforce authentication is configured. Set Salesforce:Authentication, or register a custom ISalesforceAuthenticator."),
            { Flow: var flow } => serviceProvider.GetKeyedService<ISalesforceAuthenticator>(flow.ToString())
                                  ?? throw new InvalidOperationException($"No Salesforce authenticator is registered for the {flow} flow.")
        };

    private string GetCacheKey(ISalesforceAuthenticator authenticator)
    {
        var config = options.Value;
        return $"SalesforceToken:{authenticator.GetType().FullName}:{config.DomainUrl}:{config.Authentication?.ClientId}:{config.Authentication?.Username}";
    }
}
