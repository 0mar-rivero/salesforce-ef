using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Sussman.EntityFrameworkCore.Salesforce;

/// <summary>
/// A request of <c>SaveChangesPartialAsync</c> failed after Salesforce had refused some records: <see cref="Failures"/> are
/// those, and the inner exception is the cause, as in the <see cref="DbUpdateException"/> of any save. What earlier requests saved stays saved.
/// </summary>
public sealed class SalesforcePartialSaveException : DbUpdateException
{
    /// <param name="message">What failed.</param>
    /// <param name="failures">The records refused before.</param>
    /// <param name="entries">The entities of the failed request (<see cref="DbUpdateException.Entries"/>).</param>
    /// <param name="innerException">The cause, e.g. a <see cref="TimeoutException"/>.</param>
    public SalesforcePartialSaveException(
        string message, IReadOnlyList<SalesforceSaveFailure> failures, IReadOnlyList<EntityEntry> entries, Exception? innerException = null)
        : base(message, innerException, entries)
    {
        ArgumentNullException.ThrowIfNull(failures);
        Failures = failures;
    }

    internal static SalesforcePartialSaveException From(DbUpdateException exception, IReadOnlyList<SalesforceSaveFailure> failures)
        => new($"{Sussman.Salesforce.SalesforceMessages.Sentence(exception.Message)} Before that, Salesforce refused {failures.Count} record(s), which aren't saved either (see Failures).",
            failures, exception.Entries,
            // The cause itself, where any save's DbUpdateException has it. Another type (an interceptor's) is kept.
            exception.GetType() == typeof(DbUpdateException) && exception.InnerException is { } cause ? cause : exception);

    /// <summary>The records refused before the request failed, still in their state to fix and save again.</summary>
    public IReadOnlyList<SalesforceSaveFailure> Failures { get; }
}
