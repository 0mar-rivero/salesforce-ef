using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;

namespace Salesforce.EntityFrameworkCore.WebApi.Sample;

/// <summary>
/// Salesforce's failures as HTTP problems: a concurrent change is a conflict, a rejected record (a validation rule, a
/// required field) the client's to fix, and a used-up API allocation a temporary outage. Anything else stays a 500.
/// </summary>
public sealed class SalesforceProblems(IProblemDetailsService problems, ILogger<SalesforceProblems> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        var (status, title) = exception switch
        {
            DbUpdateConcurrencyException => (StatusCodes.Status409Conflict, "The record was changed or deleted since it was read: read it again."),
            DbUpdateException { InnerException: SalesforceApiException { ErrorCode: "REQUEST_LIMIT_EXCEEDED" } }
                or SalesforceApiException { ErrorCode: "REQUEST_LIMIT_EXCEEDED" } => (StatusCodes.Status503ServiceUnavailable, "Salesforce's API allocation is used up."),
            DbUpdateException { InnerException: SalesforceApiException { StatusCode: System.Net.HttpStatusCode.BadRequest } } =>
                (StatusCodes.Status422UnprocessableEntity, "Salesforce rejected the record."),
            _ => (0, null)
        };
        if (title == null)
        {
            return false;
        }

        // The message says which record and why (e.g. the validation rule's text); the log keeps the details.
        logger.LogWarning(exception, "Salesforce request failed: {Title}", title);
        httpContext.Response.StatusCode = status;
        if (status == StatusCodes.Status503ServiceUnavailable)
        {
            httpContext.Response.Headers.RetryAfter = "3600";
        }

        return await problems.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            Exception = exception,
            ProblemDetails = { Status = status, Title = title, Detail = (exception.InnerException as SalesforceApiException)?.Errors.FirstOrDefault()?.Message }
        });
    }
}
