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

    /// <summary>
    /// Salesforce refuses an <c>OFFSET</c> over 2,000 (<c>NUMBER_OUTSIDE_VALID_RANGE</c> "Maximum SOQL offset allowed for
    /// apiName Account is 2000", checked in an org): a <c>Skip</c> deep into a paged list.
    /// </summary>
    public const string OffsetHint = "SOQL's OFFSET (Skip) can't be over 2,000 rows: page by the ordering instead (keyset paging: order by "
                                     + "Id and filter by the previous page's last one, OrderBy(a => a.Id).Where(a => a.Id.CompareTo(lastId) > 0).Take(n); "
                                     + "ordered by Name then Id, filter by both, Where(a => a.Name.CompareTo(last.Name) > 0 || (a.Name == last.Name "
                                     + "&& a.Id.CompareTo(last.Id) > 0))), or narrow the query with a filter.";

    /// <summary>
    /// The user of some objects' <c>CreatedBy</c> (<c>CaseComment</c>, <c>CaseHistory</c>, checked in an org) is read as SOQL's
    /// <c>Name</c> object, though the org describes it as a User: it has only the fields every owner has.
    /// </summary>
    public const string NameHint = "Salesforce reads this relationship as its Name object, which has only a few of the parent's fields (Name, and for "
                                   + "users Email, Username, FirstName, LastName, Alias, IsActive, ProfileId): don't Include it. Project the fields needed "
                                   + "(Select(c => new { c.CommentBody, Author = c.CreatedBy.Name })), or read the users with another query by their Ids.";

    private static bool IsNameField(IEnumerable<SalesforceError> errors)
        => errors.Any(e => e.ErrorCode == "INVALID_FIELD" && e.Message?.Contains("on entity 'Name'", StringComparison.Ordinal) == true);

    public static bool IsMismatch(IEnumerable<SalesforceError> errors)
        => errors.Any(e => e.ErrorCode is "INVALID_FIELD" or "INVALID_TYPE");

    private static bool IsOffsetLimit(IEnumerable<SalesforceError> errors)
        => errors.Any(e => e.ErrorCode == "NUMBER_OUTSIDE_VALID_RANGE" && e.Message?.Contains("offset", StringComparison.OrdinalIgnoreCase) == true);

    /// <summary>A query's failure the provider can say more about: a mapping mistake, or an <c>OFFSET</c> over the limit.</summary>
    public static bool HasHint(IEnumerable<SalesforceError> errors) => IsMismatch(errors) || IsOffsetLimit(errors);

    /// <summary>A Salesforce failure with the hint (see below); any other exception as it is.</summary>
    public static Exception WithHint(Exception exception)
        => exception is SalesforceApiException api ? WithHint(api) : exception;

    /// <summary>The same failure (still a <see cref="SalesforceApiException"/>), with the hint at the end of its message.</summary>
    public static SalesforceApiException WithHint(SalesforceApiException exception)
        => (IsNameField(exception.Errors) ? NameHint : IsMismatch(exception.Errors) ? Hint : IsOffsetLimit(exception.Errors) ? OffsetHint : null) is { } hint
           && !exception.Message.EndsWith(hint, StringComparison.Ordinal)
            ? new SalesforceApiException(exception.StatusCode, exception.Errors, exception.RawBody, hint, exception)
            : exception;
}
