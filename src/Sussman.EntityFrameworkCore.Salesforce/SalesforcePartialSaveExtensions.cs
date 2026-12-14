using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Update;
using Sussman.EntityFrameworkCore.Salesforce;
using Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;
using Sussman.Salesforce;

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
    /// API jobs), so each record succeeds or fails on its own. Records that depend on a refused one aren't saved either,
    /// and are reported too: a new record whose new parent was refused, a parent whose delete would delete a refused
    /// record, the records a refused delete would have deleted. Deletes checked for concurrency are checked in a request
    /// of their own first. A failure of the request itself (signing in, the org's limits, the network) still throws,
    /// after what earlier requests saved: the refusals recorded until then are in the exception's
    /// <c>Data[<see cref="SalesforceSaveResult.FailuresDataKey"/>]</c>.
    /// </remarks>
    public static async Task<SalesforceSaveResult> SaveChangesPartialAsync(this DbContext context, CancellationToken cancellationToken = default)
    {
        ThrowIfNotSalesforce(context);
        List<(IUpdateEntry Entry, IReadOnlyList<SalesforceError> Errors, bool Conflict)> failures;
        using (SalesforcePartialSave.Begin(context, out failures))
        {
            try
            {
                // The provider accepts what was saved; EF Core mustn't accept the refused entries.
                var saved = await context.SaveChangesAsync(acceptAllChangesOnSuccess: false, cancellationToken).ConfigureAwait(false);
                return Result(saved, failures);
            }
            catch (Exception e) when (Attach(e, failures))
            {
                throw;
            }
        }
    }

    /// <inheritdoc cref="SaveChangesPartialAsync"/>
    public static SalesforceSaveResult SaveChangesPartial(this DbContext context)
    {
        ThrowIfNotSalesforce(context);
        List<(IUpdateEntry Entry, IReadOnlyList<SalesforceError> Errors, bool Conflict)> failures;
        using (SalesforcePartialSave.Begin(context, out failures))
        {
            try
            {
                var saved = context.SaveChanges(acceptAllChangesOnSuccess: false);
                return Result(saved, failures);
            }
            catch (Exception e) when (Attach(e, failures))
            {
                throw;
            }
        }
    }

    private static void ThrowIfNotSalesforce(DbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.GetService<IDatabase>() is not SalesforceDatabase)
        {
            throw new InvalidOperationException(
                $"SaveChangesPartialAsync saves through the Salesforce provider, but '{context.GetType().Name}' uses another one. "
                + "Use SaveChangesAsync, or configure the context with UseSalesforce(...).");
        }
    }

    // Never catches: records the refusals so far on the exception.
    private static bool Attach(Exception exception, List<(IUpdateEntry Entry, IReadOnlyList<SalesforceError> Errors, bool Conflict)> failures)
    {
        if (failures.Count > 0)
        {
            exception.Data[SalesforceSaveResult.FailuresDataKey] = Failures(failures);
        }

        return false;
    }

    private static SalesforceSaveResult Result(int saved, List<(IUpdateEntry Entry, IReadOnlyList<SalesforceError> Errors, bool Conflict)> failures)
        => new(saved, Failures(failures));

    private static List<SalesforceSaveFailure> Failures(List<(IUpdateEntry Entry, IReadOnlyList<SalesforceError> Errors, bool Conflict)> failures)
        => failures.Select(f => new SalesforceSaveFailure(f.Entry.ToEntityEntry(), f.Errors, f.Conflict)).ToList();
}
