using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Sussman.Salesforce.Configuration;

namespace Sussman.Salesforce;

/// <summary>
/// The org's daily API request usage, as last reported by Salesforce in the <c>Sforce-Limit-Info</c> response header.
/// Registered as a singleton by <c>AddSalesforceClient</c>.
/// </summary>
public sealed class SalesforceApiLimits
{
    private readonly Lock _lock = new();

    public int? Used { get; private set; }
    public int? Max { get; private set; }
    public DateTimeOffset? UpdatedAt { get; private set; }

    /// <summary>Fraction of the daily limit used, or <c>null</c> before the first response.</summary>
    public double? UsageRatio => Used is { } used && Max is > 0 and { } max ? (double)used / max : null;

    internal void Update(int used, int max, DateTimeOffset now)
    {
        lock (_lock)
        {
            Used = used;
            Max = max;
            UpdatedAt = now;
        }
    }

    private DateTimeOffset? _lastRecheck;
    private bool _refusing;
    private static readonly AsyncLocal<bool> Continuing = new();

    /// <summary>Whether a recheck of usage is due: one per <paramref name="interval"/> since the last reading or recheck.</summary>
    internal bool TryClaimRecheck(DateTimeOffset now, TimeSpan interval)
    {
        lock (_lock)
        {
            var last = _lastRecheck is { } recheck && recheck > UpdatedAt ? recheck : UpdatedAt;
            if (last is { } since && now - since < interval)
            {
                return false;
            }

            _lastRecheck = now;
            return true;
        }
    }

    /// <summary>Records whether the budget refuses requests; true when that changed.</summary>
    internal bool SetRefusing(bool refusing)
    {
        lock (_lock)
        {
            var changed = _refusing != refusing;
            _refusing = refusing;
            return changed;
        }
    }

    /// <summary>
    /// Within the scope, requests continue work the API budget already let start (e.g. reading back what a save wrote), so
    /// they aren't refused.
    /// </summary>
    internal static IDisposable ContinueOperation()
    {
        var previous = Continuing.Value;
        Continuing.Value = true;
        return new Restore(previous);
    }

    internal static bool IsContinuingOperation => Continuing.Value;

    private sealed class Restore(bool previous) : IDisposable
    {
        public void Dispose() => Continuing.Value = previous;
    }
}

/// <summary>
/// Reads <c>Sforce-Limit-Info: api-usage=used/max</c> from responses into <see cref="SalesforceApiLimits"/> and
/// warns when usage crosses the configured threshold.
/// </summary>
internal sealed partial class SalesforceLimitInfoHandler(
    SalesforceApiLimits limits,
    IOptions<SalesforceConfig> options,
    ILogger<SalesforceLimitInfoHandler>? logger = null)
    : DelegatingHandler
{
    private readonly ILogger _logger = logger ?? NullLogger<SalesforceLimitInfoHandler>.Instance;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await CheckBudgetAsync(request, sync: false, cancellationToken).ConfigureAwait(false);
        return Track(await base.SendAsync(request, cancellationToken).ConfigureAwait(false));
    }

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        CheckBudgetAsync(request, sync: true, cancellationToken).GetAwaiter().GetResult();
        return Track(base.Send(request, cancellationToken));
    }

    /// <summary>
    /// <see cref="SalesforceResilienceConfig.ApiUsageLimit"/>: past it, requests that start work fail without being sent.
    /// Once per <see cref="SalesforceResilienceConfig.ApiUsageRecheckInterval"/>, usage is read again from the limits
    /// resource (which doesn't count against it) before refusing.
    /// </summary>
    private async ValueTask CheckBudgetAsync(HttpRequestMessage request, bool sync, CancellationToken cancellationToken)
    {
        var resilience = options.Value.Resilience;
        if (resilience.ApiUsageLimit is not { } limit || IsContinuation(request))
        {
            return;
        }

        if (limits.UsageRatio is not { } ratio || ratio < limit)
        {
            Resumed(limit);
            return;
        }

        if (limits.TryClaimRecheck(DateTimeOffset.UtcNow, resilience.ApiUsageRecheckInterval))
        {
            await RecheckAsync(request, sync, cancellationToken).ConfigureAwait(false);
            if (limits.UsageRatio is not { } current || current < limit)
            {
                Resumed(limit);
                return;
            }

            ratio = current;
        }

        if (limits.SetRefusing(true))
        {
            LogBudgetReached(_logger, limits.Used ?? 0, limits.Max ?? 0, limit);
        }

        throw new SalesforceApiException(
            // Not an HTTP failure: nothing was sent.
            statusCode: null,
            [
                new SalesforceError(SalesforceErrorCodes.ApiBudgetExceeded,
                    $"The org's daily API usage ({limits.Used} of {limits.Max} requests, {ratio:P0}) is at the limit this app allows itself "
                    + $"(Resilience:ApiUsageLimit = {limit:P0}), so the request wasn't sent. Usage is read again every "
                    + $"{resilience.ApiUsageRecheckInterval.TotalMinutes:0.#} minutes, and requests go on once it's below the limit; raise or remove the limit to go on now.")
            ]);
    }

    private void Resumed(double limit)
    {
        if (limits.SetRefusing(false))
        {
            LogBudgetResumed(_logger, limits.Used ?? 0, limits.Max ?? 0, limit);
        }
    }

    /// <summary>Reads usage from the limits resource (<c>DailyApiRequests</c>), which isn't counted against it.</summary>
    private async ValueTask RecheckAsync(HttpRequestMessage request, bool sync, CancellationToken cancellationToken)
    {
        if (request.RequestUri is not { IsAbsoluteUri: true } uri)
        {
            return;
        }

        try
        {
            using var check = new HttpRequestMessage(HttpMethod.Get, new Uri(uri, $"/services/data/v{options.Value.ApiVersion}/limits"));
            check.Options.Set(SalesforceResponseBodyHandler.Streamed, false);
            using var response = sync ? base.Send(check, cancellationToken) : await base.SendAsync(check, cancellationToken).ConfigureAwait(false);
            Track(response);
            if (!response.IsSuccessStatusCode)
            {
                return;
            }

            await using var body = sync
                ? response.Content.ReadAsStream(cancellationToken)
                : await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var json = sync
                ? System.Text.Json.JsonDocument.Parse(body)
                : await System.Text.Json.JsonDocument.ParseAsync(body, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (json.RootElement.TryGetProperty("DailyApiRequests", out var daily)
                && daily.TryGetProperty("Max", out var max) && max.TryGetInt32(out var maxValue)
                && daily.TryGetProperty("Remaining", out var remaining) && remaining.TryGetInt32(out var remainingValue))
            {
                limits.Update(maxValue - remainingValue, maxValue, DateTimeOffset.UtcNow);
            }
        }
        catch (Exception e) when (e is HttpRequestException or System.Text.Json.JsonException or TimeoutException
                                      // Signing in for the check: refused, or answered with something else.
                                      or SalesforceException
                                      || (e is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            // No new reading: the last one stands until the next recheck.
        }
    }

    /// <summary>
    /// Requests that go on with work already started, which are never refused: the limits resource itself, a query's next
    /// page, a Bulk API job's upload, polls and results, and requests within <see cref="SalesforceApiLimits.ContinueOperation"/>.
    /// </summary>
    private static bool IsContinuation(HttpRequestMessage request)
        => SalesforceApiLimits.IsContinuingOperation
           || (request.RequestUri is { } uri && Continuation().IsMatch(uri.IsAbsoluteUri ? uri.AbsolutePath : uri.OriginalString));

    [GeneratedRegex(@"^/?(services/data/v\d+\.\d+/)?(limits(/|$)|(query|queryAll)/[^/?]+|jobs/(ingest|query)/[^/?]+)", RegexOptions.IgnoreCase)]
    private static partial Regex Continuation();

    private HttpResponseMessage Track(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues("Sforce-Limit-Info", out var values)
            && ApiUsage().Match(string.Join(",", values)) is { Success: true } match)
        {
            var used = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            var max = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            var previousRatio = limits.UsageRatio;

            limits.Update(used, max, DateTimeOffset.UtcNow);

            // Warn once when crossing the threshold, not on every request after it.
            var threshold = options.Value.Resilience.ApiUsageWarningThreshold;
            if (max > 0 && (double)used / max >= threshold && (previousRatio == null || previousRatio < threshold))
            {
                LogApiUsageHigh(_logger, used, max);
            }
        }

        return response;
    }

    [GeneratedRegex(@"api-usage=(\d+)/(\d+)")]
    private static partial Regex ApiUsage();

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Salesforce daily API usage is at {Used} of {Max} requests, past Resilience:ApiUsageLimit ({Limit:P0}): requests that start work aren't sent until it's below.")]
    private static partial void LogBudgetReached(ILogger logger, int used, int max, double limit);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Salesforce daily API usage is at {Used} of {Max} requests, below Resilience:ApiUsageLimit ({Limit:P0}): requests are sent again.")]
    private static partial void LogBudgetResumed(ILogger logger, int used, int max, double limit);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Salesforce daily API usage is at {Used} of {Max} requests. Requests will be rejected with REQUEST_LIMIT_EXCEEDED once the limit is reached.")]
    private static partial void LogApiUsageHigh(ILogger logger, int used, int max);
}

/// <summary>One of the org's limits from the <c>limits</c> resource.</summary>
public sealed record SalesforceOrgLimit(
    [property: System.Text.Json.Serialization.JsonPropertyName("Max")] long Max,
    [property: System.Text.Json.Serialization.JsonPropertyName("Remaining")] long Remaining)
{
    /// <summary>The fraction used, or <c>null</c> when the maximum is 0.</summary>
    public double? UsageRatio => Max > 0 ? (double)(Max - Remaining) / Max : null;
}
