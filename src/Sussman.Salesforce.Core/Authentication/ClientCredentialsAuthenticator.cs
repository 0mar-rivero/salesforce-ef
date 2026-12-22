using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Sussman.Salesforce.Configuration;

namespace Sussman.Salesforce.Authentication;

/// <summary>OAuth 2.0 client credentials flow.</summary>
internal sealed class ClientCredentialsAuthenticator(
    [FromKeyedServices(SalesforceTokenEndpoint.HttpClientName)] HttpClient httpClient,
    IOptions<SalesforceConfig> options)
    : ISalesforceAuthenticator
{
    public Task<SalesforceToken> GetTokenAsync(CancellationToken cancellationToken = default)
    {
        var auth = options.Value.Authentication
                   ?? throw new InvalidOperationException("Salesforce:Authentication is not configured.");

        if (string.IsNullOrEmpty(auth.ClientId) || string.IsNullOrEmpty(auth.ClientSecret))
        {
            throw new InvalidOperationException("The client credentials flow requires Salesforce:Authentication:ClientId and ClientSecret.");
        }

        return SalesforceTokenEndpoint.RequestTokenAsync(httpClient,
        [
            new("grant_type", "client_credentials"),
            new("client_id", auth.ClientId),
            new("client_secret", auth.ClientSecret)
        ], cancellationToken);
    }
}
