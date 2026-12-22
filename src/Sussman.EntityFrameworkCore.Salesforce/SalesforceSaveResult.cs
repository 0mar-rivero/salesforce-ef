using Microsoft.EntityFrameworkCore.ChangeTracking;
using Sussman.Salesforce;

namespace Sussman.EntityFrameworkCore.Salesforce;

/// <summary>
/// The outcome of <c>SaveChangesPartialAsync</c>: how many records were saved, and those Salesforce refused, still in
/// their state (Added, Modified, Deleted) to fix and save again, or detach.
/// </summary>
public sealed class SalesforceSaveResult
{
    internal SalesforceSaveResult(int saved, IReadOnlyList<SalesforceSaveFailure> failures)
    {
        Saved = saved;
        Failures = failures;
    }

    /// <summary>
    /// The key, in the <see cref="Exception.Data"/> of an exception a partial save throws (a failed request), of the
    /// records refused before it (an <c>IReadOnlyList&lt;SalesforceSaveFailure&gt;</c>).
    /// </summary>
    public const string FailuresDataKey = "Sussman.Salesforce.SaveFailures";

    /// <summary>The records saved (accepted: Unchanged, or detached for deletes).</summary>
    public int Saved { get; }

    /// <summary>The records Salesforce refused, and those that depended on one it refused (e.g. children of a new parent it refused).</summary>
    public IReadOnlyList<SalesforceSaveFailure> Failures { get; }

    /// <summary>Whether every record was saved.</summary>
    public bool Succeeded => Failures.Count == 0;

    public override string ToString()
        => Succeeded ? $"{Saved} saved." : $"{Saved} saved, {Failures.Count} failed:" + string.Concat(Failures.Select(f => Environment.NewLine + "  " + f));
}

/// <summary>A record a partial save didn't save, and why (Salesforce's errors, e.g. a validation rule's message).</summary>
public sealed class SalesforceSaveFailure
{
    internal SalesforceSaveFailure(EntityEntry entry, IReadOnlyList<SalesforceError> errors, bool isConcurrencyConflict)
    {
        Entry = entry;
        Errors = errors;
        IsConcurrencyConflict = isConcurrencyConflict;
    }

    /// <summary>The entity, still in its state: fix it and save again, or detach it.</summary>
    public EntityEntry Entry { get; }

    public IReadOnlyList<SalesforceError> Errors { get; }

    /// <summary>The record was changed (or deleted) in Salesforce after it was loaded: reload it before saving again.</summary>
    public bool IsConcurrencyConflict { get; }

    public string Message => string.Join("; ", Errors.Select(e => $"{e.ErrorCode}: {e.Message}"));

    public override string ToString() => $"{Entry.Metadata.DisplayName()} ({Entry.State}): {Message}";
}
