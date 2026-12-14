using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Salesforce.Authentication;
using Salesforce.Configuration;

namespace Salesforce;

/// <summary>
/// A Salesforce connection registered under a key (<c>AddKeyedSalesforce</c>), beside the application's other
/// connections: its key and its own services (configuration, tokens, API-limit tracking, HTTP pipeline). Each
/// application service provider hosts it in a <see cref="SalesforceKeyedConnectionHost"/>.
/// </summary>
internal sealed class SalesforceKeyedConnection(object key)
{
    public object Key { get; } = key;

    /// <summary>The connection's own services, as the builder adds them.</summary>
    public IServiceCollection Services { get; } = new ServiceCollection();

    /// <summary>The keyed connections registered in a service collection.</summary>
    internal sealed class Registry
    {
        public Dictionary<object, SalesforceKeyedConnection> Connections { get; } = [];

        public static Registry? Find(IServiceCollection services)
            => services.FirstOrDefault(d => d.ServiceType == typeof(Registry) && !d.IsKeyedService)?.ImplementationInstance as Registry;
    }
}

/// <summary>
/// A keyed connection in an application service provider: the connection's own service provider, built on first use from
/// its services, using the application's logging, metrics and configuration, and in each scope, the application's user
/// context (keyed by the connection's key, or the default one). Disposed with the application's provider.
/// </summary>
internal sealed class SalesforceKeyedConnectionHost(SalesforceKeyedConnection connection, IServiceProvider application)
    : IDisposable, IAsyncDisposable
{
    private readonly Lock _lock = new();
    private ServiceProvider? _provider;
    private bool _disposed;

    public object Key => connection.Key;

    public IServiceProvider Services
    {
        get
        {
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _provider ??= Build();
            }
        }
    }

    private ServiceProvider Build()
    {
        var services = new ServiceCollection();
        foreach (var descriptor in connection.Services)
        {
            services.Add(descriptor);
        }

        // The application's logging, metrics and configuration: logs and traces show the connection's calls as the others.
        if (application.GetService<ILoggerFactory>() is { } loggerFactory)
        {
            services.AddSingleton(loggerFactory);
        }

        if (application.GetService<System.Diagnostics.Metrics.IMeterFactory>() is { } meterFactory)
        {
            services.AddSingleton(meterFactory);
        }

        if (application.GetService<IConfiguration>() is { } configuration)
        {
            services.AddSingleton(configuration);
        }

        // Calls act as the application scope's user: one registered for this connection's key, or the default one.
        services.AddScoped<ApplicationScope>();
        var key = connection.Key;
        services.Replace(ServiceDescriptor.Scoped<ISalesforceUserContext>(sp =>
            sp.GetRequiredService<ApplicationScope>().Services is { } app
                ? app.GetKeyedService<ISalesforceUserContext>(key) ?? app.GetService<ISalesforceUserContext>()!
                : null!));

        return services.BuildServiceProvider();
    }

    public void Dispose()
    {
        ServiceProvider? provider;
        lock (_lock)
        {
            _disposed = true;
            provider = _provider;
        }

        provider?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        ServiceProvider? provider;
        lock (_lock)
        {
            _disposed = true;
            provider = _provider;
        }

        if (provider != null)
        {
            await provider.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>The application scope a connection scope belongs to.</summary>
    internal sealed class ApplicationScope
    {
        public IServiceProvider? Services { get; set; }
    }
}

/// <summary>
/// A scope of a keyed connection, per application scope: its scoped services (the token provider, the clients) act as
/// that scope's user, and are disposed with it.
/// </summary>
internal sealed class SalesforceKeyedScope : IDisposable, IAsyncDisposable
{
    private readonly AsyncServiceScope _scope;

    public SalesforceKeyedScope(SalesforceKeyedConnectionHost host, IServiceProvider application)
    {
        _scope = host.Services.CreateAsyncScope();
        _scope.ServiceProvider.GetRequiredService<SalesforceKeyedConnectionHost.ApplicationScope>().Services = application;
    }

    public IServiceProvider Services => _scope.ServiceProvider;

    public void Dispose() => ((IDisposable)_scope).Dispose();

    public ValueTask DisposeAsync() => _scope.DisposeAsync();
}

public static class SalesforceKeyedServiceCollectionExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers a Salesforce connection under <paramref name="key"/>, beside others (several orgs, or one org as
        /// different integration users), bound to the given configuration section; add its clients to the returned
        /// builder and resolve them by key, e.g. <c>services.AddKeyedSalesforce("eu", "Salesforce:Eu").AddRestClient()</c>
        /// then <c>[FromKeyedServices("eu")] ISalesforceClient</c>.
        /// </summary>
        /// <remarks>
        /// The connection has its own tokens, API-limit tracking (<c>GetRequiredKeyedService&lt;SalesforceApiLimits&gt;(key)</c>)
        /// and HTTP pipeline. Calls act as the user of an <see cref="ISalesforceUserContext"/> registered with the same key,
        /// or of the default one. Services for the connection alone (e.g. an authenticator) go in the builder's
        /// <see cref="SalesforceBuilder.Services"/>.
        /// </remarks>
        public SalesforceBuilder AddKeyedSalesforce(object key, string configSectionName)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(configSectionName);
            var builder = services.AddKeyedSalesforceCore(key);
            builder.Services.AddOptions<SalesforceConfig>().BindConfiguration(configSectionName).ValidateDataAnnotations();
            return builder;
        }

        /// <inheritdoc cref="AddKeyedSalesforce(IServiceCollection, object, string)"/>
        public SalesforceBuilder AddKeyedSalesforce(object key, Action<SalesforceConfig> configure)
        {
            ArgumentNullException.ThrowIfNull(configure);
            var builder = services.AddKeyedSalesforceCore(key);
            builder.Services.AddOptions<SalesforceConfig>().Configure(configure).ValidateDataAnnotations();
            return builder;
        }

        private SalesforceBuilder AddKeyedSalesforceCore(object key)
        {
            ArgumentNullException.ThrowIfNull(key);

            var registry = SalesforceKeyedConnection.Registry.Find(services);
            if (registry == null)
            {
                registry = new SalesforceKeyedConnection.Registry();
                services.AddSingleton(registry);
            }

            if (registry.Connections.TryGetValue(key, out var existing))
            {
                return new SalesforceBuilder(existing.Services, services, existing);
            }

            var connection = new SalesforceKeyedConnection(key);
            registry.Connections[key] = connection;

            // Hosted per application provider (and disposed with it).
            services.AddKeyedSingleton(key, (sp, _) => new SalesforceKeyedConnectionHost(connection, sp));
            services.AddKeyedScoped(key, (sp, k) => new SalesforceKeyedScope(sp.GetRequiredKeyedService<SalesforceKeyedConnectionHost>(k), sp));
            services.AddKeyedSingleton(key, (sp, k) => sp.GetRequiredKeyedService<SalesforceKeyedConnectionHost>(k).Services.GetRequiredService<SalesforceApiLimits>());
            services.AddKeyedSingleton(key, (sp, k) => sp.GetRequiredKeyedService<SalesforceKeyedConnectionHost>(k).Services.GetRequiredService<IOptions<SalesforceConfig>>().Value);

            // The connection's metrics: tagged with its key, apart from the other connections'.
            connection.Services.AddSingleton(sp => new SalesforceClientMetrics(
                sp.GetRequiredService<SalesforceApiLimits>(), sp.GetService<System.Diagnostics.Metrics.IMeterFactory>(), key.ToString()));
            connection.Services.AddSalesforce(_ => { });
            return new SalesforceBuilder(connection.Services, services, connection);
        }
    }

    /// <summary>The keyed connection registered under <paramref name="key"/>, or null.</summary>
    internal static SalesforceKeyedConnection? FindKeyedSalesforce(this IServiceCollection services, object key)
        => SalesforceKeyedConnection.Registry.Find(services)?.Connections.GetValueOrDefault(key);
}
