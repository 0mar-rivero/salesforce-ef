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
    /// Adds a check of the default Salesforce connection (registered with <c>AddSalesforceClient</c>): reachable,
    /// authenticating, and under the daily API usage threshold (degraded above it).
    /// </summary>
    /// <param name="name">The check's name (not a connection's key: see <see cref="AddKeyedSalesforce"/>).</param>
    public static IHealthChecksBuilder AddSalesforce(
        this IHealthChecksBuilder builder,
        string name = "salesforce",
        HealthStatus? failureStatus = null,
        IEnumerable<string>? tags = null,
        TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        // The check reads the limits through the REST client's pipeline (registered once, whoever registers it).
        new SalesforceBuilder(builder.Services).AddRestClient();

        // Always as the configured (integration) user: the result mustn't depend on who calls the health endpoint.
        return builder.Add(new HealthCheckRegistration(name, Check, failureStatus, tags, timeout));
    }

    /// <summary>
    /// Adds a check, as <see cref="AddSalesforce"/>, of the Salesforce connection registered under
    /// <paramref name="connectionKey"/> with <c>AddKeyedSalesforce</c>.
    /// </summary>
    /// <param name="connectionKey">The connection's key, e.g. <c>"eu"</c>.</param>
    /// <param name="name">The check's name: <c>salesforce-{connectionKey}</c> by default.</param>
    public static IHealthChecksBuilder AddKeyedSalesforce(
        this IHealthChecksBuilder builder,
        object connectionKey,
        string? name = null,
        HealthStatus? failureStatus = null,
        IEnumerable<string>? tags = null,
        TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(connectionKey);
        name ??= $"salesforce-{connectionKey}";
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        var connection = builder.Services.FindKeyedSalesforce(connectionKey)
                         ?? throw new InvalidOperationException(
                             $"No Salesforce connection is registered under the key '{connectionKey}': add it with services.AddKeyedSalesforce(\"{connectionKey}\", ...) first.");
        new SalesforceBuilder(connection.Services, builder.Services, connection).AddRestClient();

        return builder.Add(new HealthCheckRegistration(
            name,
            sp => Check(sp.GetRequiredKeyedService<SalesforceKeyedConnectionHost>(connection.Key).Services),
            failureStatus,
            tags,
            timeout));
    }

    private static SalesforceHealthCheck Check(IServiceProvider services)
        => new(
            new SalesforceClient(services.GetRequiredService<IHttpClientFactory>().CreateClient(SalesforceBuilder.HttpClientName<ISalesforceClient>())),
            services.GetRequiredService<IOptions<SalesforceConfig>>());
}
