using Sussman.Salesforce.Rest;
using Sussman.Salesforce;

namespace Sussman.EntityFrameworkCore.Salesforce.Diagnostics.Internal;

/// <summary>
/// Salesforce's errors for a field or object the request names that the org doesn't have (<c>INVALID_FIELD</c>,
/// <c>INVALID_TYPE</c>): usually a mapping mistake in the model, which the message then says how to find.
/// </summary>
internal static class SalesforceModelMismatch
{
    public const string Hint = "If the model maps a field or object the org doesn't have (a typo, a renamed or deleted field), fix its "
                               + "mapping (HasSalesforceFieldName, ToSalesforceObject, [SalesforceField]); "
                               + "context.Database.ValidateSalesforceModelAsync() lists every mismatch at once.";

    public static bool IsMismatch(IEnumerable<SalesforceError> errors)
        => errors.Any(e => e.ErrorCode is "INVALID_FIELD" or "INVALID_TYPE");

    /// <summary>A Salesforce failure with the hint (see below); any other exception as it is.</summary>
    public static Exception WithHint(Exception exception)
        => exception is SalesforceApiException api ? WithHint(api) : exception;

    /// <summary>The same failure (still a <see cref="SalesforceApiException"/>), with the hint at the end of its message.</summary>
    public static SalesforceApiException WithHint(SalesforceApiException exception)
        => IsMismatch(exception.Errors) && !exception.Message.EndsWith(Hint, StringComparison.Ordinal)
            ? new SalesforceApiException(exception.StatusCode, exception.Errors, exception.RawBody, Hint, exception)
            : exception;
}
