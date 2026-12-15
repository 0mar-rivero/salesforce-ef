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
/// can be shared between callers. Expired entries are swept at most once a minute; past 10,000 entries, values are read
/// without being kept until some expire.
/// </remarks>
public sealed class SalesforcePicklistCache
{
    private readonly ConcurrentDictionary<Key, Entry> _entries = new();
    private readonly TimeProvider _time;
    private long _lastSweepTicks;

    /// <summary>A cache that tells entries' ages with <paramref name="timeProvider"/> (the system clock by default).</summary>
    public SalesforcePicklistCache(TimeProvider? timeProvider = null)
    {
        _time = timeProvider ?? TimeProvider.System;
        _lastSweepTicks = _time.GetUtcNow().UtcTicks;
    }

    /// <summary>
    /// The most entries kept (10,000). Past it, new values are read without being kept until expired entries are swept
    /// (each object and record type is an entry per user, so this bounds memory with many users).
    /// </summary>
    internal int MaxEntries { get; init; } = 10_000;

    /// <summary>Expired entries are swept on a miss once there are this many (256), at most once per <see cref="SweepInterval"/>.</summary>
    internal int SweepThreshold { get; init; } = 256;

    /// <summary>How often expired entries are swept at most (a minute).</summary>
    internal TimeSpan SweepInterval { get; init; } = TimeSpan.FromMinutes(1);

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
                    return await StartRead(key, replacement, read).WaitAsync(cancellationToken).ConfigureAwait(false);
                }

                continue;
            }

            if (_entries.Count >= SweepThreshold)
            {
                Sweep(now);
            }

            // Full of entries that haven't expired: read, without keeping the values.
            if (_entries.Count >= MaxEntries)
            {
                var uncached = read();
                Observe(uncached);
                return await uncached.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            var entry = new Entry(now, maxAge);
            if (_entries.TryAdd(key, entry))
            {
                return await StartRead(key, entry, read).WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Starts the shared read, which completes the entry (and never faults itself: its callers may be gone).</summary>
    private Task<IReadOnlyDictionary<string, SalesforcePicklistField>> StartRead(
        Key key, Entry entry, Func<Task<IReadOnlyDictionary<string, SalesforcePicklistField>>> read)
    {
        _ = ReadAsync();
        return entry.Values.Task;

        async Task ReadAsync()
        {
            try
            {
                entry.Values.TrySetResult(await read().ConfigureAwait(false));
            }
            catch (Exception exception)
            {
                // Not kept: the next read asks Salesforce again.
                _entries.TryRemove(new KeyValuePair<Key, Entry>(key, entry));
                entry.Values.TrySetException(exception);
                Observe(entry.Values.Task);
            }
        }
    }

    /// <summary>Observes a read's failure, so that it isn't an unobserved task exception if every caller gave up waiting.</summary>
    private static void Observe(Task task)
        => task.ContinueWith(
            static t => _ = t.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    /// <summary>Removes expired entries, at most once per <see cref="SweepInterval"/> (a sweep reads every entry).</summary>
    private void Sweep(DateTimeOffset now)
    {
        var last = Interlocked.Read(ref _lastSweepTicks);
        if (now.UtcTicks - last < SweepInterval.Ticks || Interlocked.CompareExchange(ref _lastSweepTicks, now.UtcTicks, last) != last)
        {
            return;
        }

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
