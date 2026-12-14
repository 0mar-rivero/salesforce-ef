using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Sussman.Aspire.Salesforce;
using Sussman.EntityFrameworkCore.Salesforce.Infrastructure;
using Sussman.Salesforce;

namespace Microsoft.Extensions.Hosting;

/// <summary>
/// The Salesforce EF Core integration for .NET Aspire: a context over the app's connection
/// (<see cref="AddSalesforceDbContext{TContext}"/>), over a connection beside it
/// (<see cref="AddKeyedSalesforceDbContext{TContext}"/>), or a context the app registered itself, given the
/// integration's health check and telemetry (<see cref="EnrichSalesforceDbContext{TContext}"/>).
/// </summary>
public static class SalesforceDbContextAspireExtensions
{
    private const string SettingsSection = "Aspire:Salesforce";

    /// <summary>
    /// Registers <typeparamref name="TContext"/> over the app's Salesforce connection, named <paramref name="connectionName"/>
    /// (see <see cref="SalesforceAspireExtensions.AddSalesforceClient"/>: the REST and Bulk API clients, a health check,
    /// tracing and metrics), e.g. <c>builder.AddSalesforceDbContext&lt;CrmContext&gt;("salesforce")</c>.
    /// </summary>
    /// <remarks>
    /// The app has one such connection: other contexts over it reuse it. A context over another connection (another org)
    /// goes beside it, with <see cref="AddKeyedSalesforceDbContext{TContext}"/>.
    /// </remarks>
    /// <param name="configureSalesforce">The provider's options, e.g. <c>s =&gt; s.UseBulkApi()</c>.</param>
    /// <param name="configureDbContextOptions">The context's other options, e.g. logging.</param>
    public static IHostApplicationBuilder AddSalesforceDbContext<TContext>(
        this IHostApplicationBuilder builder,
        string connectionName,
        Action<SalesforceClientSettings>? configureSettings = null,
        Action<SalesforceDbContextOptionsBuilder>? configureSalesforce = null,
        Action<DbContextOptionsBuilder>? configureDbContextOptions = null)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.AddSalesforceClient(connectionName, configureSettings).AddBulkClient();
        builder.Services.AddDbContext<TContext>(options =>
        {
            options.UseSalesforce(configureSalesforce);
            configureDbContextOptions?.Invoke(options);
        });
        return builder;
    }

    /// <summary>
    /// Registers <typeparamref name="TContext"/> over the Salesforce connection named <paramref name="connectionName"/>,
    /// beside the app's others and keyed by its name (see <see cref="SalesforceAspireExtensions.AddKeyedSalesforceClient"/>:
    /// its clients resolve as <c>[FromKeyedServices(name)]</c>, with a <c>salesforce-{name}</c> health check), e.g. one
    /// context per org: <c>builder.AddKeyedSalesforceDbContext&lt;EuCrmContext&gt;("eu")</c>.
    /// </summary>
    /// <param name="configureSalesforce">The provider's options, e.g. <c>s =&gt; s.UseBulkApi()</c>.</param>
    /// <param name="configureDbContextOptions">The context's other options, e.g. logging.</param>
    public static IHostApplicationBuilder AddKeyedSalesforceDbContext<TContext>(
        this IHostApplicationBuilder builder,
        string connectionName,
        Action<SalesforceClientSettings>? configureSettings = null,
        Action<SalesforceDbContextOptionsBuilder>? configureSalesforce = null,
        Action<DbContextOptionsBuilder>? configureDbContextOptions = null)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.AddKeyedSalesforceClient(connectionName, configureSettings).AddBulkClient();
        var key = SalesforceAspireExtensions.KeyedName(builder.Services, connectionName) ?? connectionName;
        builder.Services.AddDbContext<TContext>(options =>
        {
            options.UseSalesforce(salesforce =>
            {
                salesforce.UseConnection(key);
                configureSalesforce?.Invoke(salesforce);
            });
            configureDbContextOptions?.Invoke(options);
        });
        return builder;
    }

    /// <summary>
    /// Gives a context the app registered itself (<c>AddDbContext&lt;CrmContext&gt;(o =&gt; o.UseSalesforce(...))</c>) the
    /// integration's health check (<c>salesforce-{context}</c>: it signs in and reads the org's limits through the context's
    /// client) and the clients' traces and metrics in OpenTelemetry, e.g. <c>builder.EnrichSalesforceDbContext&lt;CrmContext&gt;()</c>.
    /// </summary>
    /// <remarks>Register the context first. Settings come from the <c>Aspire:Salesforce</c> section, then <paramref name="configureSettings"/>.</remarks>
    public static IHostApplicationBuilder EnrichSalesforceDbContext<TContext>(
        this IHostApplicationBuilder builder,
        Action<SalesforceClientSettings>? configureSettings = null)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (!builder.Services.Any(d => d.ServiceType == typeof(DbContextOptions<TContext>)))
        {
            throw new InvalidOperationException(
                $"{typeof(TContext).Name} isn't registered: register it first, e.g. builder.Services.AddDbContext<{typeof(TContext).Name}>(o => o.UseSalesforce(...)), "
                + $"or use builder.AddSalesforceDbContext<{typeof(TContext).Name}>(\"salesforce\"), which registers and enriches it.");
        }

        var settings = new SalesforceClientSettings();
        builder.Configuration.GetSection(SettingsSection).Bind(settings);
        configureSettings?.Invoke(settings);

        if (!settings.DisableHealthChecks)
        {
            var name = $"salesforce-{typeof(TContext).Name}";
            if (!builder.Services.Any(d => d.ImplementationInstance is EnrichedContext enriched && enriched.Type == typeof(TContext)))
            {
                builder.Services.AddSingleton(new EnrichedContext(typeof(TContext)));
                builder.Services.AddHealthChecks().Add(new HealthCheckRegistration(
                    name, sp => new SalesforceDbContextHealthCheck<TContext>(sp.GetRequiredService<IServiceScopeFactory>()), null, null));
            }
        }

        if (!settings.DisableTracing)
        {
            builder.Services.AddOpenTelemetry().WithTracing(tracing => tracing.AddSource(SalesforceTelemetry.ActivitySourceName));
        }

        if (!settings.DisableMetrics)
        {
            builder.Services.AddOpenTelemetry().WithMetrics(metrics => metrics.AddMeter(SalesforceTelemetry.MeterName));
        }

        return builder;
    }

    /// <summary>A context enriched already (its health check is added once).</summary>
    private sealed record EnrichedContext(Type Type);

    /// <summary>
    /// Reads the org's limits (which don't count against them) through the context's client, in a scope of its own: the
    /// org is reachable and the client signs in.
    /// </summary>
    private sealed class SalesforceDbContextHealthCheck<TContext>(IServiceScopeFactory scopes) : IHealthCheck
        where TContext : DbContext
    {
        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var limits = await scope.ServiceProvider.GetRequiredService<TContext>().Database.GetSalesforceClient()
                    .GetLimitsAsync(cancellationToken).ConfigureAwait(false);
                return limits.TryGetValue("DailyApiRequests", out var requests)
                    ? HealthCheckResult.Healthy(string.Create(CultureInfo.InvariantCulture,
                        $"Salesforce is reachable; {requests.Remaining} of {requests.Max} daily API requests remain."))
                    : HealthCheckResult.Healthy("Salesforce is reachable.");
            }
            catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                return new HealthCheckResult(context.Registration.FailureStatus, $"Salesforce is unreachable or rejected the credentials: {e.Message}", e);
            }
        }
    }
}
