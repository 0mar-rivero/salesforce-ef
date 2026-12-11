namespace Salesforce.Client.Auth;

/// <summary>
/// The Salesforce user the current request (e.g. a web request) acts for. Register an implementation as a scoped service
/// (<c>services.AddScoped&lt;ISalesforceUserContext, MyUserContext&gt;()</c>); clients resolved in that scope (and
/// contexts registered with <c>AddDbContext</c> and <c>UseSalesforce()</c>) then call Salesforce as that user, so
/// Salesforce applies the user's permissions and sharing, and records show the user as their creator.
/// </summary>
/// <remarks>
/// Return <c>null</c> from both members to use the configured integration user.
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
