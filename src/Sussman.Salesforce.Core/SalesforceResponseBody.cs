using System.Net;
using Microsoft.Extensions.Options;
using Sussman.Salesforce.Configuration;

namespace Sussman.Salesforce;

/// <summary>
/// Puts response bodies under the request's timeouts: <see cref="HttpClient"/> reads them after the pipeline, whose timeouts
/// end with the headers, so a body that stalled was waited for forever. Inside the resilience pipeline, so that
/// a read whose body breaks off or stalls is retried.
/// </summary>
/// <remarks>
/// Only for requests sent by <see cref="SalesforceHttp"/>, which says how the body is read; an app's own API client may stream
/// one without this handler knowing.
/// </remarks>
internal sealed class SalesforceResponseBodyHandler(IOptions<SalesforceConfig> options) : DelegatingHandler
{
    /// <summary>Whether the caller reads the body as it arrives (true), or gets it whole (false).</summary>
    public static readonly HttpRequestOptionsKey<bool> Streamed = new("Sussman.Salesforce.Streamed");

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!request.Options.TryGetValue(Streamed, out var streamed))
        {
            return response;
        }

        if (streamed && response.IsSuccessStatusCode)
        {
            return Watched(response);
        }

        try
        {
            await response.Content.LoadIntoBufferAsync(cancellationToken).ConfigureAwait(false);
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = base.Send(request, cancellationToken);
        if (!request.Options.TryGetValue(Streamed, out var streamed))
        {
            return response;
        }

        if (streamed && response.IsSuccessStatusCode)
        {
            return Watched(response);
        }

        try
        {
            // HttpContent has no synchronous LoadIntoBuffer. As HttpClient's own: a cancellation disposes the content, which
            // ends a read that's waiting.
            using var registration = cancellationToken.UnsafeRegister(static content => ((HttpContent)content!).Dispose(), response.Content);
            var buffer = new MemoryStream();
            using (var stream = response.Content.ReadAsStream(cancellationToken))
            {
                stream.CopyTo(buffer);
            }

            cancellationToken.ThrowIfCancellationRequested();
            buffer.Position = 0;
            var buffered = new StreamContent(buffer);
            CopyHeaders(response.Content, buffered);
            response.Content = buffered;
            return response;
        }
        catch (Exception e)
        {
            response.Dispose();
            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException("Reading the response was canceled.", e, cancellationToken);
            }

            if (e is IOException)
            {
                // As HttpClient reports a body that breaks off.
                throw BrokenOff((IOException)e);
            }

            throw;
        }
    }

    /// <summary>A body that broke off while the library read it, as <see cref="HttpClient"/> reports it.</summary>
    public static HttpRequestException BrokenOff(IOException exception)
        => new((exception as HttpIOException)?.HttpRequestError ?? HttpRequestError.Unknown, $"Salesforce's response broke off: {exception.Message}", exception);

    private HttpResponseMessage Watched(HttpResponseMessage response)
    {
        var content = new WatchedContent(response.Content, options.Value.Resilience.AttemptTimeout);
        CopyHeaders(response.Content, content);
        response.Content = content;
        return response;
    }

    private static void CopyHeaders(HttpContent from, HttpContent to)
    {
        foreach (var header in from.Headers.NonValidated)
        {
            to.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
    }

    /// <summary>A body read as it arrives: each read, not the whole, has the timeout.</summary>
    private sealed class WatchedContent(HttpContent inner, TimeSpan timeout) : HttpContent
    {
        protected override Stream CreateContentReadStream(CancellationToken cancellationToken)
            => new InactivityTimeoutStream(inner.ReadAsStream(cancellationToken), inner, timeout);

        protected override Task<Stream> CreateContentReadStreamAsync() => CreateContentReadStreamAsync(CancellationToken.None);

        protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
            => new InactivityTimeoutStream(await inner.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), inner, timeout);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            await using var body = await CreateContentReadStreamAsync(cancellationToken).ConfigureAwait(false);
            await body.CopyToAsync(stream, cancellationToken).ConfigureAwait(false);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = inner.Headers.ContentLength ?? 0;
            return inner.Headers.ContentLength != null;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}

/// <summary>
/// Fails a read with a <see cref="TimeoutException"/> when nothing arrives for a time. The time between reads doesn't
/// count: it's the consumer's.
/// </summary>
internal sealed class InactivityTimeoutStream(Stream inner, IDisposable connection, TimeSpan timeout) : Stream
{
    private readonly CancellationTokenSource _timer = new();
    private bool _canceled;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var timer = Start();
        await using var registration = cancellationToken.UnsafeRegister(static t => ((CancellationTokenSource)t!).Cancel(), timer).ConfigureAwait(false);
        try
        {
            return await inner.ReadAsync(buffer, timer.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (timer.IsCancellationRequested)
        {
            _canceled = cancellationToken.IsCancellationRequested;
            throw _canceled
                ? new OperationCanceledException("Reading the response was canceled.", e, cancellationToken)
                : TimedOut(e);
        }
        finally
        {
            timer.CancelAfter(Timeout.InfiniteTimeSpan);
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(Span<byte> buffer)
    {
        var timer = Start();
        // A synchronous read takes no token: disposing the response ends it.
        using var registration = timer.Token.UnsafeRegister(static c => ((IDisposable)c!).Dispose(), connection);
        try
        {
            var read = inner.Read(buffer);
            return read == 0 && buffer.Length > 0 && timer.IsCancellationRequested ? throw TimedOut(null) : read;
        }
        catch (Exception e) when (timer.IsCancellationRequested && e is not TimeoutException)
        {
            throw TimedOut(e);
        }
        finally
        {
            timer.CancelAfter(Timeout.InfiniteTimeSpan);
        }
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    private CancellationTokenSource Start()
    {
        // The timer fired, or a read was canceled, perhaps just as data arrived: the connection is closed, and the rest of the
        // body must not look like its end.
        if (!_timer.TryReset())
        {
            throw _canceled ? new IOException("The response can't be read further: an earlier read was canceled.") : TimedOut(null);
        }

        _timer.CancelAfter(timeout);
        return _timer;
    }

    private TimeoutException TimedOut(Exception? cause)
        => new($"Salesforce sent nothing more of its response for {timeout} (see Resilience: AttemptTimeout).", cause);

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
            _timer.Dispose();
        }

        base.Dispose(disposing);
    }
}
