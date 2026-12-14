using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Salesforce.Configuration;

namespace Salesforce;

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

    /// <summary>Whether this request may go through to re-read usage: one per <paramref name="interval"/> since the last reading.</summary>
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
}

/// <summary>
/// Reads <c>Sforce-Limit-Info: api-usage=used/max</c> from responses into <see cref="SalesforceApiLimits"/> and
/// warns when usage crosses the configured threshold.
/// </summary>
public sealed partial class SalesforceLimitInfoHandler(
    SalesforceApiLimits limits,
    IOptions<SalesforceConfig> options,
    ILogger<SalesforceLimitInfoHandler>? logger = null)
    : DelegatingHandler
{
    private readonly ILogger _logger = logger ?? NullLogger<SalesforceLimitInfoHandler>.Instance;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        CheckBudget(request);
        return Track(await base.SendAsync(request, cancellationToken).ConfigureAwait(false));
    }

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        CheckBudget(request);
        return Track(base.Send(request, cancellationToken));
    }

    /// <summary>
    /// <see cref="SalesforceResilienceConfig.ApiUsageLimit"/>: past it, requests fail without being sent, except one per
    /// <see cref="SalesforceResilienceConfig.ApiUsageRecheckInterval"/>, which reads the usage again.
    /// </summary>
    private void CheckBudget(HttpRequestMessage request)
    {
        var resilience = options.Value.Resilience;
        if (resilience.ApiUsageLimit is not { } limit || limits.UsageRatio is not { } ratio || ratio < limit)
        {
            return;
        }

        // The limits resource (what health checks read) is how usage is checked: never refused.
        if (request.RequestUri?.AbsolutePath.TrimEnd('/').EndsWith("/limits", StringComparison.OrdinalIgnoreCase) == true)
        {
            return;
        }

        if (limits.TryClaimRecheck(DateTimeOffset.UtcNow, resilience.ApiUsageRecheckInterval))
        {
            return;
        }

        throw new SalesforceApiException(
            System.Net.HttpStatusCode.TooManyRequests,
            [
                new SalesforceError("API_BUDGET_EXCEEDED",
                    $"The org's daily API usage ({limits.Used} of {limits.Max} requests, {ratio:P0}) is at the limit this app allows itself "
                    + $"(Resilience:ApiUsageLimit = {limit:P0}), so the request wasn't sent. Usage is read again every "
                    + $"{resilience.ApiUsageRecheckInterval.TotalMinutes:0.#} minutes, and requests go on once it's below the limit; raise or remove the limit to go on now.")
            ],
            null);
    }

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
