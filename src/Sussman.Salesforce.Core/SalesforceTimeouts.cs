using Polly.Timeout;
using Sussman.Salesforce.Authentication;

namespace Sussman.Salesforce;

/// <summary>
/// Turns the resilience pipeline's timeouts into <see cref="TimeoutException"/>s, outside the pipeline: inside it, its retries
/// look for Polly's exception.
/// </summary>
internal sealed class SalesforceTimeoutHandler : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (SalesforceTimeouts.Is(e, cancellationToken))
        {
            throw SalesforceTimeouts.Translate(request, e);
        }
    }

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            return base.Send(request, cancellationToken);
        }
        catch (Exception e) when (SalesforceTimeouts.Is(e, cancellationToken))
        {
            throw SalesforceTimeouts.Translate(request, e);
        }
    }
}

internal static class SalesforceTimeouts
{
    /// <summary>Polly's timeout, or an <see cref="HttpClient"/>'s own (of the request, or of connecting), when nobody canceled.</summary>
    public static bool Is(Exception exception, CancellationToken cancellationToken)
        => exception is TimeoutRejectedException
           || exception is OperationCanceledException { InnerException: TimeoutException } && !cancellationToken.IsCancellationRequested;

    /// <summary>A request's timeout. Names its operation and object, not its URL, which can hold a query's values.</summary>
    public static TimeoutException Translate(HttpRequestMessage request, Exception exception)
    {
        if (SalesforceUnsent.IsSigningIn(request))
        {
            return SignIn(exception);
        }

        var (operation, objectName) = SalesforceTelemetry.Describe(request.RequestUri);
        var options = request.Options;
        var setting = options.TryGetValue(SalesforceRequestOptions.NotReplayable, out var upload) && upload
            ? "UploadTimeout"
            : "AttemptTimeout and TotalTimeout";
        var hasEffects = request.Method != HttpMethod.Get && !options.TryGetValue(SalesforceRequestOptions.Queries, out _)
                         || options.TryGetValue(SalesforceRequestOptions.NoRetry, out var noRetry) && noRetry;
        return new TimeoutException(
            $"Salesforce didn't answer the request ({request.Method} {operation}{(objectName == null ? "" : " " + objectName)}) "
            + (exception is TimeoutRejectedException { Timeout: var timeout } ? $"within {timeout} (see Resilience: {setting})." : "in time.")
            + (hasEffects ? " It may still have been applied: check before sending it again." : ""),
            exception);
    }

    /// <summary>A sign-in's timeout.</summary>
    public static TimeoutException SignIn(Exception exception)
        => new("Salesforce didn't answer the sign-in request (/services/oauth2/token) in time.", exception);
}
