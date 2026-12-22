using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Sussman.Salesforce.Rest;

/// <summary>
/// An Event Monitoring log file (an <c>EventLogFile</c> record): one event type's events of a day, or of an hour, as
/// <see cref="SalesforceEventLogExtensions.GetEventLogFilesAsync"/> lists them.
/// </summary>
public sealed record SalesforceEventLogFile
{
    /// <summary>The log file's Id (<c>0AT...</c>), whose rows <see cref="SalesforceEventLogExtensions.ReadEventLogFileAsync(ISalesforceClient, string, CancellationToken)"/> reads.</summary>
    public required string Id { get; init; }

    /// <summary>Its events' type, e.g. <c>Login</c>, <c>ApiTotalUsage</c>, <c>Report</c>.</summary>
    public required string EventType { get; init; }

    /// <summary>The start of the period it covers (midnight UTC for a daily log).</summary>
    public DateTimeOffset LogDate { get; init; }

    /// <summary><c>Daily</c> or <c>Hourly</c>.</summary>
    public required string Interval { get; init; }

    /// <summary>The CSV file's size, in bytes.</summary>
    public long LogFileLength { get; init; }

    /// <summary>For hourly logs, the file's place among the hour's files (a late event is in a later one); 1 for daily logs.</summary>
    public int Sequence { get; init; }
}

/// <summary>
/// An event of an Event Monitoring log file: its values by column, as the file's header names them (e.g.
/// <c>EVENT_TYPE</c>, <c>TIMESTAMP_DERIVED</c>, <c>USER_ID</c>; each event type has its own columns). Missing values are
/// empty strings, as in the file.
/// </summary>
public sealed class SalesforceEventLogRow : IReadOnlyDictionary<string, string>
{
    private readonly IReadOnlyDictionary<string, int> _columns;
    private readonly IReadOnlyList<string> _header;
    private readonly IReadOnlyList<string> _values;

    internal SalesforceEventLogRow(IReadOnlyDictionary<string, int> columns, IReadOnlyList<string> header, IReadOnlyList<string> values)
    {
        _columns = columns;
        _header = header;
        _values = values;
    }

    /// <summary>The event's type (<c>EVENT_TYPE</c>), e.g. <c>Login</c>.</summary>
    public string? EventType => Value("EVENT_TYPE");

    /// <summary>
    /// The Id of the user whose event it is: <c>USER_ID_DERIVED</c> (18 characters), or <c>USER_ID</c> (15) in a file
    /// that doesn't have it.
    /// </summary>
    public string? UserId => Value("USER_ID_DERIVED") ?? Value("USER_ID");

    /// <summary>When the event happened (<c>TIMESTAMP_DERIVED</c>, to the millisecond, UTC).</summary>
    public DateTimeOffset? Timestamp
        => Value("TIMESTAMP_DERIVED") is { } text
           && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var timestamp)
            ? timestamp
            : null;

    /// <summary>A column's value. Throws <see cref="KeyNotFoundException"/> for a column the file doesn't have.</summary>
    public string this[string key]
        => _columns.TryGetValue(key, out var index)
            ? _values[index]
            : throw new KeyNotFoundException($"The log file has no column '{key}'. Its columns are: {string.Join(", ", _header)}.");

    /// <summary>The file's columns, in order.</summary>
    public IEnumerable<string> Keys => _header;

    /// <summary>The row's values, in column order.</summary>
    public IEnumerable<string> Values => _values;

    /// <inheritdoc />
    public int Count => _values.Count;

    /// <inheritdoc />
    public bool ContainsKey(string key) => _columns.ContainsKey(key);

    /// <inheritdoc />
    public bool TryGetValue(string key, [MaybeNullWhen(false)] out string value)
    {
        if (_columns.TryGetValue(key, out var index))
        {
            value = _values[index];
            return true;
        }

        value = null;
        return false;
    }

    /// <inheritdoc />
    public IEnumerator<KeyValuePair<string, string>> GetEnumerator()
        => _header.Select((column, i) => new KeyValuePair<string, string>(column, _values[i])).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    // A blank value is no value, for the typed accessors.
    private string? Value(string column) => TryGetValue(column, out var value) && value.Length > 0 ? value : null;
}

/// <summary>
/// Event Monitoring's log files (the <c>EventLogFile</c> object): list them by event type and date, and read one's events
/// as they download. Most event types need the Event Monitoring add-on; every org gets a few (e.g. <c>Login</c>,
/// <c>Logout</c>, <c>ApiTotalUsage</c>) as daily logs, kept a day, and the user needs the View Event Log Files permission.
/// </summary>
public static class SalesforceEventLogExtensions
{
    /// <summary>
    /// The log files of <paramref name="eventType"/> (e.g. <c>Login</c>), or of every event type, whose period starts
    /// in [<paramref name="from"/>, <paramref name="to"/>) and of <paramref name="interval"/> (<c>Daily</c> or
    /// <c>Hourly</c>) if given: latest first. Salesforce writes a daily log for the previous day's events, a few hours
    /// after midnight UTC.
    /// </summary>
    /// <exception cref="SalesforceApiException">
    /// The org or the user has no access to event log files (<c>INVALID_TYPE</c>: the message says what to check).
    /// </exception>
    public static async Task<IReadOnlyList<SalesforceEventLogFile>> GetEventLogFilesAsync(
        this ISalesforceClient client,
        string? eventType = null,
        DateTimeOffset? from = null,
        DateTimeOffset? to = null,
        string? interval = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        CheckName(eventType, nameof(eventType));
        CheckName(interval, nameof(interval));
        if (from > to)
        {
            throw new ArgumentException($"The range starts ({from:O}) after it ends ({to:O}).", nameof(from));
        }

        var files = new List<SalesforceEventLogFile>();
        SalesforceQueryResult result;
        try
        {
            result = await client.ExecuteSoqlAsync(EventLogFilesQuery(eventType, from, to, interval), cancellationToken).ConfigureAwait(false);
        }
        catch (SalesforceApiException e) when (e.ErrorCode == "INVALID_TYPE")
        {
            throw new SalesforceApiException(e.StatusCode, e.Errors, e.RawBody, NoAccessHint, e);
        }

        while (true)
        {
            foreach (var record in result.Records)
            {
                if (String(record, "Id") is { } id && Date(record, "LogDate") is { } logDate)
                {
                    files.Add(new SalesforceEventLogFile
                    {
                        Id = id,
                        EventType = String(record, "EventType") ?? "",
                        LogDate = logDate,
                        Interval = String(record, "Interval") ?? "",
                        LogFileLength = Number(record, "LogFileLength"),
                        Sequence = (int)Number(record, "Sequence", 1)
                    });
                }
            }

            if (result.Done || result.NextRecordsUrl is not { } next)
            {
                return files;
            }

            result = await client.GetNextRecordsAsync(next, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Reads a log file's events (<c>sobjects/EventLogFile/{id}/LogFile</c>, a CSV file) as it downloads, so a large
    /// file is never held in memory whole: one row per event, by the header's columns.
    /// </summary>
    /// <exception cref="FormatException">A row doesn't have the header's number of values (e.g. the download was cut off).</exception>
    public static IAsyncEnumerable<SalesforceEventLogRow> ReadEventLogFileAsync(
        this ISalesforceClient client,
        string eventLogFileId,
        CancellationToken cancellationToken = default)
    {
        // Checked when called, not when the rows are first read.
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventLogFileId);
        return ReadEventLogFileCoreAsync(client, eventLogFileId, cancellationToken);
    }

    private static async IAsyncEnumerable<SalesforceEventLogRow> ReadEventLogFileCoreAsync(
        ISalesforceClient client, string eventLogFileId, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var stream = await client.OpenBlobAsync("EventLogFile", eventLogFileId, "LogFile", cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            using var reader = new StreamReader(stream);
            await using var rows = ReadRowsAsync(reader, cancellationToken).GetAsyncEnumerator(cancellationToken);
            while (true)
            {
                try
                {
                    if (!await rows.MoveNextAsync().ConfigureAwait(false))
                    {
                        break;
                    }
                }
                catch (IOException e)
                {
                    throw SalesforceResponseBodyHandler.BrokenOff(e);
                }

                yield return rows.Current;
            }
        }
    }

    /// <inheritdoc cref="ReadEventLogFileAsync(ISalesforceClient, string, CancellationToken)" />
    public static IAsyncEnumerable<SalesforceEventLogRow> ReadEventLogFileAsync(
        this ISalesforceClient client, SalesforceEventLogFile file, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(file);
        return client.ReadEventLogFileAsync(file.Id, cancellationToken);
    }

    /// <summary>The rows of a log file's CSV: the first line is the header, an empty file has no rows.</summary>
    internal static async IAsyncEnumerable<SalesforceEventLogRow> ReadRowsAsync(TextReader reader, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Dictionary<string, int>? columns = null;
        List<string>? header = null;
        var events = 0;
        await foreach (var values in SalesforceCsv.ReadAsync(reader, cancellationToken).ConfigureAwait(false))
        {
            if (columns == null)
            {
                header = values;
                columns = new Dictionary<string, int>(values.Count, StringComparer.Ordinal);
                foreach (var name in values)
                {
                    if (!columns.TryAdd(name, columns.Count))
                    {
                        throw new FormatException($"The log file's header has the column '{name}' twice.");
                    }
                }

                continue;
            }

            // A blank line (e.g. at the end) isn't an event.
            if (values is [""] && columns.Count > 1)
            {
                continue;
            }

            events++;
            if (values.Count != columns.Count)
            {
                throw new FormatException(
                    $"Event row {events} of the log file has {values.Count} values, but its header has {columns.Count} columns: the file is malformed or was cut off.");
            }

            yield return new SalesforceEventLogRow(columns, header!, values);
        }
    }

    /// <summary>The query <see cref="GetEventLogFilesAsync"/> runs.</summary>
    internal static string EventLogFilesQuery(string? eventType, DateTimeOffset? from, DateTimeOffset? to, string? interval)
    {
        var filters = new List<string>();
        if (eventType != null)
        {
            filters.Add($"EventType = '{eventType}'");
        }

        if (interval != null)
        {
            filters.Add($"Interval = '{interval}'");
        }

        if (from is { } start)
        {
            filters.Add($"LogDate >= {Soql(start)}");
        }

        if (to is { } end)
        {
            filters.Add($"LogDate < {Soql(end)}");
        }

        return "SELECT Id, EventType, LogDate, Interval, LogFileLength, Sequence FROM EventLogFile"
               + (filters.Count > 0 ? " WHERE " + string.Join(" AND ", filters) : "")
               + " ORDER BY LogDate DESC, EventType, Sequence";
    }

    private const string NoAccessHint =
        "Event log files need the View Event Log Files permission (or View All Data) for the API user, and an org whose "
        + "edition has them: most event types need the Event Monitoring add-on; every org gets a few (e.g. Login, Logout, "
        + "ApiTotalUsage) as daily logs.";

    // LogDate is to the second: a bound with a fraction is rounded up to the next second, which keeps the same logs in
    // [from, to) (written without its fraction, ">= 00:00:00.5" would include a log starting at 00:00:00).
    private static string Soql(DateTimeOffset date)
    {
        var utc = date.UtcDateTime;
        var fraction = utc.Ticks % TimeSpan.TicksPerSecond;
        if (fraction != 0)
        {
            utc = utc.AddTicks(TimeSpan.TicksPerSecond - fraction);
        }

        return utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    }

    // Names only: they're put into SOQL.
    private static void CheckName(string? name, string parameter)
    {
        if (name != null && (name.Length == 0 || !name.All(char.IsAsciiLetterOrDigit)))
        {
            throw new ArgumentException($"'{name}' isn't an event type or interval name (letters and digits, e.g. 'Login', 'Daily').", parameter);
        }
    }

    private static string? String(JsonElement record, string name)
        => record.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long Number(JsonElement record, string name, long missing = 0)
        => record.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? (long)value.GetDouble() : missing;

    private static DateTimeOffset? Date(JsonElement record, string name)
        => String(record, name) is { } text
           && DateTimeOffset.TryParse(text.Replace("+0000", "Z", StringComparison.Ordinal), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
            ? date
            : null;
}
