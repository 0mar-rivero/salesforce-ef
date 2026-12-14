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
        ThrowIfRegistered<TContext>(builder);

        builder.AddSalesforceClient(connectionName, configureSettings).AddBulkClient().AddSoapClient();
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
        ThrowIfRegistered<TContext>(builder);

        builder.AddKeyedSalesforceClient(connectionName, configureSettings).AddBulkClient().AddSoapClient();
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
        builder.Configuration.GetSection($"{SettingsSection}:{typeof(TContext).Name}").Bind(settings);
        configureSettings?.Invoke(settings);

        if (!settings.DisableHealthChecks
            && !builder.Services.Any(d => d.ImplementationInstance is EnrichedContext enriched && enriched.Type == typeof(TContext)))
        {
            var name = $"salesforce-{typeof(TContext).Name}";
            builder.Services.AddSingleton(new EnrichedContext(typeof(TContext)));
            builder.Services.AddHealthChecks().Add(new HealthCheckRegistration(
                name, sp => new SalesforceDbContextHealthCheck<TContext>(sp.GetRequiredService<IServiceScopeFactory>()), null, null));

            // A check of the same name the app (or a connection) added already is kept: names must be unique.
            builder.Services.PostConfigure<HealthCheckServiceOptions>(options =>
            {
                foreach (var duplicate in options.Registrations.Where(r => r.Name == name).Skip(1).ToList())
                {
                    options.Registrations.Remove(duplicate);
                }
            });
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

    /// <summary>One context type, one registration: a second (another connection) would silently replace the first's options.</summary>
    private static void ThrowIfRegistered<TContext>(IHostApplicationBuilder builder)
        where TContext : DbContext
    {
        if (builder.Services.Any(d => d.ServiceType == typeof(DbContextOptions<TContext>)))
        {
            throw new InvalidOperationException(
                $"{typeof(TContext).Name} is registered already: a context type is over one connection. For another org, use another context type "
                + "(e.g. a subclass) with AddKeyedSalesforceDbContext.");
        }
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
            // The context as registered: directly, or from its (pooled) factory.
            await using var scope = scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            TContext? created = null;
            try
            {
                // Picked per request (a tenant's): a scope of the check's own has none to check.
                if (services.GetService<DbContextOptions<TContext>>()?.FindExtension<Sussman.EntityFrameworkCore.Salesforce.Infrastructure.Internal.SalesforceOptionsExtension>()
                    is { ConnectionKey: null, ConnectionKeySelector: not null })
                {
                    return HealthCheckResult.Healthy("The context picks its Salesforce connection per scope (UseConnection(services => ...)): check the connections' own health checks.");
                }

                var dbContext = services.GetService<TContext>()
                                ?? (created = await services.GetRequiredService<IDbContextFactory<TContext>>().CreateDbContextAsync(cancellationToken).ConfigureAwait(false));

                // As the connection's own check: degraded at the API usage warning threshold of the connection's settings.
                var options = Microsoft.EntityFrameworkCore.Infrastructure.AccessorExtensions.GetService<Microsoft.EntityFrameworkCore.Infrastructure.IDbContextOptions>(dbContext);
                var extension = options.FindExtension<Sussman.EntityFrameworkCore.Salesforce.Infrastructure.Internal.SalesforceOptionsExtension>();

                var threshold = extension?.Config?.Resilience.ApiUsageWarningThreshold
                                ?? (extension?.FindConnectionKey(options) is { } key
                                    ? services.GetKeyedService<Sussman.Salesforce.Configuration.SalesforceConfig>(key)?.Resilience.ApiUsageWarningThreshold
                                    : services.GetService<Microsoft.Extensions.Options.IOptions<Sussman.Salesforce.Configuration.SalesforceConfig>>()?.Value.Resilience.ApiUsageWarningThreshold)
                                ?? new Sussman.Salesforce.Configuration.SalesforceResilienceConfig().ApiUsageWarningThreshold;
                var config = new Sussman.Salesforce.Configuration.SalesforceConfig { DomainUrl = "", Authentication = null };
                config.Resilience.ApiUsageWarningThreshold = threshold;
                return await new Sussman.Salesforce.Rest.SalesforceHealthCheck(dbContext.Database.GetSalesforceClient(), Microsoft.Extensions.Options.Options.Create(config))
                    .CheckHealthAsync(context, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                return new HealthCheckResult(context.Registration.FailureStatus, $"The context's Salesforce connection can't be checked: {e.Message}", e);
            }
            finally
            {
                if (created != null)
                {
                    await created.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
    }
}
