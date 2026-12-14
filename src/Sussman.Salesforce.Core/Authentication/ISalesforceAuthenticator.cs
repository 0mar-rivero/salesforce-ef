namespace Sussman.Salesforce.Authentication;

public interface ISalesforceAuthenticator
{
    Task<SalesforceToken> GetTokenAsync(CancellationToken cancellationToken = default);
}