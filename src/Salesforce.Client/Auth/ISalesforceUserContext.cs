namespace Salesforce.Client.Auth;

/// <summary>
/// The Salesforce user the current request (e.g. a web request) acts for. Its members are read for every API call, so
/// register it as a singleton that reads the ambient request, e.g. through <c>IHttpContextAccessor</c>
/// (<c>services.AddSingleton&lt;ISalesforceUserContext, SignedInSalesforceUser&gt;()</c>). Clients and contexts then call
/// Salesforce as that user, so Salesforce applies the user's permissions and sharing, and records show the user as their
/// creator.
/// </summary>
/// <remarks>
/// Return <c>null</c> from both members to use the configured integration user (e.g. outside a request). Don't keep
/// per-request state in fields: a client (or a pooled context) can outlive the request it was created in.
/// </remarks>
public interface ISalesforceUserContext
{
    /// <summary>
    /// The username to act as with the JWT bearer flow (e.g. the signed-in user's Salesforce username). The user must be
    /// pre-authorized for the connected app. Tokens are cached per user, in memory.
    /// </summary>
    string? Username { get; }

    /// <summary>
    /// An access token the user obtained, e.g. by signing in with Salesforce (OpenID Connect), used as-is instead of the
    /// configured flow. The provider can't refresh it: an expired token fails with 401, so return a fresh one.
    /// </summary>
    ValueTask<SalesforceToken?> GetAccessTokenAsync(CancellationToken cancellationToken) => ValueTask.FromResult<SalesforceToken?>(null);
}

/// <summary>Request options used to pass the user context from <see cref="SalesforceClient"/> to the authentication handler.</summary>
public static class SalesforceRequestOptions
{
    public static readonly HttpRequestOptionsKey<ISalesforceUserContext> UserContext = new("Salesforce.UserContext");
}
