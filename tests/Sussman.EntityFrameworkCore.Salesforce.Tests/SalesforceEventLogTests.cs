using System.Text;
using Microsoft.EntityFrameworkCore;
using Sussman.EntityFrameworkCore.Salesforce.Testing;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>Event Monitoring log files, seeded in an in-memory org: listed by event type and date, and read as rows.</summary>
public class SalesforceEventLogTests
{
    private readonly InMemorySalesforceOrg _org = new();

    private LogContext CreateContext() => new(new DbContextOptionsBuilder<LogContext>().UseSalesforceInMemory(_org).Options);

    [Fact]
    public async Task Seeded_log_files_are_listed_latest_first_and_read()
    {
        var csv = "\"EVENT_TYPE\",\"USER_ID\",\"TIMESTAMP_DERIVED\"\n\"Login\",\"005A0000001abcd\",\"2026-12-13T08:30:15.123Z\"\n";
        var login = _org.Add("EventLogFile", new Dictionary<string, object?>
        {
            ["EventType"] = "Login", ["LogDate"] = "2026-12-13T00:00:00.000+0000", ["Interval"] = "Daily",
            ["LogFile"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(csv))
        });
        _org.Add("EventLogFile", new Dictionary<string, object?> { ["EventType"] = "Login", ["LogDate"] = "2026-12-01T00:00:00.000+0000", ["LogFile"] = "" });
        _org.Add("EventLogFile", new Dictionary<string, object?> { ["EventType"] = "Logout", ["LogDate"] = "2026-12-14T00:00:00Z", ["LogFile"] = "" });
        await using var context = CreateContext();
        var client = context.Database.GetSalesforceClient();

        Assert.Equal(["Logout", "Login", "Login"], (await client.GetEventLogFilesAsync()).Select(f => f.EventType));
        var logins = await client.GetEventLogFilesAsync("Login", from: new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero), interval: "Daily");

        var file = Assert.Single(logins);
        Assert.Equal(new SalesforceEventLogFile
        {
            Id = login,
            EventType = "Login",
            LogDate = new DateTimeOffset(2026, 12, 13, 0, 0, 0, TimeSpan.Zero),
            Interval = "Daily",
            LogFileLength = Encoding.UTF8.GetByteCount(csv),
            Sequence = 1
        }, file);
        var row = Assert.Single(await client.ReadEventLogFileAsync(file).ToListAsync());
        Assert.Equal(("Login", "005A0000001abcd"), (row.EventType, row.UserId));
        Assert.Empty(await client.GetEventLogFilesAsync(to: new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero)));
    }

    [Fact]
    public async Task A_seeded_log_file_that_is_not_base64_is_listed_with_no_length()
    {
        _org.Add("EventLogFile", new Dictionary<string, object?> { ["EventType"] = "Login", ["LogDate"] = "2026-12-13T00:00:00Z", ["LogFile"] = "not base64!" });
        _org.Add("EventLogFile", new Dictionary<string, object?> { ["EventType"] = "Logout", ["LogDate"] = "2026-12-12T00:00:00Z", ["LogFile"] = 42 });
        _org.Add("EventLogFile", new Dictionary<string, object?> { ["EventType"] = "Report", ["LogDate"] = "2026-12-11T00:00:00Z", ["LogFile"] = "AAEC" });
        await using var context = CreateContext();

        var files = await context.Database.GetSalesforceClient().GetEventLogFilesAsync();

        Assert.Equal([("Login", 0L), ("Logout", 0L), ("Report", 3L)], files.Select(f => (f.EventType, f.LogFileLength)));
    }

    private class LogContext(DbContextOptions options) : DbContext(options);
}
