using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Sussman.Salesforce.Configuration;
using Sussman.Salesforce.Rest;

namespace Sussman.Salesforce.Tests;

/// <summary>Event Monitoring log files: listing EventLogFile records and reading a file's CSV rows as they download.</summary>
public class EventLogFileTests
{
    private readonly List<Uri> _requests = [];
    private Func<HttpRequestMessage, HttpResponseMessage> _respond = _ => new HttpResponseMessage(HttpStatusCode.OK);

    private ServiceProvider BuildServices()
        => new ServiceCollection()
            .AddSalesforceClient(c =>
            {
                c.DomainUrl = "https://acme.my.salesforce.com";
                c.Authentication = new SalesforceAuthenticationConfig { ClientId = "key", ClientSecret = "secret" };
            }).Services
            .ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => new StubHandler(request =>
            {
                if (request.RequestUri!.AbsolutePath == "/services/oauth2/token")
                {
                    return Json(HttpStatusCode.OK, """{"access_token":"t","instance_url":"https://acme.my.salesforce.com"}""");
                }

                _requests.Add(request.RequestUri);
                return _respond(request);
            })))
            .BuildServiceProvider();

    [Fact]
    public async Task Log_files_are_listed_by_event_type_and_date_range_across_pages()
    {
        _respond = request => request.RequestUri!.AbsolutePath.EndsWith("/query/01gNEXT-2000", StringComparison.Ordinal)
            ? Json(HttpStatusCode.OK, """
                {"totalSize":2,"done":true,"records":[
                  {"attributes":{"type":"EventLogFile"},"Id":"0ATB","EventType":"Login","LogDate":"2026-12-12T00:00:00.000+0000","Interval":"Daily","LogFileLength":512.0,"Sequence":1}]}
                """)
            : Json(HttpStatusCode.OK, """
                {"totalSize":2,"done":false,"nextRecordsUrl":"/services/data/v67.0/query/01gNEXT-2000","records":[
                  {"attributes":{"type":"EventLogFile"},"Id":"0ATA","EventType":"Login","LogDate":"2026-12-13T00:00:00.000+0000","Interval":"Daily","LogFileLength":2048.0,"Sequence":1}]}
                """);
        await using var services = BuildServices();

        var files = await services.GetRequiredService<ISalesforceClient>().GetEventLogFilesAsync(
            "Login", new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 14, 1, 0, 0, TimeSpan.FromHours(1)), "Daily");

        Assert.Equal(
            [
                new SalesforceEventLogFile
                {
                    Id = "0ATA",
                    EventType = "Login",
                    LogDate = new DateTimeOffset(2026, 12, 13, 0, 0, 0, TimeSpan.Zero),
                    Interval = "Daily",
                    LogFileLength = 2048,
                    Sequence = 1
                },
                new SalesforceEventLogFile
                {
                    Id = "0ATB",
                    EventType = "Login",
                    LogDate = new DateTimeOffset(2026, 12, 12, 0, 0, 0, TimeSpan.Zero),
                    Interval = "Daily",
                    LogFileLength = 512,
                    Sequence = 1
                }
            ],
            files);
        Assert.Equal(
            "SELECT Id, EventType, LogDate, Interval, LogFileLength, Sequence FROM EventLogFile WHERE EventType = 'Login' AND Interval = 'Daily' "
            + "AND LogDate >= 2026-12-10T00:00:00Z AND LogDate < 2026-12-14T00:00:00Z ORDER BY LogDate DESC, EventType, Sequence",
            Uri.UnescapeDataString(_requests[0].Query["?q=".Length..]));
        Assert.Equal(2, _requests.Count);
    }

    [Fact]
    public void Without_filters_every_log_file_is_listed()
        => Assert.Equal(
            "SELECT Id, EventType, LogDate, Interval, LogFileLength, Sequence FROM EventLogFile ORDER BY LogDate DESC, EventType, Sequence",
            SalesforceEventLogExtensions.EventLogFilesQuery(null, null, null, null));

    [Fact]
    public void Bounds_with_a_fraction_of_a_second_keep_to_the_range()
    {
        // LogDate is to the second: rounded up, ">= 00:00:00.5" excludes a log starting at 00:00:00, "< 10:00:00.5" includes one at 10:00:00.
        var query = SalesforceEventLogExtensions.EventLogFilesQuery(null,
            new DateTimeOffset(2026, 12, 1, 0, 0, 0, 500, TimeSpan.Zero), new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero).AddTicks(5_000_001), null);
        Assert.Contains("WHERE LogDate >= 2026-12-01T00:00:01Z AND LogDate < 2026-12-01T10:00:01Z ORDER BY", query);

        // Whole seconds are kept as they are.
        Assert.Contains("WHERE LogDate >= 2026-12-01T00:00:00Z AND LogDate < 2026-12-01T10:00:00Z ORDER BY", SalesforceEventLogExtensions.EventLogFilesQuery(null,
            new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 1, 11, 0, 0, TimeSpan.FromHours(1)), null));
    }

    [Fact]
    public void Reading_a_log_file_checks_its_arguments_when_called()
    {
        var client = new ServiceCollection().BuildServiceProvider().GetService<ISalesforceClient>();

        // Not enumerated: the checks don't wait for the first row.
        Assert.Throws<ArgumentNullException>(() => client!.ReadEventLogFileAsync("0ATA"));
        Assert.Throws<ArgumentNullException>(() => client!.ReadEventLogFileAsync(new SalesforceEventLogFile
        {
            Id = "0ATA",
            EventType = "Login",
            LogDate = default,
            Interval = "Daily",
            LogFileLength = 0,
            Sequence = 1
        }));
        using var services = BuildServices();
        var real = services.GetRequiredService<ISalesforceClient>();
        Assert.Throws<ArgumentException>(() => real.ReadEventLogFileAsync(" "));
        Assert.Throws<ArgumentNullException>(() => real.ReadEventLogFileAsync((SalesforceEventLogFile)null!));
        Assert.Empty(_requests);
    }

    [Fact]
    public async Task Names_that_are_not_names_and_reversed_ranges_are_refused()
    {
        await using var services = BuildServices();
        var client = services.GetRequiredService<ISalesforceClient>();

        await Assert.ThrowsAsync<ArgumentException>(() => client.GetEventLogFilesAsync("Login' OR EventType != '"));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetEventLogFilesAsync(interval: ""));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetEventLogFilesAsync(
            from: new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero), to: new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero)));
        Assert.Empty(_requests);
    }

    [Fact]
    public async Task An_org_without_event_log_files_gets_an_actionable_error()
    {
        _respond = _ => Json(HttpStatusCode.BadRequest, """
            [{"message":"\nSELECT Id FROM EventLogFile\n               ^\nERROR at Row:1:Column:16\nsObject type 'EventLogFile' is not supported.","errorCode":"INVALID_TYPE"}]
            """);
        await using var services = BuildServices();

        var exception = await Assert.ThrowsAsync<SalesforceApiException>(() => services.GetRequiredService<ISalesforceClient>().GetEventLogFilesAsync());

        Assert.Equal("INVALID_TYPE", exception.ErrorCode);
        Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
        Assert.Contains("View Event Log Files", exception.Message);
        Assert.Contains("Event Monitoring", exception.Message);
        Assert.IsType<SalesforceApiException>(exception.InnerException);
    }

    [Fact]
    public async Task A_log_file_is_read_as_rows_keyed_by_its_header()
    {
        const string csv = "\"EVENT_TYPE\",\"TIMESTAMP\",\"USER_ID\",\"URI\",\"BROWSER_TYPE\",\"TIMESTAMP_DERIVED\",\"USER_ID_DERIVED\"\r\n"
                           + "\"Login\",\"20261213083015.123\",\"005A0000001abcd\",\"/login, then home\",\"Mozilla/5.0 \"\"quoted\"\"\",\"2026-12-13T08:30:15.123Z\",\"005A0000001abcdEAA\"\r\n"
                           + "\"Login\",\"20261213090000.000\",\"005A0000001wxyz\",\"/multi\nline\r\nvalue\",\"\",\"2026-12-13T09:00:00.000Z\",\"\"\r\n";
        _respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(csv, Encoding.UTF8, "text/csv") };
        await using var services = BuildServices();

        var rows = await services.GetRequiredService<ISalesforceClient>().ReadEventLogFileAsync("0ATA").ToListAsync();

        Assert.Equal("/services/data/v67.0/sobjects/EventLogFile/0ATA/LogFile", _requests.Single().AbsolutePath);
        Assert.Equal(2, rows.Count);
        var first = rows[0];
        Assert.Equal(["EVENT_TYPE", "TIMESTAMP", "USER_ID", "URI", "BROWSER_TYPE", "TIMESTAMP_DERIVED", "USER_ID_DERIVED"], first.Keys);
        Assert.Equal("/login, then home", first["URI"]);
        Assert.Equal("Mozilla/5.0 \"quoted\"", first["BROWSER_TYPE"]);
        Assert.Equal("Login", first.EventType);
        Assert.Equal("005A0000001abcdEAA", first.UserId);
        Assert.Equal(new DateTimeOffset(2026, 12, 13, 8, 30, 15, 123, TimeSpan.Zero), first.Timestamp);
        Assert.Equal(7, first.Count);
        Assert.Equal(new KeyValuePair<string, string>("EVENT_TYPE", "Login"), first.First());

        var second = rows[1];
        Assert.Equal("/multi\nline\r\nvalue", second["URI"]);
        Assert.Equal("", second["BROWSER_TYPE"]);
        Assert.Equal("005A0000001wxyz", second.UserId); // no USER_ID_DERIVED value: USER_ID
        Assert.False(second.TryGetValue("CLIENT_IP", out _));
        Assert.Contains("no column 'CLIENT_IP'", Assert.Throws<KeyNotFoundException>(() => second["CLIENT_IP"]).Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\"EVENT_TYPE\",\"USER_ID\"")]
    [InlineData("\"EVENT_TYPE\",\"USER_ID\"\n")]
    [InlineData("\"EVENT_TYPE\",\"USER_ID\"\r\n\r\n")]
    public async Task Empty_and_header_only_files_have_no_rows(string csv)
    {
        Assert.Empty(await SalesforceEventLogExtensions.ReadRowsAsync(new StringReader(csv), CancellationToken.None).ToListAsync());
    }

    [Fact]
    public async Task Unquoted_LF_files_and_a_last_line_without_a_break_are_read()
    {
        var rows = await SalesforceEventLogExtensions.ReadRowsAsync(new StringReader("A,B\n1,2\n3,"), CancellationToken.None).ToListAsync();

        Assert.Equal([["1", "2"], ["3", ""]], rows.Select(r => r.Values.ToArray()));
        Assert.Null(rows[1].EventType); // no such column
    }

    [Fact]
    public async Task A_row_without_the_header_s_values_fails_clearly()
    {
        var exception = await Assert.ThrowsAsync<FormatException>(async () =>
            await SalesforceEventLogExtensions.ReadRowsAsync(new StringReader("A,B\n1,2\n3\n"), CancellationToken.None).ToListAsync());

        Assert.Contains("Event row 2 of the log file has 1 values, but its header has 2 columns", exception.Message);

        // Blank lines aren't events: they don't count.
        exception = await Assert.ThrowsAsync<FormatException>(async () =>
            await SalesforceEventLogExtensions.ReadRowsAsync(new StringReader("A,B\n\n1,2\n\n\n3\n"), CancellationToken.None).ToListAsync());
        Assert.Contains("Event row 2 of", exception.Message);
        await Assert.ThrowsAsync<FormatException>(async () =>
            await SalesforceEventLogExtensions.ReadRowsAsync(new StringReader("A,A\n1,2\n"), CancellationToken.None).ToListAsync());
    }

    [Fact]
    public async Task Rows_are_yielded_as_the_file_downloads()
    {
        var rest = new TaskCompletionSource();
        var body = new GatedStream(Encoding.UTF8.GetBytes("\"EVENT_TYPE\",\"USER_ID\"\n\"Login\",\"005A\"\n"), Encoding.UTF8.GetBytes("\"Logout\",\"005B\"\n"), rest.Task);
        _respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) };
        await using var services = BuildServices();

        await using var rows = services.GetRequiredService<ISalesforceClient>()
            .ReadEventLogFileAsync(new SalesforceEventLogFile
            {
                Id = "0ATA",
                EventType = "Login",
                LogDate = default,
                Interval = "Daily",
                LogFileLength = 0,
                Sequence = 1
            }).GetAsyncEnumerator();

        Assert.True(await rows.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("Login", rows.Current.EventType);
        Assert.False(rest.Task.IsCompleted); // the rest hasn't been sent yet
        rest.SetResult();
        Assert.True(await rows.MoveNextAsync());
        Assert.Equal("Logout", rows.Current.EventType);
        Assert.False(await rows.MoveNextAsync());
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    /// <summary>A response body whose second part is only sent once <c>gate</c> completes.</summary>
    private sealed class GatedStream(byte[] first, byte[] second, Task gate) : Stream
    {
        private int _part;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            switch (_part)
            {
                case 0:
                    _part++;
                    first.CopyTo(buffer);
                    return first.Length;
                case 1:
                    await gate.WaitAsync(cancellationToken);
                    _part++;
                    second.CopyTo(buffer);
                    return second.Length;
                default:
                    return 0;
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count).GetAwaiter().GetResult();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = respond(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}
