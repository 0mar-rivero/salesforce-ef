using System.Net.Http.Json;

namespace Salesforce.Authentication;

/// <summary>Shared plumbing for authenticators that call <c>/services/oauth2/token</c>.</summary>
public static class SalesforceTokenEndpoint
{
    /// <summary>Key of the <see cref="HttpClient"/> (base address: the domain URL) used to request tokens.</summary>
    public const string HttpClientName = "Salesforce.Token";

    public static async Task<SalesforceToken> RequestTokenAsync(
        HttpClient httpClient,
        IEnumerable<KeyValuePair<string, string>> form,
        CancellationToken cancellationToken)
    {
        using var content = new FormUrlEncodedContent(form);
        using var response = await httpClient.PostAsync("/services/oauth2/token", content, cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            // OAuth failures come back as { "error": "invalid_grant", "error_description": "..." }.
            throw await SalesforceApiException.FromResponseAsync(response, cancellationToken).ConfigureAwait(false);
        }

        var token = await response.Content.ReadFromJsonAsync<SalesforceToken>(cancellationToken).ConfigureAwait(false);

        return token is { AccessToken.Length: > 0 }
            ? token
            : throw new InvalidOperationException("Salesforce returned a token response without an access token.");
    }
}
