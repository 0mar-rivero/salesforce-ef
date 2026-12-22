using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Sussman.Salesforce.Configuration;

namespace Sussman.Salesforce.Authentication;

/// <summary>Access tokens for calls to Salesforce, for API clients that don't go through the HTTP pipeline (e.g. gRPC).</summary>
/// <remarks>Implemented by this library. Minor versions may add members; mock it rather than implementing it.</remarks>
public interface ISalesforceTokenProvider
{
    /// <summary>
    /// A token for <paramref name="user"/> (see <see cref="ISalesforceUserContext"/>), or for the configured user when null:
    /// cached in memory, and fetched when missing or <paramref name="forceRefresh"/> (after Salesforce rejected it).
    /// </summary>
    ValueTask<SalesforceToken> GetTokenAsync(ISalesforceUserContext? user = null, bool forceRefresh = false, CancellationToken cancellationToken = default);
}

/// <summary>
/// Gets tokens through the configured flow (or the user's own), cached per user in this process's memory. Used by the HTTP
/// pipeline and by the clients of other transports.
/// </summary>
internal sealed class SalesforceTokenProvider(IOptions<SalesforceConfig> options, IServiceProvider serviceProvider, HybridCache cache)
    : ISalesforceTokenProvider
{
    // Salesforce sessions typically last at least an hour; refresh a little earlier. A 401 also forces a refresh.
    // Access tokens are credentials: keep them in this process's memory only, never in a distributed cache
    // (e.g. Redis) the application may have registered for HybridCache.
    internal static readonly HybridCacheEntryOptions CacheOptions = new()
    {
        Expiration = TimeSpan.FromMinutes(55),
        LocalCacheExpiration = TimeSpan.FromMinutes(55),
        Flags = HybridCacheEntryFlags.DisableDistributedCache
    };

    public async ValueTask<SalesforceToken> GetTokenAsync(
        ISalesforceUserContext? user = null, bool forceRefresh = false, CancellationToken cancellationToken = default)
    {
        try
        {
            return await GetTokenCoreAsync(user, forceRefresh, cancellationToken).ConfigureAwait(false);
        }
        catch (Polly.Timeout.TimeoutRejectedException e)
        {
            // Of a resilience handler the app added to every HttpClient. Not translated within the HTTP pipeline, which retries it.
            throw SalesforceTimeouts.SignIn(e);
        }
    }

    private async ValueTask<SalesforceToken> GetTokenCoreAsync(ISalesforceUserContext? user, bool forceRefresh, CancellationToken cancellationToken)
    {
        var source = await GetTokenSourceAsync(user, cancellationToken).ConfigureAwait(false);
        if (source.Token != null)
        {
            return source.Token;
        }

        if (forceRefresh)
        {
            var token = await source.Fetch!(cancellationToken).ConfigureAwait(false);
            await cache.SetAsync(source.CacheKey!, token, CacheOptions, cancellationToken: cancellationToken).ConfigureAwait(false);
            return token;
        }

        return await cache.GetOrCreateAsync(
            source.CacheKey!,
            source.Fetch!,
            static async (fetch, ct) => await fetch(ct).ConfigureAwait(false),
            CacheOptions,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Where the request's token comes from: a token the user supplied (<see cref="TokenSource.Token"/>), or a flow's token
    /// cached under <see cref="TokenSource.CacheKey"/> (per user when acting as one).
    /// </summary>
    internal sealed record TokenSource(SalesforceToken? Token, string? CacheKey, Func<CancellationToken, Task<SalesforceToken>>? Fetch);

    internal async ValueTask<TokenSource> GetTokenSourceAsync(ISalesforceUserContext? user, CancellationToken cancellationToken)
    {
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

    internal TokenSource GetDefaultTokenSource(ISalesforceAuthenticator? authenticator = null)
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
