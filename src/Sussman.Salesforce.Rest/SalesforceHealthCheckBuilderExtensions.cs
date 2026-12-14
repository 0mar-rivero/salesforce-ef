using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Sussman.Salesforce.Configuration;
using Sussman.Salesforce.Rest;
using System.Globalization;
using Sussman.Salesforce;

namespace Microsoft.Extensions.DependencyInjection;

public static class SalesforceHealthCheckBuilderExtensions
{
    /// <summary>
    /// Adds a check of the Salesforce org (registered with <c>AddSalesforceClient</c>): reachable, authenticating, and
    /// under the daily API usage threshold (degraded above it).
    /// </summary>
    public static IHealthChecksBuilder AddSalesforce(
        this IHealthChecksBuilder builder,
        string name = "salesforce",
        HealthStatus? failureStatus = null,
        IEnumerable<string>? tags = null,
        TimeSpan? timeout = null)
        => builder.AddSalesforce(null, name, failureStatus, tags, timeout);

    /// <summary>
    /// Adds a check of the Salesforce connection registered under <paramref name="connectionKey"/> (with
    /// <c>AddKeyedSalesforce</c>), or of the default connection when null; name each connection's check differently,
    /// e.g. <c>AddSalesforce("eu", name: "salesforce-eu")</c>.
    /// </summary>
    public static IHealthChecksBuilder AddSalesforce(
        this IHealthChecksBuilder builder,
        object? connectionKey,
        string name,
        HealthStatus? failureStatus = null,
        IEnumerable<string>? tags = null,
        TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        if (connectionKey != null)
        {
            var connection = builder.Services.FindKeyedSalesforce(connectionKey)
                             ?? throw new InvalidOperationException(
                                 $"No Salesforce connection is registered under the key '{connectionKey}': add it with services.AddKeyedSalesforce(\"{connectionKey}\", ...) first.");
            new SalesforceBuilder(connection.Services, builder.Services, connection).AddRestClient();

            return builder.Add(new HealthCheckRegistration(
                name,
                sp =>
                {
                    var services = sp.GetRequiredKeyedService<SalesforceKeyedConnectionHost>(connection.Key).Services;
                    return new SalesforceHealthCheck(
                        new SalesforceClient(services.GetRequiredService<IHttpClientFactory>().CreateClient(SalesforceBuilder.HttpClientName<ISalesforceClient>())),
                        services.GetRequiredService<IOptions<SalesforceConfig>>());
                },
                failureStatus,
                tags,
                timeout));
        }

        // The check reads the limits through the REST client's pipeline (registered once, whoever registers it).
        new SalesforceBuilder(builder.Services).AddRestClient();

        // Always as the configured (integration) user: the result mustn't depend on who calls the health endpoint.
        return builder.Add(new HealthCheckRegistration(
            name,
            sp => new SalesforceHealthCheck(
                new SalesforceClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient(SalesforceBuilder.HttpClientName<ISalesforceClient>())),
                sp.GetRequiredService<IOptions<SalesforceConfig>>()),
            failureStatus,
            tags,
            timeout));
    }
}
