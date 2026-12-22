using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Sussman.Salesforce;

namespace Sussman.EntityFrameworkCore.Salesforce.WebApi.Sample;

/// <summary>
/// Salesforce's failures as HTTP problems: a concurrent change is a conflict, a record Salesforce's rules reject (a
/// validation rule, a required field) the client's to fix, and a used-up API limit a temporary outage. Anything else,
/// such as a mapping mistake (INVALID_FIELD), stays a 500: it's the app's to fix, and its details aren't the client's.
/// </summary>
public sealed class SalesforceProblems(IProblemDetailsService problems, ILogger<SalesforceProblems> logger) : IExceptionHandler
{
    // Errors about the record's values, whose message is meant for whoever entered them.
    private static readonly HashSet<string> RecordErrors =
    [
        "FIELD_CUSTOM_VALIDATION_EXCEPTION", "REQUIRED_FIELD_MISSING", "STRING_TOO_LONG", "INVALID_EMAIL_ADDRESS",
        "INVALID_OR_NULL_FOR_RESTRICTED_PICKLIST", "DUPLICATES_DETECTED", "FIELD_INTEGRITY_EXCEPTION", "NUMBER_OUTSIDE_VALID_RANGE"
    ];

    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        var salesforce = exception as SalesforceApiException ?? exception.InnerException as SalesforceApiException;
        var error = salesforce?.Errors.FirstOrDefault();
        var (status, title, detail) = (exception, error?.ErrorCode) switch
        {
            (DbUpdateConcurrencyException, _) => (StatusCodes.Status409Conflict, "The record was changed or deleted since it was read: read it again.", null),
            (_, "REQUEST_LIMIT_EXCEEDED" or SalesforceErrorCodes.ApiBudgetExceeded) => (StatusCodes.Status503ServiceUnavailable, "Salesforce's API limit is reached: retry later.", null),
            (DbUpdateException, { } code) when RecordErrors.Contains(code) => (StatusCodes.Status422UnprocessableEntity, "Salesforce rejected the record.", error!.Message),
            _ => (0, null, (string?)null)
        };
        if (title == null)
        {
            return false;
        }

        logger.LogWarning(exception, "Salesforce request failed: {Title}", title);
        httpContext.Response.StatusCode = status;
        if (status == StatusCodes.Status503ServiceUnavailable)
        {
            // Long-running requests running at once clear in seconds; the 24 hours' allocation frees up over time.
            httpContext.Response.Headers.RetryAfter = error?.Message?.Contains("Concurrent", StringComparison.OrdinalIgnoreCase) == true ? "10" : "3600";
        }

        return await problems.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            Exception = exception,
            ProblemDetails = { Status = status, Title = title, Detail = detail }
        });
    }
}
