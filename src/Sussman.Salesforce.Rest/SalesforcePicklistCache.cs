using System.Collections.Concurrent;

namespace Sussman.Salesforce.Rest;

/// <summary>
/// Picklist values read by <see cref="ISalesforceClient.GetPicklistValuesAsync(string, string?, TimeSpan, CancellationToken)"/>,
/// in this process's memory: one per connection (<c>AddRestClient()</c> registers it as a singleton of the connection's
/// services), by org and API version (the client's base address), user, object and record type. Entries are kept until
/// they are older than callers accept, or <see cref="Clear"/>.
/// </summary>
/// <remarks>
/// Concurrent reads of the same values share one request. A failed read isn't kept. The values are read-only, so they
/// can be shared between callers.
/// </remarks>
public sealed class SalesforcePicklistCache
{
    // Expired entries are swept on a miss once there are more than this many (they're also replaced when read).
    private const int SweepThreshold = 256;

    private readonly ConcurrentDictionary<Key, Entry> _entries = new();
    private readonly TimeProvider _time;

    /// <summary>A cache that tells entries' ages with <paramref name="timeProvider"/> (the system clock by default).</summary>
    public SalesforcePicklistCache(TimeProvider? timeProvider = null)
        => _time = timeProvider ?? TimeProvider.System;

    /// <summary>Forgets every entry: the next reads go to Salesforce (e.g. after an admin edited a picklist).</summary>
    public void Clear() => _entries.Clear();

    /// <summary>The number of entries, read or being read (for tests and diagnostics).</summary>
    internal int Count => _entries.Count;

    /// <summary>
    /// The values under <paramref name="key"/>: those read at most <paramref name="maxAge"/> ago, those being read, or
    /// read now with <paramref name="read"/> (shared by concurrent callers, so it isn't canceled by one of them).
    /// </summary>
    internal async Task<IReadOnlyDictionary<string, SalesforcePicklistField>> GetOrReadAsync(
        Key key, TimeSpan maxAge, Func<Task<IReadOnlyDictionary<string, SalesforcePicklistField>>> read, CancellationToken cancellationToken)
    {
        while (true)
        {
            var now = _time.GetUtcNow();
            if (_entries.TryGetValue(key, out var existing))
            {
                if (!existing.Values.Task.IsCompleted || (existing.Values.Task.IsCompletedSuccessfully && now - existing.ReadAt < maxAge))
                {
                    return await existing.Values.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }

                var replacement = new Entry(now, maxAge);
                if (_entries.TryUpdate(key, replacement, existing))
                {
                    return await ReadAsync(key, replacement, read).WaitAsync(cancellationToken).ConfigureAwait(false);
                }

                continue;
            }

            var entry = new Entry(now, maxAge);
            if (_entries.TryAdd(key, entry))
            {
                if (_entries.Count > SweepThreshold)
                {
                    Sweep(now);
                }

                return await ReadAsync(key, entry, read).WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<IReadOnlyDictionary<string, SalesforcePicklistField>> ReadAsync(
        Key key, Entry entry, Func<Task<IReadOnlyDictionary<string, SalesforcePicklistField>>> read)
    {
        try
        {
            var values = await read().ConfigureAwait(false);
            entry.Values.TrySetResult(values);
        }
        catch (Exception exception)
        {
            // Not kept: the next read asks Salesforce again.
            _entries.TryRemove(new KeyValuePair<Key, Entry>(key, entry));
            entry.Values.TrySetException(exception);
        }

        return await entry.Values.Task.ConfigureAwait(false);
    }

    private void Sweep(DateTimeOffset now)
    {
        foreach (var (key, entry) in _entries)
        {
            if (entry.Values.Task.IsCompleted && now - entry.ReadAt >= entry.Lifetime)
            {
                _entries.TryRemove(new KeyValuePair<Key, Entry>(key, entry));
            }
        }
    }

    /// <summary>
    /// What picklist values depend on: the org and API version (<paramref name="Endpoint"/>, the client's base address),
    /// the user they're read as, the object (case-insensitively) and the record type.
    /// </summary>
    internal readonly record struct Key(string Endpoint, string User, string ObjectName, string RecordTypeId)
    {
        public bool Equals(Key other)
            => string.Equals(Endpoint, other.Endpoint, StringComparison.OrdinalIgnoreCase)
               && string.Equals(User, other.User, StringComparison.Ordinal)
               && string.Equals(ObjectName, other.ObjectName, StringComparison.OrdinalIgnoreCase)
               && string.Equals(RecordTypeId, other.RecordTypeId, StringComparison.Ordinal);

        public override int GetHashCode()
            => HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(Endpoint),
                User,
                StringComparer.OrdinalIgnoreCase.GetHashCode(ObjectName),
                RecordTypeId);
    }

    private sealed class Entry(DateTimeOffset readAt, TimeSpan lifetime)
    {
        public DateTimeOffset ReadAt { get; } = readAt;

        /// <summary>How long the caller that read it keeps values: past it, the entry is swept.</summary>
        public TimeSpan Lifetime { get; } = lifetime;

        public TaskCompletionSource<IReadOnlyDictionary<string, SalesforcePicklistField>> Values { get; }
            = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
