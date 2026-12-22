using Sussman.Salesforce;

namespace Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;

/// <summary>Failures of a request of a save, which it reports as a <c>DbUpdateException</c> with the failure inside.</summary>
internal static class SalesforceRequestFailure
{
    /// <summary>A refusal, a timeout, a network failure or an answer that can't be read; not a cancellation or a wrong call.</summary>
    public static bool Is(Exception exception) => exception is SalesforceException or TimeoutException or HttpRequestException;

    /// <inheritdoc cref="SalesforceUnsent.MayHaveBeenApplied"/>
    public static bool MayHaveBeenApplied(Exception exception) => SalesforceUnsent.MayHaveBeenApplied(exception);

    /// <summary>What to do about a failed write whose outcome isn't known, or nothing.</summary>
    public static string OutcomeNote(Exception exception)
        => MayHaveBeenApplied(exception)
            ? " This request's changes may or may not have been saved: check the records in Salesforce before saving them again (a new record could be created twice)."
            : "";
}
