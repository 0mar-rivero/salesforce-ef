using System.Runtime.CompilerServices;

namespace Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;

/// <summary>
/// Remembers which added entries should be upserted (matched on their external Id) rather than inserted.
/// Keyed by EF Core's tracking entry (the <c>IUpdateEntry</c> SaveChanges receives), held weakly.
/// </summary>
public class SalesforceUpsertTracker
{
    private readonly ConditionalWeakTable<object, object> _upserts = [];

    public void Mark(object entity) => _upserts.AddOrUpdate(entity, entity);

    public bool IsMarked(object entity) => _upserts.TryGetValue(entity, out _);

    public void Unmark(object entity) => _upserts.Remove(entity);
}
