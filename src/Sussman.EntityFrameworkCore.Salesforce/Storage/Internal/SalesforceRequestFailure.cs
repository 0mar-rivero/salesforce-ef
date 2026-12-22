using Sussman.Salesforce;

namespace Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;

/// <summary>Failures of a request of a save, which it reports as a <c>DbUpdateException</c> with the failure inside.</summary>
internal static class SalesforceRequestFailure
{
    /// <summary>A refusal, a timeout, a network failure or an answer that can't be read; not a cancellation or a wrong call.</summary>
    public static bool Is(Exception exception) => exception is SalesforceException or TimeoutException or HttpRequestException;

    /// <summary>
    /// Whether the request may have been applied: no answer came, or not one that says. Not when Salesforce refused it, nor when
    /// it was never sent (no connection, or signing in for it failed).
    /// </summary>
    public static bool MayHaveBeenApplied(Exception exception) => exception switch
    {
        _ when SalesforceUnsent.Contains(exception) => false,
        // An error without Salesforce's reasons is a gateway's, which may have lost Salesforce's answer.
        SalesforceApiException api => api.Errors.Count == 0 && (int?)api.StatusCode is 408 or >= 500,
        HttpRequestException network => network.HttpRequestError
            is not (HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError),
        _ => true
    };

    /// <summary>What to do about a failed write whose outcome isn't known, or nothing.</summary>
    public static string OutcomeNote(Exception exception)
        => MayHaveBeenApplied(exception)
            ? " This request's changes may or may not have been saved: check the records in Salesforce before saving them again (a new record could be created twice)."
            : "";
}
