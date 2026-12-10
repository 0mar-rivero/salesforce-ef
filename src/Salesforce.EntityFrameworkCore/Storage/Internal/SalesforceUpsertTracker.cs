using System.Runtime.CompilerServices;

namespace Salesforce.EntityFrameworkCore.Storage.Internal;

/// <summary>
/// Remembers which added entities should be upserted (matched on their external Id) rather than inserted.
/// Scoped to a context; entities are held weakly.
/// </summary>
public class SalesforceUpsertTracker
{
    private readonly ConditionalWeakTable<object, object> _upserts = [];

    public void Mark(object entity) => _upserts.AddOrUpdate(entity, entity);

    public bool IsMarked(object entity) => _upserts.TryGetValue(entity, out _);

    public void Unmark(object entity) => _upserts.Remove(entity);
}
