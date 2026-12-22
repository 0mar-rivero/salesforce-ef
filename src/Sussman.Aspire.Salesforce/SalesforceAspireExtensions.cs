using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Sussman.Salesforce.Configuration;
using Sussman.Salesforce.Rest;
using Sussman.Salesforce;
using Sussman.Aspire.Salesforce;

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
    /// <para>
    /// The connection string's values (domain, flow, keys) are applied over the <c>Salesforce</c> configuration section,
    /// which still holds the other settings (resilience, API version, telemetry).
    /// </para>
    /// <para>
    /// An app has one Salesforce connection: calling this again (e.g. for a second context) with the same name reuses it,
    /// and another name fails. Not to be confused with <c>services.AddSalesforceClient(section)</c> on the service
    /// collection, which reads a configuration section without Aspire's connection string.
    /// </para>
    /// </remarks>
    public static SalesforceBuilder AddSalesforceClient(
        this IHostApplicationBuilder builder, string connectionName, Action<SalesforceClientSettings>? configureSettings = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionName);

        // Once per app: the connection's options are shared, and the health check's name must be unique.
        if (builder.Services.FirstOrDefault(d => d.ServiceType == typeof(Registration))?.ImplementationInstance is Registration registered)
        {
            return string.Equals(registered.ConnectionName, connectionName, StringComparison.OrdinalIgnoreCase)
                ? new SalesforceBuilder(builder.Services)
                : throw new InvalidOperationException(
                    $"The Salesforce connection '{registered.ConnectionName}' is the app's default one already, so '{connectionName}' can't be too: "
                    + $"add it beside it with builder.AddKeyedSalesforceClient(\"{connectionName}\") (or a context over it with builder.AddKeyedSalesforceDbContext<TContext>(\"{connectionName}\")), and resolve its clients by that key.");
        }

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

        builder.Services.AddSingleton(new Registration(connectionName));

        // The section as without Aspire (reloaded when it changes), then the connection string over it.
        var salesforce = builder.Services.AddSalesforce();
        if (!string.IsNullOrWhiteSpace(connectionString))
        {
            builder.Services.PostConfigure<SalesforceConfig>(config => SalesforceConnectionString.Apply(connectionString, config));
        }

        salesforce.AddRestClient();

        if (!settings.DisableHealthChecks)
        {
            builder.Services.AddHealthChecks().AddSalesforce();
            RemoveDuplicateHealthChecks(builder.Services, "salesforce");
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

    /// <summary>
    /// Registers the Salesforce connection named <paramref name="connectionName"/> beside the app's others (another org, or
    /// another integration user), resolved by its name: <c>[FromKeyedServices("eu")] ISalesforceClient</c>, a context's
    /// <c>UseSalesforce(s =&gt; s.UseConnection("eu"))</c>. With a health check (<c>salesforce-{name}</c>), traces and
    /// metrics, as <see cref="AddSalesforceClient"/>; chain more clients on the result.
    /// </summary>
    /// <remarks>
    /// The connection string (<c>ConnectionStrings:{name}</c>) is applied over the <c>Salesforce:{name}</c> configuration
    /// section, if any, for the other settings; the default connection's <c>Salesforce</c> section isn't used.
    /// </remarks>
    public static SalesforceBuilder AddKeyedSalesforceClient(
        this IHostApplicationBuilder builder, string connectionName, Action<SalesforceClientSettings>? configureSettings = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionName);

        // The default connection's name: it's that connection, not one beside it.
        if (builder.Services.FirstOrDefault(d => d.ServiceType == typeof(Registration))?.ImplementationInstance is Registration defaultConnection
            && string.Equals(defaultConnection.ConnectionName, connectionName, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"'{connectionName}' is the app's default Salesforce connection already: use it with AddSalesforceClient(\"{connectionName}\") or "
                + $"AddSalesforceDbContext<TContext>(\"{connectionName}\"), and the Keyed methods for other connections.");
        }

        // Registered already (another context over it): the same connection, under the name it was registered with.
        if (KeyedName(builder.Services, connectionName) is { } registeredName
            && builder.Services.FindKeyedSalesforce(registeredName) is { } existing)
        {
            return new SalesforceBuilder(existing.Services, builder.Services, existing);
        }

        var settings = new SalesforceClientSettings();
        builder.Configuration.GetSection(SettingsSection).Bind(settings);
        builder.Configuration.GetSection($"{SettingsSection}:{connectionName}").Bind(settings);
        settings.ConnectionString ??= builder.Configuration.GetConnectionString(connectionName);
        configureSettings?.Invoke(settings);

        var connectionString = settings.ConnectionString;
        var section = builder.Configuration.GetSection($"Salesforce:{connectionName}");
        if (string.IsNullOrWhiteSpace(connectionString) && !section.Exists())
        {
            throw new InvalidOperationException(
                $"No Salesforce connection named '{connectionName}': set ConnectionStrings:{connectionName} (an AppHost's "
                + $"AddSalesforce(\"{connectionName}\") reference does), the Salesforce:{connectionName} configuration section, or the settings' ConnectionString.");
        }

        builder.Services.AddSingleton(new KeyedRegistration(connectionName));

        var salesforce = builder.Services.AddKeyedSalesforce(connectionName, config =>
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
            var name = $"salesforce-{connectionName}";
            builder.Services.AddHealthChecks().AddKeyedSalesforce(connectionName, name);
            RemoveDuplicateHealthChecks(builder.Services, name);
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

    /// <summary>The name a keyed connection was registered with (names are case-insensitive, as connection strings), or null.</summary>
    internal static string? KeyedName(IServiceCollection services, string connectionName)
        => services.Select(d => d.ImplementationInstance).OfType<KeyedRegistration>()
            .FirstOrDefault(r => string.Equals(r.ConnectionName, connectionName, StringComparison.OrdinalIgnoreCase))?.ConnectionName;

    /// <summary>An app that added a check of the same name itself already keeps one: names must be unique.</summary>
    private static void RemoveDuplicateHealthChecks(IServiceCollection services, string name)
        => services.PostConfigure<Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckServiceOptions>(options =>
        {
            foreach (var duplicate in options.Registrations.Where(r => r.Name == name).Skip(1).ToList())
            {
                options.Registrations.Remove(duplicate);
            }
        });

    /// <summary>The connection this app registered.</summary>
    private sealed record Registration(string ConnectionName);

    /// <summary>A connection registered beside the default one.</summary>
    private sealed record KeyedRegistration(string ConnectionName);
}
