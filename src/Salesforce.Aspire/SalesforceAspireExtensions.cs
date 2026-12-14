using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Salesforce;
using Salesforce.Aspire;
using Salesforce.Rest;

namespace Microsoft.Extensions.Hosting;

/// <summary>The Salesforce client integration for .NET Aspire.</summary>
public static class SalesforceAspireExtensions
{
    private const string SettingsSection = "Aspire:Salesforce";

    /// <summary>
    /// Registers the Salesforce connection named <paramref name="connectionName"/> (<c>ConnectionStrings:{name}</c>, e.g. from
    /// an AppHost's <c>AddSalesforce("salesforce")</c>) and its REST client (<c>ISalesforceClient</c>), with a health check
    /// and the clients' traces and metrics in OpenTelemetry. Chain more clients on the result: <c>.AddBulkClient()</c>,
    /// <c>.AddPubSubClient()</c>, ...
    /// </summary>
    /// <remarks>
    /// The connection string's values (domain, flow, keys) are applied over the <c>Salesforce</c> configuration section,
    /// which still holds the other settings (resilience, API version, telemetry).
    /// </remarks>
    public static SalesforceBuilder AddSalesforceClient(
        this IHostApplicationBuilder builder, string connectionName, Action<SalesforceClientSettings>? configureSettings = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionName);

        var settings = new SalesforceClientSettings();
        builder.Configuration.GetSection(SettingsSection).Bind(settings);
        builder.Configuration.GetSection($"{SettingsSection}:{connectionName}").Bind(settings);
        settings.ConnectionString ??= builder.Configuration.GetConnectionString(connectionName);
        configureSettings?.Invoke(settings);

        var connectionString = settings.ConnectionString;
        if (string.IsNullOrWhiteSpace(connectionString) && !builder.Configuration.GetSection("Salesforce").Exists())
        {
            throw new InvalidOperationException(
                $"No Salesforce connection named '{connectionName}': set ConnectionStrings:{connectionName} (an AppHost's "
                + $"AddSalesforce(\"{connectionName}\") reference does), the Salesforce configuration section, or the settings' ConnectionString.");
        }

        var section = builder.Configuration.GetSection("Salesforce");
        var salesforce = builder.Services.AddSalesforce(config =>
        {
            section.Bind(config);
            if (!string.IsNullOrWhiteSpace(connectionString))
            {
                SalesforceConnectionString.Apply(connectionString, config);
            }
        });
        salesforce.AddRestClient();

        if (!settings.DisableHealthChecks)
        {
            builder.Services.AddHealthChecks().AddSalesforce();
        }

        if (!settings.DisableTracing)
        {
            builder.Services.AddOpenTelemetry().WithTracing(tracing => tracing.AddSource(SalesforceTelemetry.ActivitySourceName));
        }

        if (!settings.DisableMetrics)
        {
            builder.Services.AddOpenTelemetry().WithMetrics(metrics => metrics.AddMeter(SalesforceTelemetry.MeterName));
        }

        return salesforce;
    }
}
