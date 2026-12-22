using System.Globalization;
using System.Text.Json;

namespace Sussman.Salesforce.Tooling;

/// <summary>What debug logs record, per category (Salesforce's log levels: <c>NONE</c>, <c>ERROR</c>, <c>WARN</c>, <c>INFO</c>, <c>DEBUG</c>, <c>FINE</c>, <c>FINER</c>, <c>FINEST</c>).</summary>
public sealed record SalesforceDebugLevels
{
    public string ApexCode { get; init; } = "DEBUG";
    public string ApexProfiling { get; init; } = "INFO";
    public string Callout { get; init; } = "INFO";
    public string Database { get; init; } = "INFO";
    public string System { get; init; } = "DEBUG";
    public string Validation { get; init; } = "INFO";
    public string Visualforce { get; init; } = "INFO";
    public string Workflow { get; init; } = "INFO";
}

/// <summary>Debug logging turned on for a user (a <c>TraceFlag</c>).</summary>
/// <param name="Id">The trace flag's Id.</param>
/// <param name="UserId">The user logged.</param>
/// <param name="ExpirationDate">When logging stops.</param>
public sealed record SalesforceTraceFlag(string Id, string UserId, DateTimeOffset ExpirationDate);

/// <summary>A debug log (an <c>ApexLog</c>): what one request or transaction recorded.</summary>
public sealed record SalesforceDebugLog
{
    /// <summary>The log's Id, to read it (<see cref="SalesforceDebugLogExtensions.ReadDebugLogAsync"/>).</summary>
    public required string Id { get; init; }

    /// <summary>Whose request it logged.</summary>
    public string? UserId { get; init; }

    /// <summary>What ran, e.g. <c>/services/data/v67.0/sobjects/Account</c> or <c>Api</c>.</summary>
    public string? Operation { get; init; }

    /// <summary>The kind of request, e.g. <c>Api</c> or <c>Application</c>.</summary>
    public string? Request { get; init; }

    /// <summary>How it ended, e.g. <c>Success</c> or an error.</summary>
    public string? Status { get; init; }

    /// <summary>When it started.</summary>
    public DateTimeOffset StartTime { get; init; }

    /// <summary>How long it ran.</summary>
    public TimeSpan Duration { get; init; }

    /// <summary>The log's size, in bytes.</summary>
    public long Length { get; init; }
}

/// <summary>
/// Apex debug logs: turned on for a user for a while (a trace flag), then listed, read and deleted, e.g. to see why a trigger
/// or a validation rule refuses a save.
/// </summary>
public static class SalesforceDebugLogExtensions
{
    /// <summary>
    /// The prefix of the debug levels the trace flags use: one per set of levels (<c>Sussman_Debug_</c> and a hash of them),
    /// created once and never changed, so flags with different levels don't change each other's.
    /// </summary>
    internal const string DebugLevelPrefix = "Sussman_Debug_";

    /// <summary>The longest Salesforce lets logging run.</summary>
    public static readonly TimeSpan MaxDuration = TimeSpan.FromHours(24);

    /// <summary>
    /// Turns debug logging on for <paramref name="userId"/> (the API user by default) for <paramref name="duration"/> (30 minutes
    /// by default, at most 24 hours), at <paramref name="levels"/>: its requests are logged until then. A flag this set up
    /// before is updated; one set up otherwise (in Setup, by an admin) isn't touched: then this fails, saying until when the
    /// user is logged already (read those logs with <see cref="GetDebugLogsAsync"/>).
    /// </summary>
    public static async Task<SalesforceTraceFlag> StartDebugLogsAsync(
        this ISalesforceToolingClient tooling, string? userId = null, TimeSpan? duration = null, SalesforceDebugLevels? levels = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tooling);
        var length = duration ?? TimeSpan.FromMinutes(30);
        if (length <= TimeSpan.Zero || length > MaxDuration)
        {
            throw new ArgumentOutOfRangeException(nameof(duration), length, $"Logging runs for up to {MaxDuration.TotalHours} hours.");
        }

        userId ??= await tooling.GetUserIdAsync(cancellationToken).ConfigureAwait(false);
        CheckId(userId, nameof(userId));
        var debugLevelId = await DebugLevelAsync(tooling, levels ?? new SalesforceDebugLevels(), cancellationToken).ConfigureAwait(false);

        // One clock reading: from a minute back (a clock behind Salesforce's), within the 24 hours a flag may span.
        var now = DateTimeOffset.UtcNow;
        var start = now - (length + TimeSpan.FromMinutes(1) <= MaxDuration ? TimeSpan.FromMinutes(1) : MaxDuration - length);
        var expiration = now + length;
        var fields = new Dictionary<string, object?> { ["DebugLevelId"] = debugLevelId, ["StartDate"] = Format(start), ["ExpirationDate"] = Format(expiration) };

        for (var attempt = 0; ; attempt++)
        {
            // Salesforce takes one user trace flag at a time (overlapping dates): ours is updated, another's left alone.
            var active = await ActiveFlagAsync(tooling, userId, cancellationToken).ConfigureAwait(false);
            if (active is { Ours: true })
            {
                await tooling.UpdateAsync("TraceFlag", active.Value.Id, fields, cancellationToken).ConfigureAwait(false);
                return new SalesforceTraceFlag(active.Value.Id, userId, expiration);
            }

            if (active is { } other)
            {
                throw new InvalidOperationException(
                    $"The user {userId} is logged already, by a trace flag set up otherwise (in Setup > Debug Logs), at debug level '{other.Level}' until {other.Expiration:u}. "
                    + "Read its logs with GetDebugLogsAsync, or remove it to log at other levels.");
            }

            try
            {
                var id = await tooling.CreateAsync("TraceFlag",
                    new Dictionary<string, object?>(fields) { ["TracedEntityId"] = userId, ["LogType"] = "USER_DEBUG" }, cancellationToken).ConfigureAwait(false);
                return new SalesforceTraceFlag(id, userId, expiration);
            }
            catch (SalesforceApiException e) when (e.ErrorCode == "FIELD_INTEGRITY_EXCEPTION" && attempt == 0)
            {
                // Another call created one meanwhile ("already being traced"): look again.
            }
        }
    }

    /// <summary>
    /// Turns debug logging off for <paramref name="userId"/> (the API user by default): deletes the user trace flags
    /// <see cref="StartDebugLogsAsync"/> set up (one set up otherwise is left).
    /// </summary>
    public static async Task StopDebugLogsAsync(this ISalesforceToolingClient tooling, string? userId = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tooling);
        userId ??= await tooling.GetUserIdAsync(cancellationToken).ConfigureAwait(false);
        CheckId(userId, nameof(userId));
        foreach (var flag in await tooling.QueryAsync(
                     $"SELECT Id FROM TraceFlag WHERE TracedEntityId = '{userId}' AND LogType = 'USER_DEBUG' AND DebugLevel.DeveloperName LIKE '{DebugLevelPrefix}%'",
                     cancellationToken).ConfigureAwait(false))
        {
            if (Text(flag, "Id") is { } id)
            {
                await tooling.DeleteAsync("TraceFlag", id, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The user's current (not expired) user trace flag, if any, and whether it's one this set up.</summary>
    private static async Task<(string Id, bool Ours, string? Level, DateTimeOffset Expiration)?> ActiveFlagAsync(
        ISalesforceToolingClient tooling, string userId, CancellationToken cancellationToken)
    {
        var flags = await tooling.QueryAsync(
            $"SELECT Id, ExpirationDate, DebugLevel.DeveloperName FROM TraceFlag WHERE TracedEntityId = '{userId}' AND LogType = 'USER_DEBUG' AND ExpirationDate > {Format(DateTimeOffset.UtcNow)}",
            cancellationToken).ConfigureAwait(false);
        foreach (var flag in flags)
        {
            if (Text(flag, "Id") is { } id)
            {
                var level = flag.TryGetProperty("DebugLevel", out var debugLevel) && debugLevel.ValueKind == JsonValueKind.Object ? Text(debugLevel, "DeveloperName") : null;
                return (id, level?.StartsWith(DebugLevelPrefix, StringComparison.Ordinal) == true, level,
                    Text(flag, "ExpirationDate") is { } expires ? Parse(expires) : default);
            }
        }

        return null;
    }

    /// <summary>The debug level of these levels: <see cref="DebugLevelPrefix"/> and their hash, created if it isn't there.</summary>
    private static async Task<string> DebugLevelAsync(ISalesforceToolingClient tooling, SalesforceDebugLevels levels, CancellationToken cancellationToken)
    {
        var fields = new Dictionary<string, object?>
        {
            ["ApexCode"] = levels.ApexCode, ["ApexProfiling"] = levels.ApexProfiling, ["Callout"] = levels.Callout, ["Database"] = levels.Database,
            ["System"] = levels.System, ["Validation"] = levels.Validation, ["Visualforce"] = levels.Visualforce, ["Workflow"] = levels.Workflow
        };
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(string.Join("|", fields.Select(f => $"{f.Key}={((string?)f.Value)?.ToUpperInvariant()}")))))[..10];
        var name = DebugLevelPrefix + hash;
        for (var attempt = 0; ; attempt++)
        {
            if ((await tooling.QueryAsync($"SELECT Id FROM DebugLevel WHERE DeveloperName = '{name}'", cancellationToken).ConfigureAwait(false))
                .Select(r => Text(r, "Id")).FirstOrDefault(id => id != null) is { } existing)
            {
                return existing;
            }

            try
            {
                return await tooling.CreateAsync("DebugLevel",
                    new Dictionary<string, object?>(fields) { ["DeveloperName"] = name, ["MasterLabel"] = name }, cancellationToken).ConfigureAwait(false);
            }
            catch (SalesforceApiException) when (attempt == 0)
            {
                // Created by another call meanwhile (a duplicate name): look again.
            }
        }
    }

    /// <summary>
    /// The org's debug logs, newest first: of <paramref name="userId"/> (or anyone's), since <paramref name="since"/>, up to
    /// <paramref name="limit"/>. Salesforce keeps them about a day, and a limited amount in all.
    /// </summary>
    public static async Task<IReadOnlyList<SalesforceDebugLog>> GetDebugLogsAsync(
        this ISalesforceToolingClient tooling, string? userId = null, DateTimeOffset? since = null, int limit = 20, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tooling);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 2000);
        var filters = new List<string>();
        if (userId != null)
        {
            CheckId(userId, nameof(userId));
            filters.Add($"LogUserId = '{userId}'");
        }

        if (since is { } from)
        {
            filters.Add($"StartTime >= {Format(from)}");
        }

        var soql = "SELECT Id, LogUserId, Operation, Request, Status, StartTime, DurationMilliseconds, LogLength FROM ApexLog"
                   + (filters.Count > 0 ? " WHERE " + string.Join(" AND ", filters) : "")
                   + $" ORDER BY StartTime DESC LIMIT {limit.ToString(CultureInfo.InvariantCulture)}";
        return (await tooling.QueryAsync(soql, cancellationToken).ConfigureAwait(false))
            .Where(r => Text(r, "Id") != null)
            .Select(r => new SalesforceDebugLog
            {
                Id = Text(r, "Id")!,
                UserId = Text(r, "LogUserId"),
                Operation = Text(r, "Operation"),
                Request = Text(r, "Request"),
                Status = Text(r, "Status"),
                StartTime = Text(r, "StartTime") is { } started ? Parse(started) : default,
                Duration = TimeSpan.FromMilliseconds(Number(r, "DurationMilliseconds")),
                Length = (long)Number(r, "LogLength")
            })
            .ToList();
    }

    /// <summary>A debug log's text (its <c>Body</c>).</summary>
    public static async Task<string> ReadDebugLogAsync(this ISalesforceToolingClient tooling, string logId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tooling);
        CheckId(logId, nameof(logId));
        var body = await tooling.SendDataAsync(HttpMethod.Get, $"tooling/sobjects/ApexLog/{logId}/Body", null, cancellationToken).ConfigureAwait(false);
        return body is { ValueKind: JsonValueKind.String } text ? text.GetString() ?? "" : body?.GetRawText() ?? "";
    }

    /// <summary>Deletes debug logs (e.g. once read: Salesforce keeps a limited amount in all).</summary>
    public static async Task DeleteDebugLogsAsync(this ISalesforceToolingClient tooling, IReadOnlyList<string> logIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tooling);
        ArgumentNullException.ThrowIfNull(logIds);
        foreach (var id in logIds)
        {
            CheckId(id, nameof(logIds));
        }

        foreach (var id in logIds)
        {
            await tooling.DeleteAsync("ApexLog", id, cancellationToken).ConfigureAwait(false);
        }
    }

    private static string Format(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static DateTimeOffset Parse(string value)
        => DateTimeOffset.Parse(value.Replace("+0000", "Z", StringComparison.Ordinal), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    private static double Number(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : 0;

    private static string? Text(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static void CheckId(string? id, string parameter)
    {
        if (id is not { Length: 15 or 18 } || !id.All(char.IsAsciiLetterOrDigit))
        {
            throw new ArgumentException($"'{id}' isn't a Salesforce Id (15 or 18 letters and digits).", parameter);
        }
    }
}
