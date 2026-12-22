using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Sussman.Salesforce.Configuration;

namespace Sussman.Salesforce.Authentication;

/// <summary>
/// Attaches a cached bearer token to each request, refreshes it once on 401, and sends data requests to the
/// token's <c>instance_url</c> (so <see cref="SalesforceConfig.DomainUrl"/> may be a login host such as
/// <c>https://login.salesforce.com</c>).
/// </summary>
internal sealed class SalesforceAuthDelegatingHandler(
    IOptions<SalesforceConfig> options,
    IServiceProvider serviceProvider,
    HybridCache cache)
    : DelegatingHandler
{
    private readonly SalesforceTokenProvider _tokens = new(options, serviceProvider, cache);
    private static HybridCacheEntryOptions _cacheOptions => SalesforceTokenProvider.CacheOptions;

    private ValueTask<SalesforceTokenProvider.TokenSource> GetTokenSourceAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Options.TryGetValue(SalesforceRequestOptions.UserContext, out var user);
        return _tokens.GetTokenSourceAsync(user, cancellationToken);
    }

    private SalesforceTokenProvider.TokenSource GetDefaultTokenSource() => _tokens.GetDefaultTokenSource();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        SalesforceUnsent.SetSigningIn(request, true);
        var source = await GetTokenSourceAsync(request, cancellationToken).ConfigureAwait(false);
        var token = source.Token ?? await cache.GetOrCreateAsync(
            source.CacheKey!,
            source.Fetch!,
            static async (fetch, ct) => await fetch(ct).ConfigureAwait(false),
            _cacheOptions,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        Authorize(request, token);
        SalesforceUnsent.SetSigningIn(request, false);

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
        SalesforceUnsent.SetSigningIn(request, true);

        token = await source.Fetch(cancellationToken).ConfigureAwait(false);
        await cache.SetAsync(source.CacheKey!, token, _cacheOptions, cancellationToken: cancellationToken).ConfigureAwait(false);

        // A request message can only be sent once, so the retry needs a copy.
        var retry = CloneRequest(request);
        Authorize(retry, token);
        SalesforceUnsent.SetSigningIn(request, false);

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
        SalesforceUnsent.SetSigningIn(request, true);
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
        SalesforceUnsent.SetSigningIn(request, false);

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
        SalesforceUnsent.SetSigningIn(request, true);

        token = Wait(() => source.Fetch(cancellationToken), cancellationToken);
        Wait(() => cache.SetAsync(source.CacheKey!, token, _cacheOptions, cancellationToken: cancellationToken).AsTask(), cancellationToken);

        var retry = CloneRequest(request);
        Authorize(retry, token);
        SalesforceUnsent.SetSigningIn(request, false);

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
}
