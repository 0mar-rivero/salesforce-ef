using System.Net.Http.Json;
using System.Text.Json;
using Sussman.Salesforce.Authentication;

namespace Sussman.Salesforce;

/// <summary>HTTP helpers shared by the Salesforce API clients.</summary>
internal static class SalesforceHttp
{
    /// <summary>
    /// Sends a request as <paramref name="user"/> (or the configured user), synchronously with
    /// <see cref="HttpClient.Send(HttpRequestMessage, HttpCompletionOption, CancellationToken)"/> when <paramref name="sync"/>,
    /// and throws <see cref="SalesforceApiException"/> for an unsuccessful response.
    /// </summary>
    public static async ValueTask<HttpResponseMessage> SendAsync(
        HttpClient httpClient,
        HttpRequestMessage request,
        ISalesforceUserContext? user,
        bool sync,
        CancellationToken cancellationToken,
        HttpCompletionOption completionOption = HttpCompletionOption.ResponseContentRead)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(request);

        if (user != null)
        {
            request.Options.Set(SalesforceRequestOptions.UserContext, user);
        }

        var response = sync
            ? httpClient.Send(request, completionOption, cancellationToken)
            : await httpClient.SendAsync(request, completionOption, cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            using (response)
            {
                throw sync
                    ? SalesforceApiException.FromResponse(response, cancellationToken)
                    : await SalesforceApiException.FromResponseAsync(response, cancellationToken).ConfigureAwait(false);
            }
        }

        return response;
    }

    /// <summary>Reads a JSON response body, with <paramref name="options"/>' metadata (a client package's: see <see cref="SalesforceJson"/>).</summary>
    public static async ValueTask<T?> ReadJsonAsync<T>(HttpResponseMessage response, bool sync, JsonSerializerOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        var info = options.Info<T>();
        if (!sync)
        {
            return await response.Content.ReadFromJsonAsync(info, cancellationToken).ConfigureAwait(false);
        }

        using var stream = response.Content.ReadAsStream(cancellationToken);
        return JsonSerializer.Deserialize(stream, info);
    }

    /// <summary>Escapes one URL path segment (an object name, a record Id), which must not be blank.</summary>
    public static string EscapeSegment(string segment)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(segment);
        return Uri.EscapeDataString(segment);
    }
}
