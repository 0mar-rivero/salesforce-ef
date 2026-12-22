namespace Sussman.Salesforce.Authentication;

/// <summary>Shared plumbing for authenticators that call <c>/services/oauth2/token</c>.</summary>
internal static class SalesforceTokenEndpoint
{
    /// <summary>Key of the <see cref="HttpClient"/> (base address: the domain URL) used to request tokens.</summary>
    public const string HttpClientName = "Sussman.Salesforce.Token";

    public static async Task<SalesforceToken> RequestTokenAsync(
        HttpClient httpClient,
        IEnumerable<KeyValuePair<string, string>> form,
        CancellationToken cancellationToken)
    {
        using var content = new FormUrlEncodedContent(form);
        HttpResponseMessage response;
        try
        {
            response = await httpClient.PostAsync("/services/oauth2/token", content, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            // An unknown host, a refused connection, a TLS failure: usually a wrong DomainUrl.
            throw new HttpRequestException(
                e.HttpRequestError,
                $"Couldn't reach Salesforce at {httpClient.BaseAddress} to sign in ({e.Message}). Check DomainUrl: the org's My Domain URL, "
                + "e.g. https://acme.my.salesforce.com, or https://acme--dev.sandbox.my.salesforce.com for a sandbox.",
                e,
                e.StatusCode);
        }
        catch (OperationCanceledException e) when (e.InnerException is TimeoutException && !cancellationToken.IsCancellationRequested)
        {
            // HttpClient.Timeout: nobody canceled.
            throw SalesforceTimeouts.SignIn(e);
        }

        using var _ = response;

        if (!response.IsSuccessStatusCode)
        {
            // OAuth failures come back as { "error": "invalid_grant", "error_description": "..." }.
            throw await SalesforceApiException.FromResponseAsync(response, cancellationToken).ConfigureAwait(false);
        }

        var token = await SalesforceHttp.ReadJsonAsync<SalesforceToken>(response, sync: false, SalesforceJson.Read, cancellationToken).ConfigureAwait(false);

        return token is { AccessToken.Length: > 0 }
            ? token
            : throw new SalesforceException("Salesforce returned a token response without an access token.");
    }
}
