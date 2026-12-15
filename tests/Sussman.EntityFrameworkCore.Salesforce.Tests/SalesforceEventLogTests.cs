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
        Assert.Equal(new SalesforceEventLogFile(login, "Login", new DateTimeOffset(2026, 12, 13, 0, 0, 0, TimeSpan.Zero), "Daily", Encoding.UTF8.GetByteCount(csv), 1), file);
        var row = Assert.Single(await client.ReadEventLogFileAsync(file).ToListAsync());
        Assert.Equal(("Login", "005A0000001abcd"), (row.EventType, row.UserId));
        Assert.Empty(await client.GetEventLogFilesAsync(to: new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero)));
    }

    private class LogContext(DbContextOptions options) : DbContext(options);
}
