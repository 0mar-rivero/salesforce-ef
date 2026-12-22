using System.Text.Json;
using NSubstitute;
using Sussman.Salesforce.Tooling;

namespace Sussman.Salesforce.Tests;

/// <summary>Debug logs: a debug level and a user trace flag set up (or updated), logs listed, read and deleted.</summary>
public class DebugLogTests
{
    private const string UserId = "005000000000001AAA";
    private readonly ISalesforceToolingClient _tooling = Substitute.For<ISalesforceToolingClient>();

    private static IReadOnlyList<JsonElement> Rows(string json) => JsonDocument.Parse(json).RootElement.EnumerateArray().Select(e => e.Clone()).ToList();

    public DebugLogTests() => _tooling.GetUserIdAsync(Arg.Any<CancellationToken>()).Returns(UserId);

    [Fact]
    public async Task Logging_is_turned_on_with_a_debug_level_of_its_levels_and_our_trace_flag()
    {
        _tooling.QueryAsync(Arg.Is<string>(q => q.Contains("FROM DebugLevel")), Arg.Any<CancellationToken>()).Returns(Rows("[]"));
        _tooling.QueryAsync(Arg.Is<string>(q => q.Contains("FROM TraceFlag")), Arg.Any<CancellationToken>())
            .Returns(Rows("""[{"Id":"7tf000000000001AAA","ExpirationDate":"2026-12-15T10:00:00.000+0000","DebugLevel":{"DeveloperName":"Sussman_Debug_0123456789"}}]"""));
        _tooling.CreateAsync("DebugLevel", Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<CancellationToken>()).Returns("7dl000000000001AAA");

        var flag = await _tooling.StartDebugLogsAsync(duration: TimeSpan.FromHours(24), levels: new SalesforceDebugLevels { ApexCode = "FINEST" });

        // A debug level named by its levels; our existing flag moved onto it, for 24 hours (its span within them).
        Assert.Equal(("7tf000000000001AAA", UserId), (flag.Id, flag.UserId));
        await _tooling.Received().CreateAsync("DebugLevel",
            Arg.Is<IReadOnlyDictionary<string, object?>>(o => Has(o, "ApexCode", "FINEST") && ((string)o["DeveloperName"]!).StartsWith(SalesforceDebugLogExtensions.DebugLevelPrefix)),
            Arg.Any<CancellationToken>());
        await _tooling.Received().UpdateAsync("TraceFlag", "7tf000000000001AAA", Arg.Is<IReadOnlyDictionary<string, object?>>(o => Has(o, "DebugLevelId", "7dl000000000001AAA") && SpansAtMost24Hours(o)), Arg.Any<CancellationToken>());
        await _tooling.DidNotReceive().CreateAsync("TraceFlag", Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<CancellationToken>());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _tooling.StartDebugLogsAsync(duration: TimeSpan.FromHours(25)));
    }

    [Fact]
    public async Task Another_s_trace_flag_is_left_alone()
    {
        _tooling.QueryAsync(Arg.Is<string>(q => q.Contains("FROM DebugLevel")), Arg.Any<CancellationToken>()).Returns(Rows("""[{"Id":"7dl000000000001AAA"}]"""));
        _tooling.QueryAsync(Arg.Is<string>(q => q.Contains("FROM TraceFlag")), Arg.Any<CancellationToken>())
            .Returns(Rows("""[{"Id":"7tf000000000009AAA","ExpirationDate":"2026-12-15T10:00:00.000+0000","DebugLevel":{"DeveloperName":"AdminFinest"}}]"""));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => _tooling.StartDebugLogsAsync());
        await _tooling.StopDebugLogsAsync();

        Assert.Contains("'AdminFinest'", exception.Message);
        await _tooling.DidNotReceive().UpdateAsync("TraceFlag", Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<CancellationToken>());
        await _tooling.Received().QueryAsync(Arg.Is<string>(q => q.Contains("FROM TraceFlag") && q.Contains("DebugLevel.DeveloperName LIKE 'Sussman_Debug_%'")), Arg.Any<CancellationToken>());
    }

    private static bool SpansAtMost24Hours(object record)
        => record is Dictionary<string, object?> fields
           && DateTimeOffset.Parse((string)fields["ExpirationDate"]!) - DateTimeOffset.Parse((string)fields["StartDate"]!) <= TimeSpan.FromHours(24);

    [Fact]
    public async Task Logs_are_listed_read_and_deleted()
    {
        _tooling.QueryAsync(Arg.Is<string>(q => q.Contains("FROM ApexLog")), Arg.Any<CancellationToken>()).Returns(Rows("""
            [{"Id":"07L000000000001AAA","LogUserId":"005000000000001AAA","Operation":"/services/data/v67.0/tooling/executeAnonymous/","Request":"Api","Status":"Success",
              "StartTime":"2026-12-14T21:00:00.000+0000","DurationMilliseconds":120,"LogLength":2048}]
            """));
        _tooling.SendDataAsync(HttpMethod.Get, "tooling/sobjects/ApexLog/07L000000000001AAA/Body", null, Arg.Any<CancellationToken>())
            .Returns(JsonDocument.Parse("\"10:00:00.0 (1)|USER_DEBUG|[1]|DEBUG|marker\"").RootElement);

        var logs = await _tooling.GetDebugLogsAsync(UserId, since: new DateTimeOffset(2026, 12, 14, 20, 0, 0, TimeSpan.Zero), limit: 5);
        var body = await _tooling.ReadDebugLogAsync(logs[0].Id);
        await _tooling.DeleteDebugLogsAsync([logs[0].Id]);

        Assert.Equal((TimeSpan.FromMilliseconds(120), 2048L, "Success"), (logs[0].Duration, logs[0].Length, logs[0].Status));
        Assert.Contains("|USER_DEBUG|", body);
        await _tooling.Received().QueryAsync(
            "SELECT Id, LogUserId, Operation, Request, Status, StartTime, DurationMilliseconds, LogLength FROM ApexLog WHERE LogUserId = '005000000000001AAA' AND StartTime >= 2026-12-14T20:00:00Z ORDER BY StartTime DESC LIMIT 5",
            Arg.Any<CancellationToken>());
        await _tooling.Received().DeleteAsync("ApexLog", "07L000000000001AAA", Arg.Any<CancellationToken>());
        await Assert.ThrowsAsync<ArgumentException>(() => _tooling.ReadDebugLogAsync("07L' OR"));
    }

    private static bool Has(object record, string key, string value)
        => record is Dictionary<string, object?> fields && fields.TryGetValue(key, out var sent) && (string?)sent == value;
}
