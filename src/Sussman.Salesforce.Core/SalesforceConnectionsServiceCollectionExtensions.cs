using System.Collections.Concurrent;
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
        /// startup: <paramref name="configFor"/> gives a key's connection details (from a tenant store, ...) once, and its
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
                new SalesforceKeyedScope(sp.GetRequiredService<SalesforceDynamicConnections>().Host(key!, sp), sp));
            services.AddKeyedSingleton(KeyedService.AnyKey, (sp, key) =>
                sp.GetRequiredService<SalesforceDynamicConnections>().Host(key!, sp).Services.GetRequiredService<SalesforceApiLimits>());
            services.AddKeyedSingleton(KeyedService.AnyKey, (sp, key) =>
                sp.GetRequiredService<SalesforceDynamicConnections>().Host(key!, sp).Services.GetRequiredService<IOptions<SalesforceConfig>>().Value);
            return new SalesforceBuilder(template.Services, services, template);
        }
    }
}

/// <summary>The connections <c>AddSalesforceConnections</c> created, by key, in an application service provider.</summary>
internal sealed class SalesforceDynamicConnections(SalesforceDynamicConnections.Template template, IServiceProvider root) : IDisposable, IAsyncDisposable
{
    private readonly ConcurrentDictionary<object, Lazy<SalesforceKeyedConnectionHost>> _hosts = new();
    private bool _disposed;

    /// <summary>The key's connection, created on first use from the details the factory gives in <paramref name="application"/> (the resolving scope).</summary>
    public SalesforceKeyedConnectionHost Host(object key, IServiceProvider application)
    {
        ArgumentNullException.ThrowIfNull(key);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var host = _hosts.GetOrAdd(key, k => new Lazy<SalesforceKeyedConnectionHost>(() => Create(k, application)));
        try
        {
            return host.Value;
        }
        catch
        {
            // Not kept: the next resolution asks again (the tenant may be added meanwhile).
            _hosts.TryRemove(new KeyValuePair<object, Lazy<SalesforceKeyedConnectionHost>>(key, host));
            throw;
        }
    }

    private SalesforceKeyedConnectionHost Create(object key, IServiceProvider application)
    {
        var config = template.ConfigFor(application, key)
                     ?? throw new InvalidOperationException(
                         $"There's no Salesforce connection for '{key}': the AddSalesforceConnections factory returned null for it.");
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

        // Hosted in the root provider: the connection outlives the scope that first used it (whose services gave its details).
        return new SalesforceKeyedConnectionHost(connection, root);
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var host in _hosts.Values.Where(h => h.IsValueCreated))
        {
            host.Value.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        foreach (var host in _hosts.Values.Where(h => h.IsValueCreated))
        {
            await host.Value.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal sealed record Template(SalesforceKeyedConnection Connection, Func<IServiceProvider, object, SalesforceConfig?> ConfigFor);
}
