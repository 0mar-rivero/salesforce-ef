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

        request.Options.Set(SalesforceResponseBodyHandler.Streamed, completionOption == HttpCompletionOption.ResponseHeadersRead);

        HttpResponseMessage response;
        try
        {
            response = sync
                ? httpClient.Send(request, completionOption, cancellationToken)
                : await httpClient.SendAsync(request, completionOption, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (SalesforceTimeouts.Is(e, cancellationToken))
        {
            // Of a resilience handler the app added around the client's own (for every HttpClient, as Aspire's service defaults do).
            var timeout = SalesforceTimeouts.Translate(request, e);
            SalesforceUnsent.Note(request, timeout);
            throw timeout;
        }
        catch (Exception e) when (SalesforceUnsent.Note(request, e))
        {
            throw;
        }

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
        try
        {
            if (!sync)
            {
                return await response.Content.ReadFromJsonAsync(info, cancellationToken).ConfigureAwait(false);
            }

            using var stream = response.Content.ReadAsStream(cancellationToken);
            return JsonSerializer.Deserialize(stream, info);
        }
        catch (JsonException e)
        {
            throw Malformed(response, e);
        }
    }

    /// <summary>A JSON response body as it is.</summary>
    public static JsonElement ParseJson(HttpResponseMessage response, string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }
        catch (JsonException e)
        {
            throw Malformed(response, e);
        }
    }

    /// <summary>A successful response whose body isn't what the resource returns (e.g. a proxy's page).</summary>
    public static SalesforceException Malformed(HttpResponseMessage response, Exception cause)
    {
        var (operation, objectName) = SalesforceTelemetry.Describe(response.RequestMessage?.RequestUri is { IsAbsoluteUri: true } uri ? uri : null);
        return new SalesforceException(
            $"Salesforce's response ({operation}{(objectName == null ? "" : " " + objectName)}, status {(int)response.StatusCode}, "
            + $"{response.Content.Headers.ContentType?.MediaType ?? "no content type"}) couldn't be read: {cause.Message}", cause);
    }

    /// <summary>Escapes one URL path segment (an object name, a record Id), which must not be blank.</summary>
    public static string EscapeSegment(string segment)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(segment);
        return Uri.EscapeDataString(segment);
    }
}
