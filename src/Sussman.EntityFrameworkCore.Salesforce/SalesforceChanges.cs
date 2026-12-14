using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce;

/// <summary>
/// What changed in an object since a sync (see <see cref="SalesforceReplicationExtensions.GetChangesAsync"/>): the records
/// created or updated, loaded as entities, and those deleted.
/// </summary>
public sealed record SalesforceChanges<TEntity>(
    IReadOnlyList<TEntity> Updated,
    IReadOnlyList<SalesforceDeletedRecord> Deleted,
    DateTimeOffset LatestDateCovered)
    where TEntity : class;

