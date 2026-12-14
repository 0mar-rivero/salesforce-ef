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
/// <param name="Id">The log's Id, to read it (<see cref="SalesforceDebugLogExtensions.ReadDebugLogAsync"/>).</param>
/// <param name="UserId">Whose request it logged.</param>
/// <param name="Operation">What ran, e.g. <c>/services/data/v67.0/sobjects/Account</c> or <c>Api</c>.</param>
/// <param name="Request">The kind of request, e.g. <c>Api</c> or <c>Application</c>.</param>
/// <param name="Status">How it ended, e.g. <c>Success</c> or an error.</param>
/// <param name="StartTime">When it started.</param>
/// <param name="Duration">How long it ran.</param>
/// <param name="Length">The log's size, in bytes.</param>
public sealed record SalesforceDebugLog(
    string Id, string? UserId, string? Operation, string? Request, string? Status, DateTimeOffset StartTime, TimeSpan Duration, long Length);

/// <summary>
/// Apex debug logs: turned on for a user for a while (a trace flag), then listed, read and deleted, e.g. to see why a trigger
/// or a validation rule refuses a save.
/// </summary>
public static class SalesforceDebugLogExtensions
{
    /// <summary>The debug level the trace flags use (a <c>DebugLevel</c> created, or updated, as needed).</summary>
    public const string DebugLevelName = "Sussman_Debug";

    /// <summary>The longest Salesforce lets logging run.</summary>
    public static readonly TimeSpan MaxDuration = TimeSpan.FromHours(24);

    /// <summary>
    /// Turns debug logging on for <paramref name="userId"/> (the API user by default) for <paramref name="duration"/> (30 minutes
    /// by default, at most 24 hours), at <paramref name="levels"/>: its requests are logged until then. Updates the user's
    /// existing user trace flag if there's one (Salesforce takes one per user).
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
        levels ??= new SalesforceDebugLevels();

        var levelFields = new Dictionary<string, object?>
        {
            ["ApexCode"] = levels.ApexCode, ["ApexProfiling"] = levels.ApexProfiling, ["Callout"] = levels.Callout, ["Database"] = levels.Database,
            ["System"] = levels.System, ["Validation"] = levels.Validation, ["Visualforce"] = levels.Visualforce, ["Workflow"] = levels.Workflow
        };
        var existingLevel = (await tooling.QueryAsync($"SELECT Id FROM DebugLevel WHERE DeveloperName = '{DebugLevelName}'", cancellationToken).ConfigureAwait(false))
            .Select(r => Text(r, "Id")).FirstOrDefault(id => id != null);
        string debugLevelId;
        if (existingLevel != null)
        {
            await tooling.UpdateAsync("DebugLevel", existingLevel, levelFields, cancellationToken).ConfigureAwait(false);
            debugLevelId = existingLevel;
        }
        else
        {
            debugLevelId = await tooling.CreateAsync("DebugLevel",
                new Dictionary<string, object?>(levelFields) { ["DeveloperName"] = DebugLevelName, ["MasterLabel"] = DebugLevelName }, cancellationToken).ConfigureAwait(false);
        }

        // Salesforce's clock decides; a minute back covers a clock behind it.
        var start = DateTimeOffset.UtcNow.AddMinutes(-1);
        var expiration = DateTimeOffset.UtcNow + length;
        var flagFields = new Dictionary<string, object?>
        {
            ["DebugLevelId"] = debugLevelId,
            ["StartDate"] = Format(start),
            ["ExpirationDate"] = Format(expiration)
        };
        var existingFlag = (await tooling.QueryAsync($"SELECT Id FROM TraceFlag WHERE TracedEntityId = '{userId}' AND LogType = 'USER_DEBUG'", cancellationToken).ConfigureAwait(false))
            .Select(r => Text(r, "Id")).FirstOrDefault(id => id != null);
        string flagId;
        if (existingFlag != null)
        {
            await tooling.UpdateAsync("TraceFlag", existingFlag, flagFields, cancellationToken).ConfigureAwait(false);
            flagId = existingFlag;
        }
        else
        {
            flagId = await tooling.CreateAsync("TraceFlag",
                new Dictionary<string, object?>(flagFields) { ["TracedEntityId"] = userId, ["LogType"] = "USER_DEBUG" }, cancellationToken).ConfigureAwait(false);
        }

        return new SalesforceTraceFlag(flagId, userId, expiration);
    }

    /// <summary>Turns debug logging off for <paramref name="userId"/> (the API user by default): deletes its user trace flags.</summary>
    public static async Task StopDebugLogsAsync(this ISalesforceToolingClient tooling, string? userId = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tooling);
        userId ??= await tooling.GetUserIdAsync(cancellationToken).ConfigureAwait(false);
        CheckId(userId, nameof(userId));
        foreach (var flag in await tooling.QueryAsync($"SELECT Id FROM TraceFlag WHERE TracedEntityId = '{userId}' AND LogType = 'USER_DEBUG'", cancellationToken).ConfigureAwait(false))
        {
            if (Text(flag, "Id") is { } id)
            {
                await tooling.DeleteAsync("TraceFlag", id, cancellationToken).ConfigureAwait(false);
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
            .Select(r => new SalesforceDebugLog(
                Text(r, "Id")!,
                Text(r, "LogUserId"),
                Text(r, "Operation"),
                Text(r, "Request"),
                Text(r, "Status"),
                Text(r, "StartTime") is { } started ? Parse(started) : default,
                TimeSpan.FromMilliseconds(Number(r, "DurationMilliseconds")),
                (long)Number(r, "LogLength")))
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
