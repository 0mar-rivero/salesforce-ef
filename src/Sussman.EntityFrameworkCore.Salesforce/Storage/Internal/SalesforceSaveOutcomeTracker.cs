using System.Runtime.CompilerServices;

namespace Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;

/// <summary>
/// Remembers entries whose save may or may not have been applied (a Bulk API job that timed out or was canceled keeps
/// running), so a later SaveChanges doesn't send them again (and insert duplicates). Keyed by EF Core's tracking entry,
/// held weakly: detaching or clearing the change tracker starts new entries.
/// </summary>
public class SalesforceSaveOutcomeTracker
{
    private readonly ConditionalWeakTable<object, string> _unknown = [];

    public void MarkUnknown(object entry, string jobs) => _unknown.AddOrUpdate(entry, jobs);

    public bool IsUnknown(object entry, out string jobs) => _unknown.TryGetValue(entry, out jobs!);

    public void Clear(object entry) => _unknown.Remove(entry);
}
