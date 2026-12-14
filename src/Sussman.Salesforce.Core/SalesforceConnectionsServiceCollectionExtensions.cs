using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Sussman.Salesforce;
using Sussman.Salesforce.Configuration;

namespace Microsoft.Extensions.DependencyInjection;

public static class SalesforceConnectionsServiceCollectionExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers Salesforce connections created on first use, one per key, e.g. one per tenant whose org isn't known at
        /// startup: <paramref name="configFor"/> gives a key's connection details (from a tenant store, ...) once, in a
        /// service scope of its own (scoped stores resolve in it), and its
        /// clients resolve by key as a keyed connection's do (<c>GetRequiredKeyedService&lt;ISalesforceClient&gt;(tenantId)</c>,
        /// <c>[FromKeyedServices(...)]</c>), e.g. <c>services.AddSalesforceConnections((sp, tenant) =&gt; tenants.Find(tenant)).AddRestClient()</c>.
        /// </summary>
        /// <remarks>
        /// Each connection has its own tokens, API-limit tracking and HTTP pipeline, kept for the application's lifetime.
        /// Connections registered with <c>AddKeyedSalesforce(key, ...)</c> take precedence for their keys. Return null for
        /// a key that has no connection: resolving its clients fails. Add the clients to the returned builder, as for
        /// <c>AddKeyedSalesforce</c>.
        /// </remarks>
        public SalesforceBuilder AddSalesforceConnections(Func<IServiceProvider, object, SalesforceConfig?> configFor)
        {
            ArgumentNullException.ThrowIfNull(configFor);
            if (services.Any(d => d.ServiceType == typeof(SalesforceDynamicConnections.Template)))
            {
                throw new InvalidOperationException(
                    "AddSalesforceConnections is called already: one factory gives every key's connection (return each key's details from it).");
            }

            // The services each connection gets, as the builder adds them; and its configuration, on first use.
            var template = new SalesforceKeyedConnection(KeyedService.AnyKey);
            template.Services.AddSalesforce(_ => { });
            services.AddSingleton(new SalesforceDynamicConnections.Template(template, configFor));
            services.TryAddSingleton<SalesforceDynamicConnections>();

            services.AddKeyedScoped(KeyedService.AnyKey, (sp, key) =>
                new SalesforceKeyedScope(sp.GetRequiredService<SalesforceDynamicConnections>().Host(key!), sp));
            services.AddKeyedSingleton(KeyedService.AnyKey, (sp, key) =>
                sp.GetRequiredService<SalesforceDynamicConnections>().Host(key!).Services.GetRequiredService<SalesforceApiLimits>());
            services.AddKeyedSingleton(KeyedService.AnyKey, (sp, key) =>
                sp.GetRequiredService<SalesforceDynamicConnections>().Host(key!).Services.GetRequiredService<IOptions<SalesforceConfig>>().Value);
            return new SalesforceBuilder(template.Services, services, template);
        }
    }
}

/// <summary>The connections <c>AddSalesforceConnections</c> created, by key, in an application service provider.</summary>
internal sealed class SalesforceDynamicConnections(SalesforceDynamicConnections.Template template, IServiceProvider root) : IDisposable, IAsyncDisposable
{
    private readonly Lock _lock = new();
    private readonly Dictionary<object, SalesforceKeyedConnectionHost> _hosts = [];
    private bool _disposed;

    /// <summary>
    /// The key's connection, created on first use (once: creation is serialized) from the details the factory gives. A
    /// failure isn't kept: the next resolution asks again (the tenant may be added, or fixed, meanwhile).
    /// </summary>
    public SalesforceKeyedConnectionHost Host(object key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_hosts.TryGetValue(key, out var existing))
            {
                return existing;
            }

            var host = Create(key);
            _hosts[key] = host;
            return host;
        }
    }

    private SalesforceKeyedConnectionHost Create(object key)
    {
        // In a scope of its own: the factory may use scoped services (a tenant store over a database), disposed after.
        SalesforceConfig config;
        using (var scope = root.CreateScope())
        {
            config = template.ConfigFor(scope.ServiceProvider, key)
                     ?? throw new InvalidOperationException(
                         $"There's no Salesforce connection for '{key}': the AddSalesforceConnections factory returned null for it.");
        }

        var connection = new SalesforceKeyedConnection(key);

        // Its metrics, tagged with its key; then the template's services, configured with the key's details.
        connection.Services.AddSingleton(sp => new SalesforceClientMetrics(
            sp.GetRequiredService<SalesforceApiLimits>(), sp.GetService<System.Diagnostics.Metrics.IMeterFactory>(), key.ToString()));
        foreach (var descriptor in template.Connection.Services)
        {
            connection.Services.Add(descriptor);
        }

        connection.Services.Configure<SalesforceConfig>(options =>
        {
            options.DomainUrl = config.DomainUrl;
            options.ApiVersion = config.ApiVersion;
            options.Authentication = config.Authentication is null ? null : config.Authentication with { };
            options.Resilience = config.Resilience with { };
            options.Telemetry = config.Telemetry with { };
        });

        // Hosted in the root provider: the connection outlives the scope that first used it.
        var host = new SalesforceKeyedConnectionHost(connection, root);
        try
        {
            // Validated now, so that invalid details aren't kept (and are asked for again).
            _ = host.Services.GetRequiredService<IOptions<SalesforceConfig>>().Value;
            return host;
        }
        catch
        {
            host.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        foreach (var host in Release())
        {
            host.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var host in Release())
        {
            await host.DisposeAsync().ConfigureAwait(false);
        }
    }

    private List<SalesforceKeyedConnectionHost> Release()
    {
        lock (_lock)
        {
            _disposed = true;
            var hosts = _hosts.Values.ToList();
            _hosts.Clear();
            return hosts;
        }
    }

    internal sealed record Template(SalesforceKeyedConnection Connection, Func<IServiceProvider, object, SalesforceConfig?> ConfigFor);
}
