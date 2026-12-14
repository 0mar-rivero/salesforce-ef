using Sussman.EntityFrameworkCore.Salesforce;
using Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;

namespace Microsoft.EntityFrameworkCore;

public static class SalesforcePartialSaveExtensions
{
    /// <summary>
    /// Saves what Salesforce accepts and reports the rest, instead of saving all or nothing: records it refuses (a
    /// validation rule, a duplicate, a concurrency conflict) are in <see cref="SalesforceSaveResult.Failures"/> with
    /// Salesforce's errors, still Added, Modified or Deleted, and the others are saved, e.g. for imports and sync jobs:
    /// <c>var result = await context.SaveChangesPartialAsync(); foreach (var failure in result.Failures) ...</c>.
    /// </summary>
    /// <remarks>
    /// Requests are sent with <c>allOrNone: false</c> (Composite and sObject Collections; no Composite Graphs or Bulk
    /// API jobs), so each record succeeds or fails on its own. A new record whose new parent failed fails too, without
    /// being sent. Deletes checked for concurrency are checked in a request of their own first. A failure of the request
    /// itself (signing in, the network) still throws, after what earlier requests saved.
    /// </remarks>
    public static async Task<SalesforceSaveResult> SaveChangesPartialAsync(this DbContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        List<(Microsoft.EntityFrameworkCore.Update.IUpdateEntry Entry, IReadOnlyList<Sussman.Salesforce.SalesforceError> Errors, bool Conflict)> failures;
        int saved;
        using (SalesforcePartialSave.Begin(out failures))
        {
            // The provider accepts what was saved; EF Core mustn't accept the refused entries.
            saved = await context.SaveChangesAsync(acceptAllChangesOnSuccess: false, cancellationToken).ConfigureAwait(false);
        }

        return Result(saved, failures);
    }

    /// <inheritdoc cref="SaveChangesPartialAsync"/>
    public static SalesforceSaveResult SaveChangesPartial(this DbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        List<(Microsoft.EntityFrameworkCore.Update.IUpdateEntry Entry, IReadOnlyList<Sussman.Salesforce.SalesforceError> Errors, bool Conflict)> failures;
        int saved;
        using (SalesforcePartialSave.Begin(out failures))
        {
            saved = context.SaveChanges(acceptAllChangesOnSuccess: false);
        }

        return Result(saved, failures);
    }

    private static SalesforceSaveResult Result(
        int saved, List<(Microsoft.EntityFrameworkCore.Update.IUpdateEntry Entry, IReadOnlyList<Sussman.Salesforce.SalesforceError> Errors, bool Conflict)> failures)
        => new(saved, failures.Select(f => new SalesforceSaveFailure(f.Entry.ToEntityEntry(), f.Errors, f.Conflict)).ToList());
}
