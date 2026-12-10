namespace Salesforce.Client.Auth;

public interface ISalesforceAuthenticator
{
    Task<SalesforceToken> GetTokenAsync(CancellationToken cancellationToken = default);
}