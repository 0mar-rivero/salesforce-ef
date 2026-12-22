namespace Sussman.Salesforce.Authentication;

/// <summary>
/// Signs in to Salesforce, e.g. with an OAuth flow this library doesn't have. Meant for an app to implement: register it
/// as a service and leave <c>Authentication</c> unset. Its tokens are cached in memory, and asked for again when Salesforce rejects one.
/// </summary>
/// <remarks>Members added in a minor version have a default implementation.</remarks>
public interface ISalesforceAuthenticator
{
    Task<SalesforceToken> GetTokenAsync(CancellationToken cancellationToken = default);
}