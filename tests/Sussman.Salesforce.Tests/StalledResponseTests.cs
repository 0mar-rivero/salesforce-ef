using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Configuration;
using Sussman.Salesforce.Rest;

namespace Sussman.Salesforce.Tests;

/// <summary>Responses whose body stalls after the headers, over real connections (a server on localhost).</summary>
public sealed class StalledResponseTests : IDisposable
{
    private static readonly TimeSpan Short = TimeSpan.FromSeconds(1);
    private const string Query = "SELECT Id FROM Account";
    private const string EmptyResult = """{"totalSize":0,"done":true,"records":[]}""";

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentQueue<string> _requests = new();

    /// <summary>
    /// A response: its status, its body's parts, the time before each part after the first, and whether the rest never comes.
    /// </summary>
    private sealed record Answer(string[] Parts, bool Stalls = false, int DelayMs = 0, string Status = "200 OK", string Type = "application/json", bool Breaks = false);

    private Func<string, Answer> _respond = _ => new Answer([EmptyResult]);

    public StalledResponseTests()
    {
        _listener.Start();
        _ = AcceptAsync();
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        _stop.Dispose();
    }

    private string Url => $"https://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                _ = ServeAsync(await _listener.AcceptTcpClientAsync(_stop.Token));
            }
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }
    }

    // One request per connection.
    private async Task ServeAsync(TcpClient connection)
    {
        try
        {
            using var _ = connection;
            var stream = connection.GetStream();
            var received = new StringBuilder();
            var buffer = new byte[8192];
            int end;
            while ((end = received.ToString().IndexOf("\r\n\r\n", StringComparison.Ordinal)) < 0)
            {
                received.Append(Encoding.Latin1.GetString(buffer, 0, await stream.ReadAsync(buffer, _stop.Token)));
            }

            var headers = received.ToString(0, end).Split("\r\n");
            var length = headers.FirstOrDefault(h => h.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) is { } header ? int.Parse(header[15..]) : 0;
            while (received.Length < end + 4 + length)
            {
                received.Append(Encoding.Latin1.GetString(buffer, 0, await stream.ReadAsync(buffer, _stop.Token)));
            }

            Answer answer;
            if (headers[0].Contains("/services/oauth2/token"))
            {
                answer = new Answer(["{\"access_token\":\"t\",\"instance_url\":\"" + Url + "\"}"]);
            }
            else
            {
                _requests.Enqueue(headers[0]);
                answer = _respond(headers[0]);
            }

            var size = answer.Parts.Sum(p => p.Length) + (answer.Stalls || answer.Breaks ? 1000 : 0);
            await stream.WriteAsync(Encoding.Latin1.GetBytes(
                $"HTTP/1.1 {answer.Status}\r\nContent-Type: {answer.Type}\r\nContent-Length: {size}\r\nConnection: close\r\n\r\n"), _stop.Token);
            for (var i = 0; i < answer.Parts.Length; i++)
            {
                if (i > 0)
                {
                    await Task.Delay(answer.DelayMs, _stop.Token);
                }

                await stream.WriteAsync(Encoding.Latin1.GetBytes(answer.Parts[i]), _stop.Token);
            }

            if (answer.Stalls)
            {
                await Task.Delay(Timeout.Infinite, _stop.Token);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
    }

    private ServiceProvider BuildServices(TimeSpan? timeout = null, int retries = 0)
        => new ServiceCollection()
            .AddSalesforceClient(c =>
            {
                c.DomainUrl = Url;
                c.Authentication = new SalesforceAuthenticationConfig { ClientId = "id", ClientSecret = "secret" };
                c.Resilience.MaxRetryAttempts = retries;
                c.Resilience.RetryDelay = TimeSpan.FromMilliseconds(1);
                c.Resilience.AttemptTimeout = timeout ?? Short;
            }).AddBulkClient().Services
            .ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => new PlainHandler { InnerHandler = new SocketsHttpHandler() }))
            .BuildServiceProvider();

    /// <summary>Sends to the test's server without TLS: the configuration takes https URLs only.</summary>
    private sealed class PlainHandler : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => base.SendAsync(Plain(request), cancellationToken);

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
            => base.Send(Plain(request), cancellationToken);

        private static HttpRequestMessage Plain(HttpRequestMessage request)
        {
            request.RequestUri = new UriBuilder(request.RequestUri!) { Scheme = "http" }.Uri;
            return request;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_body_that_stalls_times_out_with_its_request_and_a_read_is_retried(bool async)
    {
        _respond = _ => new Answer(["""{"totalSize":"""], Stalls: true);
        await using var services = BuildServices(retries: 1);
        var client = services.GetRequiredService<ISalesforceClient>();

        await Assert.ThrowsAsync<TimeoutException>(async () =>
            _ = async ? await client.ExecuteSoqlAsync(Query) : ((ISalesforceSyncClient)client).ExecuteSoql(Query));
        Assert.Equal(2, _requests.Count);

        // Only the first attempt stalls.
        var stalled = false;
        _respond = _ => stalled ? new Answer([EmptyResult]) : new Answer(["{"], Stalls: stalled = true);
        Assert.Equal(0, (async ? await client.ExecuteSoqlAsync(Query) : ((ISalesforceSyncClient)client).ExecuteSoql(Query)).TotalSize);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_write_whose_answer_stalls_may_have_been_applied_and_isn_t_sent_again(bool async)
    {
        _respond = _ => new Answer(["["], Stalls: true);
        await using var services = BuildServices(retries: 2);
        var client = services.GetRequiredService<ISalesforceClient>();

        var exception = await Assert.ThrowsAsync<TimeoutException>(async () =>
            _ = async ? await client.DeleteRecordsAsync(["001A"]) : ((ISalesforceSyncClient)client).DeleteRecords(["001A"]));

        Assert.Contains("may still have been applied", exception.Message);
        Assert.Single(_requests);
    }

    [Fact]
    public async Task An_error_s_body_that_stalls_times_out_also_of_a_streamed_read()
    {
        _respond = _ => new Answer(["["], Stalls: true, Status: "400 Bad Request");
        await using var services = BuildServices();
        var client = services.GetRequiredService<ISalesforceClient>();

        await Assert.ThrowsAsync<TimeoutException>(() => client.ExecuteSoqlAsync(Query));
        await Assert.ThrowsAsync<TimeoutException>(() => client.OpenBlobAsync("ContentVersion", "068A", "VersionData"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_canceled_wait_for_a_body_is_a_cancellation(bool async)
    {
        _respond = _ => new Answer(["{"], Stalls: true);
        await using var services = BuildServices(TimeSpan.FromMinutes(1));
        var client = services.GetRequiredService<ISalesforceClient>();
        using var cancellation = new CancellationTokenSource(Short);

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            _ = async ? await client.ExecuteSoqlAsync(Query, cancellation.Token) : ((ISalesforceSyncClient)client).ExecuteSoql(Query, cancellation.Token));

        Assert.Equal(cancellation.Token, exception.CancellationToken);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_streamed_file_times_out_when_nothing_arrives(bool async)
    {
        _respond = _ => new Answer(["abc"], Stalls: true, Type: "application/octet-stream");
        await using var services = BuildServices();
        await using var stream = await services.GetRequiredService<ISalesforceClient>().OpenBlobAsync("ContentVersion", "068A", "VersionData");
        var buffer = new byte[3];
        await stream.ReadExactlyAsync(buffer);
        Assert.Equal("abc"u8.ToArray(), buffer);

        var exception = await Assert.ThrowsAsync<TimeoutException>(async () => _ = async ? await stream.ReadAsync(buffer) : stream.Read(buffer));

        Assert.Contains("AttemptTimeout", exception.Message);
    }

    [Fact]
    public async Task A_canceled_read_of_a_streamed_file_is_a_cancellation()
    {
        _respond = _ => new Answer([], Stalls: true, Type: "application/octet-stream");
        await using var services = BuildServices(TimeSpan.FromMinutes(1));
        await using var stream = await services.GetRequiredService<ISalesforceClient>().OpenBlobAsync("ContentVersion", "068A", "VersionData");
        using var cancellation = new CancellationTokenSource(Short);

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => _ = await stream.ReadAsync(new byte[3], cancellation.Token));

        Assert.Equal(cancellation.Token, exception.CancellationToken);
    }

    /// <summary>The connection closes before the content's end.</summary>
    [Fact]
    public async Task A_download_that_breaks_off_is_a_network_error_and_an_open_stream_an_IOException()
    {
        _respond = _ => new Answer(["a,b\n1,2\n"], Breaks: true, Type: "application/octet-stream");
        await using var services = BuildServices();
        var client = services.GetRequiredService<ISalesforceClient>();

        await Assert.ThrowsAsync<HttpRequestException>(() => client.DownloadBlobAsync("sobjects/Document/015A/Body"));
        Assert.Throws<HttpRequestException>(() => ((ISalesforceSyncClient)client).DownloadBlob("sobjects/Document/015A/Body"));
        await Assert.ThrowsAsync<HttpRequestException>(async () =>
        {
            await foreach (var _ in client.ReadEventLogFileAsync("0ATA"))
            {
            }
        });

        await using var stream = await client.OpenBlobAsync("ContentVersion", "068A", "VersionData");
        await Assert.ThrowsAnyAsync<IOException>(() => stream.CopyToAsync(Stream.Null));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_canceled_download_stops_during_its_content(bool async)
    {
        _respond = _ => new Answer(["abc"], Stalls: true, Type: "application/octet-stream");
        await using var services = BuildServices(TimeSpan.FromMinutes(1));
        var client = services.GetRequiredService<ISalesforceClient>();
        using var cancellation = new CancellationTokenSource(Short);

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => _ = async
            ? await client.DownloadBlobAsync("sobjects/Document/015A/Body", cancellation.Token)
            : ((ISalesforceSyncClient)client).DownloadBlob("sobjects/Document/015A/Body", cancellation.Token));

        Assert.Equal(cancellation.Token, exception.CancellationToken);
    }

    /// <summary>Data that arrives as the time runs out, on a connection closed by it: what follows isn't the content's end.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_read_after_the_time_ran_out_does_not_look_like_the_end(bool async)
    {
        await using var stream = new InactivityTimeoutStream(new LateStream(), Stream.Null, TimeSpan.FromMilliseconds(50));
        var buffer = new byte[10];
        async Task<int> ReadAsync() => async ? await stream.ReadAsync(buffer) : stream.Read(buffer);

        Assert.Equal(1, await ReadAsync());
        await Assert.ThrowsAsync<TimeoutException>(ReadAsync);
        await Assert.ThrowsAsync<TimeoutException>(ReadAsync);
    }

    /// <summary>Returns a byte long after the timeout, then nothing.</summary>
    private sealed class LateStream : MemoryStream
    {
        private bool _read;

        public override int Read(Span<byte> buffer)
        {
            if (_read)
            {
                return 0;
            }

            _read = true;
            Thread.Sleep(1000);
            return 1;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => new(Read(buffer.Span));
    }

    /// <summary>A download longer than the timeout, with data (or a slow consumer) in between.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_long_download_goes_on_while_data_arrives(bool async)
    {
        _respond = _ => new Answer([.. Enumerable.Repeat("0123456789", 8)], DelayMs: 500, Type: "application/octet-stream");
        await using var services = BuildServices(TimeSpan.FromSeconds(2));
        var client = services.GetRequiredService<ISalesforceClient>();

        var content = async ? await client.DownloadBlobAsync("sobjects/Document/015A/Body") : ((ISalesforceSyncClient)client).DownloadBlob("sobjects/Document/015A/Body");
        Assert.Equal(80, content.Length);

        await using var stream = await client.OpenBlobAsync("ContentVersion", "068A", "VersionData");
        await Task.Delay(TimeSpan.FromSeconds(3));
        using var copy = new MemoryStream();
        if (async)
        {
            await stream.CopyToAsync(copy);
        }
        else
        {
            stream.CopyTo(copy);
        }

        Assert.Equal(80, copy.Length);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 2)]
    [InlineData(int.MaxValue, 1)]
    [InlineData(int.MaxValue, 2)]
    public async Task Bulk_query_results_that_stall_are_read_again_then_time_out(int stalls, int parallel)
    {
        var reads = 0;
        _respond = r => r.StartsWith("POST") ? new Answer(["""{"id":"750Q"}"""])
            : r.Contains("resultPages") ? new Answer(["""{"resultPages":[{"resultUrl":"/services/data/v67.0/jobs/query/750Q/results?locator=a"}],"done":true}"""])
            : r.Contains("/results") ? new Answer(["\"Id\"\n\"001A\"\n"], Stalls: ++reads <= stalls, Type: "text/csv")
            : new Answer(["""{"id":"750Q","state":"JobComplete"}"""]);
        await using var services = BuildServices();
        var rows = new List<string?>();

        async Task ReadAsync()
        {
            await foreach (var row in services.GetRequiredService<ISalesforceBulkClient>().QueryAsync(Query, new SalesforceBulkQueryOptions { MaxParallelDownloads = parallel }))
            {
                rows.Add(row["Id"]);
            }
        }

        if (stalls == 1)
        {
            await ReadAsync();
            Assert.Equal(["001A"], rows);
            Assert.Equal(2, reads);
        }
        else
        {
            await Assert.ThrowsAsync<TimeoutException>(ReadAsync);
            Assert.Equal(SalesforceBulkClient.PageReadAttempts, reads);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(int.MaxValue)]
    public async Task Bulk_job_results_that_stall_are_read_again_and_then_unknown(int stalls)
    {
        var reads = 0;
        _respond = r => r.Contains("successfulResults") ? new Answer(["\"sf__Id\",\"sf__Created\",\"Name\"\n\"001A\",\"true\",\"a\"\n"], Stalls: ++reads <= stalls, Type: "text/csv")
            : r.Contains("failedResults") ? new Answer(["\"sf__Id\",\"sf__Error\",\"Name\"\n"], Type: "text/csv")
            : r.Contains("unprocessed") ? new Answer(["\"Name\"\n"], Type: "text/csv")
            : new Answer(["""{"id":"750A","state":"JobComplete"}"""]);
        await using var services = BuildServices();

        Task<SalesforceBulkResult> RunAsync() => services.GetRequiredService<ISalesforceBulkClient>().RunBulkJobAsync(
            new SalesforceBulkJob("Account", SalesforceBulkOperation.Insert), [new Dictionary<string, object?> { ["Name"] = "a" }]);

        if (stalls == 1)
        {
            Assert.Equal("001A", (await RunAsync()).Successful.Single().Id);
        }
        else
        {
            var failure = await Assert.ThrowsAsync<SalesforceBulkException>(RunAsync);
            Assert.IsType<TimeoutException>(failure.InnerException);
            Assert.True(failure.OutcomeUnknown);
            Assert.Empty(failure.PartialResult.Successful);
        }
    }
}
