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
        var source = await GetTokenSourceAsync(request, cancellationToken).ConfigureAwait(false);
        var token = source.Token ?? await cache.GetOrCreateAsync(
            source.CacheKey!,
            source.Fetch!,
            static async (fetch, ct) => await fetch(ct).ConfigureAwait(false),
            _cacheOptions,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        Authorize(request, token);

        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        // A token the user supplied can't be refreshed here.
        if (response.StatusCode is not HttpStatusCode.Unauthorized || source.Fetch == null)
        {
            return response;
        }

        // A streamed upload can't be sent again; drop the rejected token so the next request gets a new one.
        if (IsNotReplayable(request))
        {
            await cache.RemoveAsync(source.CacheKey!, cancellationToken).ConfigureAwait(false);
            return response;
        }

        // The cached token was most likely revoked or expired early; refresh it and retry once.
        response.Dispose();

        token = await source.Fetch(cancellationToken).ConfigureAwait(false);
        await cache.SetAsync(source.CacheKey!, token, _cacheOptions, cancellationToken: cancellationToken).ConfigureAwait(false);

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
        // Started on the thread pool, so continuations of a token request (whose code may not use ConfigureAwait(false))
        // never need this thread's synchronization context. On a cache hit this completes immediately. Without a user
        // context, the token source is known without any asynchronous work.
        var source = request.Options.TryGetValue(SalesforceRequestOptions.UserContext, out _)
            ? Wait(() => GetTokenSourceAsync(request, cancellationToken).AsTask(), cancellationToken)
            : GetDefaultTokenSource();
        var token = source.Token ?? Wait(() => cache.GetOrCreateAsync(
            source.CacheKey!,
            source.Fetch!,
            static async (fetch, ct) => await fetch(ct).ConfigureAwait(false),
            _cacheOptions,
            cancellationToken: cancellationToken).AsTask(), cancellationToken);

        Authorize(request, token);

        var response = base.Send(request, cancellationToken);
        if (response.StatusCode is not HttpStatusCode.Unauthorized || source.Fetch == null)
        {
            return response;
        }

        if (IsNotReplayable(request))
        {
            Wait(() => cache.RemoveAsync(source.CacheKey!, cancellationToken).AsTask(), cancellationToken);
            return response;
        }

        response.Dispose();

        token = Wait(() => source.Fetch(cancellationToken), cancellationToken);
        Wait(() => cache.SetAsync(source.CacheKey!, token, _cacheOptions, cancellationToken: cancellationToken).AsTask(), cancellationToken);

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

    /// <summary>
    /// Where the request's token comes from: a token the user supplied (<see cref="TokenSource.Token"/>), or a flow's token
    /// cached under <see cref="TokenSource.CacheKey"/> (per user when acting as one).
    /// </summary>
    private sealed record TokenSource(SalesforceToken? Token, string? CacheKey, Func<CancellationToken, Task<SalesforceToken>>? Fetch);

    private async ValueTask<TokenSource> GetTokenSourceAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Options.TryGetValue(SalesforceRequestOptions.UserContext, out var user);
        if (user != null && await user.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false) is { } userToken)
        {
            return new TokenSource(userToken, null, null);
        }

        var authenticator = GetAuthenticator();
        if (user?.Username is { Length: > 0 } username)
        {
            return authenticator is JwtBearerAuthenticator jwt
                ? new TokenSource(null, GetCacheKey(authenticator, username), ct => jwt.GetTokenAsync(username, ct))
                : throw new InvalidOperationException(
                    $"Acting as a user (ISalesforceUserContext.Username) requires the JWT bearer flow, not {authenticator.GetType().Name}. "
                    + "Configure Salesforce:Authentication:Flow = JwtBearer, or return the user's own token from GetAccessTokenAsync.");
        }

        return GetDefaultTokenSource(authenticator);
    }

    private TokenSource GetDefaultTokenSource(ISalesforceAuthenticator? authenticator = null)
    {
        authenticator ??= GetAuthenticator();
        return new TokenSource(null, GetCacheKey(authenticator, options.Value.Authentication?.Username), authenticator.GetTokenAsync);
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

    private string GetCacheKey(ISalesforceAuthenticator authenticator, string? username)
    {
        var config = options.Value;
        // Usernames are case-insensitive: one cache entry (and token) per user.
        return $"SalesforceToken:{authenticator.GetType().FullName}:{config.DomainUrl}:{config.Authentication?.ClientId}:{username?.ToLowerInvariant()}";
    }
}
