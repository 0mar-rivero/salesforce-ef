using System.Net.Http;

namespace Sussman.Salesforce;

/// <summary>
/// A failure of Salesforce or of its answer: a request it refused (<see cref="SalesforceApiException"/>), a job that failed,
/// an empty or malformed response. The base of every exception the API clients define for such failures.
/// </summary>
/// <remarks>
/// Not of this type: a wrong call (<see cref="ArgumentException"/>, <see cref="InvalidOperationException"/>), a network
/// failure (<see cref="HttpRequestException"/>), a timeout (<see cref="TimeoutException"/>, for work that goes on in Salesforce
/// a <see cref="SalesforceOperationTimeoutException"/>) and a cancellation (<see cref="OperationCanceledException"/>).
/// </remarks>
public class SalesforceException : Exception
{
    private readonly bool _isTransient;

    /// <param name="message">What failed.</param>
    /// <param name="innerException">The cause, if another exception.</param>
    /// <param name="isTransient">See <see cref="IsTransient"/>.</param>
    public SalesforceException(string message, Exception? innerException = null, bool isTransient = false)
        : base(message, innerException)
        => _isTransient = isTransient;

    /// <summary>
    /// Whether the cause may pass on its own within seconds, so that the same request can succeed later (a busy server, a
    /// locked record). It doesn't say that repeating a write is safe: the failed one may have been applied.
    /// </summary>
    public virtual bool IsTransient => _isTransient;

    /// <summary><see cref="IsTransient"/> of a failure of any type, for exceptions that wrap one.</summary>
    internal static bool IsTransientCause(Exception? exception) => exception switch
    {
        SalesforceException salesforce => salesforce.IsTransient,
        // The work goes on in Salesforce: starting it again would do it twice.
        SalesforceOperationTimeoutException => false,
        TimeoutException or HttpRequestException => true,
        _ => false
    };
}

/// <summary>
/// Waiting for work that goes on in Salesforce (a bulk job, a report run, a deployment, a retrieve, an Apex test run) timed
/// out. Look it up by its <see cref="OperationId"/> rather than starting it again.
/// </summary>
public sealed class SalesforceOperationTimeoutException : TimeoutException
{
    public SalesforceOperationTimeoutException(string message, string operationId, Exception? innerException = null)
        : base(message, innerException)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        OperationId = operationId;
    }

    /// <summary>
    /// The Id of the work in Salesforce: of the bulk job, the report's instance, the deployment, the retrieve or the test run's
    /// job. Salesforce gives a dashboard's refresh none: it's the dashboard's.
    /// </summary>
    public string OperationId { get; }

    /// <summary>
    /// Runs a check of work that goes on in Salesforce: the request's own timeout then says which work, too.
    /// </summary>
    internal static async Task<T> CheckAsync<T>(string operation, string operationId, Func<Task<T>> check)
    {
        try
        {
            return await check().ConfigureAwait(false);
        }
        catch (TimeoutException e) when (e is not SalesforceOperationTimeoutException)
        {
            throw new SalesforceOperationTimeoutException($"Checking {operation} timed out; it goes on in Salesforce. {e.Message}", operationId, e);
        }
    }
}

/// <summary>Error codes this library gives (<see cref="SalesforceError.ErrorCode"/>), beside Salesforce's own.</summary>
public static class SalesforceErrorCodes
{
    /// <summary>
    /// The request wasn't sent: the org's daily API usage is at the limit the app allows itself (<c>Resilience.ApiUsageLimit</c>).
    /// </summary>
    public const string ApiBudgetExceeded = "API_BUDGET_EXCEEDED";
}
