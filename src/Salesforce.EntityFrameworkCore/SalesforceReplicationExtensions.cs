using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Salesforce.Rest;

namespace Salesforce.EntityFrameworkCore;

/// <summary>
/// What changed in an object since a sync (see <see cref="SalesforceReplicationExtensions.GetChangesAsync"/>): the records
/// created or updated, loaded as entities, and those deleted.
/// </summary>
public sealed record SalesforceChanges<TEntity>(
    IReadOnlyList<TEntity> Updated,
    IReadOnlyList<SalesforceDeletedRecord> Deleted,
    DateTimeOffset LatestDateCovered)
    where TEntity : class;

public static class SalesforceReplicationExtensions
{
    /// <summary>
    /// The records created, updated or deleted since <paramref name="since"/> (until <paramref name="until"/>, now by
    /// default), through Salesforce's replication resources (<c>updated</c>, <c>deleted</c>): the changed records
    /// queried as entities (not tracked, so always as they are now, even in a context that tracks older copies), and
    /// the deleted ones' Ids and times. To keep a copy in
    /// sync, start the next call from <see cref="SalesforceChanges{TEntity}.LatestDateCovered"/>, which Salesforce may set
    /// earlier than now: changes after it come in the next call.
    /// </summary>
    /// <remarks>
    /// Salesforce goes back at most 30 days (deletions while in the Recycle Bin, about 15) and lists up to 600,000
    /// records per call. It counts whole minutes: the window's start and end are truncated to the minute (so by default,
    /// the window ends at the end of the current minute), and a record changed in the minute a sync resumes from is
    /// listed again: apply changes idempotently. A record type's set (a derived entity type) gets the updated records of
    /// its type; deletions are the object's (Salesforce doesn't say a deleted record's type). With an in-memory org whose
    /// clock is ahead of the real one, pass <paramref name="until"/>.
    /// </remarks>
    public static async Task<SalesforceChanges<TEntity>> GetChangesAsync<TEntity>(
        this DbSet<TEntity> set, DateTimeOffset since, DateTimeOffset? until = null, CancellationToken cancellationToken = default)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(set);
        var entityType = set.EntityType;
        var key = entityType.FindPrimaryKey()?.Properties is [var keyProperty] && keyProperty.ClrType == typeof(string)
            ? keyProperty
            : throw new InvalidOperationException($"'{entityType.DisplayName()}' has no Id key (a string), so its changes can't be read.");

        // Salesforce counts whole minutes (a window's end is truncated): by default, up to the end of this minute.
        var end = until ?? NextMinute(DateTimeOffset.UtcNow);
        if (end <= since)
        {
            throw new ArgumentException($"'{nameof(since)}' ({since:O}) must be before the window's end ({end:O}).", nameof(since));
        }

        var objectName = entityType.GetSalesforceObjectName();
        var client = set.GetService<ISalesforceClient>();
        var updated = await client.GetUpdatedAsync(objectName, since, end, cancellationToken).ConfigureAwait(false);
        var deleted = await client.GetDeletedAsync(objectName, since, end, cancellationToken).ConfigureAwait(false);

        var ids = updated.Ids;
        var entities = ids.Count == 0
            ? []
            // A long Id list is sent as several queries (the provider splits a long Contains).
            : await set.AsNoTracking().Where(e => ids.Contains(EF.Property<string>(e, key.Name))).ToListAsync(cancellationToken).ConfigureAwait(false);

        var latest = updated.LatestDateCovered < deleted.LatestDateCovered ? updated.LatestDateCovered : deleted.LatestDateCovered;
        return new SalesforceChanges<TEntity>(entities, deleted.Records, latest);
    }

    private static DateTimeOffset NextMinute(DateTimeOffset value)
        => new DateTimeOffset(value.UtcTicks - value.UtcTicks % TimeSpan.TicksPerMinute, TimeSpan.Zero).AddMinutes(1);
}
