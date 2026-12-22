using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Sussman.Salesforce.Configuration;

namespace Sussman.Salesforce.Rest;

/// <summary>
/// Checks that the org is reachable and the client can authenticate, by reading the org's limits (which doesn't count
/// against the API request limit). Degraded when daily API usage reaches <c>Resilience.ApiUsageWarningThreshold</c>.
/// </summary>
internal sealed class SalesforceHealthCheck(ISalesforceClient client, IOptions<SalesforceConfig> options) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        IReadOnlyDictionary<string, SalesforceOrgLimit> limits;
        try
        {
            limits = await client.GetLimitsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The message names the failure (e.g. invalid_client, a timeout), never credentials.
            return new HealthCheckResult(context.Registration.FailureStatus, $"Salesforce is unreachable or rejected the credentials: {e.Message}", e);
        }

        if (!limits.TryGetValue("DailyApiRequests", out var requests))
        {
            return HealthCheckResult.Healthy("Salesforce is reachable.");
        }

        var data = new Dictionary<string, object>
        {
            ["DailyApiRequests.Max"] = requests.Max,
            ["DailyApiRequests.Remaining"] = requests.Remaining
        };
        var threshold = options.Value.Resilience.ApiUsageWarningThreshold;
        return requests.UsageRatio is { } ratio && ratio >= threshold
            ? HealthCheckResult.Degraded(string.Create(CultureInfo.InvariantCulture,
                $"Salesforce daily API usage is at {requests.Max - requests.Remaining} of {requests.Max} requests ({ratio * 100:0}%)."), data: data)
            : HealthCheckResult.Healthy(string.Create(CultureInfo.InvariantCulture,
                $"Salesforce is reachable; {requests.Remaining} of {requests.Max} daily API requests remain."), data);
    }
}

