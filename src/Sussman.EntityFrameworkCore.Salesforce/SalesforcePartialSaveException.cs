using Microsoft.EntityFrameworkCore;

namespace Sussman.EntityFrameworkCore.Salesforce;

/// <summary>
/// A request of <c>SaveChangesPartialAsync</c> failed after Salesforce had refused some records: <see cref="Failures"/> are
/// those, and the inner exception is the <see cref="DbUpdateException"/> of the request (whose own inner exception is the
/// cause). What earlier requests saved stays saved.
/// </summary>
public sealed class SalesforcePartialSaveException : DbUpdateException
{
    /// <param name="message">What failed.</param>
    /// <param name="failures">The records refused before.</param>
    /// <param name="innerException">The failed request's exception; its <see cref="DbUpdateException.Entries"/> are this one's.</param>
    public SalesforcePartialSaveException(string message, IReadOnlyList<SalesforceSaveFailure> failures, DbUpdateException innerException)
        : base(message, innerException, (innerException ?? throw new ArgumentNullException(nameof(innerException))).Entries)
    {
        ArgumentNullException.ThrowIfNull(failures);
        Failures = failures;
    }

    internal static SalesforcePartialSaveException From(DbUpdateException exception, IReadOnlyList<SalesforceSaveFailure> failures)
        => new($"{exception.Message} Before that, Salesforce refused {failures.Count} record(s), which aren't saved either (see Failures).",
            failures, exception);

    /// <summary>The records refused before the request failed, still in their state to fix and save again.</summary>
    public IReadOnlyList<SalesforceSaveFailure> Failures { get; }
}
