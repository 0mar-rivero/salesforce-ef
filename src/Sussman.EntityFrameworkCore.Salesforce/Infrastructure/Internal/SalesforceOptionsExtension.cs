using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata.Conventions.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.ValueGeneration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;
using Sussman.Salesforce.Configuration;
using Sussman.EntityFrameworkCore.Salesforce.Diagnostics.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Metadata.Conventions;
using Sussman.EntityFrameworkCore.Salesforce.Query.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;
using Sussman.EntityFrameworkCore.Salesforce.ValueGeneration.Internal;
using Sussman.Salesforce;

namespace Sussman.EntityFrameworkCore.Salesforce.Infrastructure.Internal;

/// <summary>
/// Options for the Salesforce provider. The <see cref="ISalesforceClient"/> comes from, in order of precedence:
/// an explicit <see cref="Client"/>, a <see cref="Config"/> used to build one, or the application service provider.
/// </summary>
public class SalesforceOptionsExtension : IDbContextOptionsExtension
{
    private DbContextOptionsExtensionInfo? _info;

    public SalesforceOptionsExtension()
    {
    }

    protected SalesforceOptionsExtension(SalesforceOptionsExtension copyFrom)
    {
        Config = copyFrom.Config;
        Client = copyFrom.Client;
        CompositeGraphUsage = copyFrom.CompositeGraphUsage;
        UseSObjectCollections = copyFrom.UseSObjectCollections;
        BulkApiThreshold = copyFrom.BulkApiThreshold;
        BulkOptions = copyFrom.BulkOptions;
        BulkClient = copyFrom.BulkClient;
        SoapClient = copyFrom.SoapClient;
        MultipartBinaryThreshold = copyFrom.MultipartBinaryThreshold;
        ConnectionKey = copyFrom.ConnectionKey;
        ConnectionKeySelector = copyFrom.ConnectionKeySelector;
        PicklistCacheLifetime = copyFrom.PicklistCacheLifetime;
        ComparesTextOnClient = copyFrom.ComparesTextOnClient;
    }

    /// <summary>
    /// Whether the client compares text where only Salesforce could otherwise (<c>CompareTextOnClient</c>, as
    /// <c>SalesforceCaseMapping</c> does); false: such queries are refused.
    /// </summary>
    public bool ComparesTextOnClient { get; private set; }

    public SalesforceOptionsExtension WithTextComparedOnClient(bool enabled)
        => new SalesforceOptionsExtension(this) { ComparesTextOnClient = enabled };

    /// <summary>The <see cref="ComparesTextOnClient"/> of the options a query is compiled with.</summary>
    public static bool ComparesTextOnClientOf(IDbContextOptions options)
        => options.FindExtension<SalesforceOptionsExtension>()?.ComparesTextOnClient == true;

    /// <summary>How long picklist values read by <c>GetPicklistAsync</c> are kept (<c>CachePicklists</c>); null: not cached.</summary>
    public TimeSpan? PicklistCacheLifetime { get; private set; }

    public SalesforceOptionsExtension WithPicklistCacheLifetime(TimeSpan? lifetime)
        => new SalesforceOptionsExtension(this) { PicklistCacheLifetime = lifetime };

    /// <summary>The key of the application's connection to use (<c>AddKeyedSalesforce(key, ...)</c>), or null: the default one.</summary>
    public object? ConnectionKey { get; private set; }

    public SalesforceOptionsExtension WithConnectionKey(object key)
        => new SalesforceOptionsExtension(this) { ConnectionKey = key, ConnectionKeySelector = null };

    /// <summary>Picks the key of the application's connection per context, from its application services (e.g. the tenant's).</summary>
    public Func<IServiceProvider, object>? ConnectionKeySelector { get; private set; }

    public SalesforceOptionsExtension WithConnectionKeySelector(Func<IServiceProvider, object> selector)
        => new SalesforceOptionsExtension(this) { ConnectionKeySelector = selector, ConnectionKey = null };

    /// <summary>Whether the context uses one of the application's connections by key (<c>UseConnection</c>).</summary>
    public bool UsesConnectionKey => ConnectionKey != null || ConnectionKeySelector != null;

    /// <summary>
    /// The key of the context's connection: <see cref="ConnectionKey"/>, or what <see cref="ConnectionKeySelector"/> picks
    /// from the context's application services; null for the default connection.
    /// </summary>
    public object? FindConnectionKey(IDbContextOptions options)
    {
        if (ConnectionKey != null || ConnectionKeySelector == null)
        {
            return ConnectionKey;
        }

        var application = options.FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider
                          ?? throw new InvalidOperationException(
                              "UseConnection(services => ...) picks the connection from the application's services: register the context with "
                              + "AddDbContext, so that EF Core has them.");

        // Options built from the root services (AddDbContextFactory's default singleton options, pooling) would pick one
        // key for every context: a tenant's org for all of them.
        if (application is ServiceProvider || ReferenceEquals(application.GetService<IServiceScopeFactory>(), application))
        {
            throw new InvalidOperationException(
                "UseConnection(services => ...) picks the connection per scope, but this context's options are built from the root services "
                + "(a pooled context, or AddDbContextFactory's singleton options), so it would pick one for every context. Register the context "
                + "with AddDbContext, or a factory with scoped options (AddDbContextFactory<T>(..., ServiceLifetime.Scoped)).");
        }

        // Once per scope: the context's clients (REST, Bulk, Pub/Sub) all use the same connection.
        return _keys.GetValue(application, app => ConnectionKeySelector(app)
                                                   ?? throw new InvalidOperationException(
                                                       "The UseConnection(services => ...) selector returned null: return the key of a connection registered with "
                                                       + "AddKeyedSalesforce(key, ...) or AddSalesforceConnections(...)."));
    }

    // The keys picked, by scope (not copied: a new extension picks again).
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<IServiceProvider, object> _keys = new();

    /// <summary>Binary content of at least this many bytes is saved in a multipart request of its own; null: never.</summary>
    public int? MultipartBinaryThreshold { get; private set; }

    public SalesforceOptionsExtension WithMultipartBinaryThreshold(int? minimumBytes)
        => new SalesforceOptionsExtension(this) { MultipartBinaryThreshold = minimumBytes };

    /// <summary>The Bulk API client to use with an explicit <see cref="Client"/> (<c>UseBulkClient</c>).</summary>
    public ISalesforceBulkClient? BulkClient { get; private set; }

    public SalesforceOptionsExtension WithBulkClient(ISalesforceBulkClient bulkClient)
        => new SalesforceOptionsExtension(this) { BulkClient = bulkClient };

    /// <summary>The SOAP API client to use with an explicit <see cref="Client"/> (<c>UseSoapClient</c>).</summary>
    public Sussman.Salesforce.Soap.ISalesforceSoapClient? SoapClient { get; private set; }

    public SalesforceOptionsExtension WithSoapClient(Sussman.Salesforce.Soap.ISalesforceSoapClient soapClient)
        => new SalesforceOptionsExtension(this) { SoapClient = soapClient };

    /// <summary><c>ExecuteUpdate</c>/<c>ExecuteDelete</c> of at least this many records use the Bulk API; null: only when asked.</summary>
    public int? BulkApiThreshold { get; private set; }

    public SalesforceBulkOptions? BulkOptions { get; private set; }

    public SalesforceOptionsExtension WithBulkApi(int? threshold, SalesforceBulkOptions? options)
        => new SalesforceOptionsExtension(this) { BulkApiThreshold = threshold, BulkOptions = options };

    public SalesforceConfig? Config { get; private set; }

    public ISalesforceClient? Client { get; private set; }

    /// <summary>When saves that don't fit one composite request are sent as all-or-nothing composite graphs.</summary>
    public SalesforceCompositeGraphUsage CompositeGraphUsage { get; private set; }

    /// <summary>Save inserts, and updates and deletes without concurrency checks, of large saves 200 records per call.</summary>
    public bool UseSObjectCollections { get; private set; } = true;

    public SalesforceOptionsExtension WithSObjectCollections(bool enabled)
        => new SalesforceOptionsExtension(this) { UseSObjectCollections = enabled };

    public SalesforceOptionsExtension WithCompositeGraphs(SalesforceCompositeGraphUsage usage)
        => new SalesforceOptionsExtension(this) { CompositeGraphUsage = usage };

    public DbContextOptionsExtensionInfo Info => _info ??= new ExtensionInfo(this);

    public SalesforceOptionsExtension WithConfig(SalesforceConfig config)
        => new SalesforceOptionsExtension(this) { Config = CopyConfig(config), Client = null };

    public SalesforceOptionsExtension WithClient(ISalesforceClient client)
        => new SalesforceOptionsExtension(this) { Client = client, Config = null };

    public void ApplyServices(IServiceCollection services)
    {
        new EntityFrameworkServicesBuilder(services)
            .TryAdd<IQueryCompilationContextFactory, SalesforceQueryCompilationContextFactory>()
            .TryAdd<IQueryableMethodTranslatingExpressionVisitorFactory, SalesforceQueryableMethodTranslatingExpressionVisitorFactory>()
            .TryAdd<IShapedQueryCompilingExpressionVisitorFactory, SalesforceShapedQueryCompilingExpressionVisitorFactory>()
            .TryAdd<IQueryContextFactory, SalesforceQueryContextFactory>()
            .TryAdd<ICompiledQueryCacheKeyGenerator, SalesforceCompiledQueryCacheKeyGenerator>()
            .TryAdd<IQueryTranslationPreprocessorFactory, SalesforceQueryTranslationPreprocessorFactory>()
            .TryAdd<IDatabase, SalesforceDatabase>()
            .TryAdd<IDatabaseCreator, SalesforceDatabaseCreator>()
            .TryAdd<ITypeMappingSource, SalesforceTypeMappingSource>()
            .TryAdd<IDbContextTransactionManager, SalesforceTransactionManager>()
            .TryAdd<IDatabaseProvider, DatabaseProvider<SalesforceOptionsExtension>>()
            .TryAdd<IProviderConventionSetBuilder, SalesforceConventionSetBuilder>()
            .TryAdd<IValueGeneratorSelector, SalesforceValueGeneratorSelector>()
            .TryAdd<IModelValidator, SalesforceModelValidator>()
            .TryAdd<IEvaluatableExpressionFilterPlugin, SalesforceEvaluatableExpressionFilterPlugin>()
            .TryAdd<IEvaluatableExpressionFilter, SalesforceEvaluatableExpressionFilter>()
            .TryAdd<LoggingDefinitions, SalesforceLoggingDefinitions>()
            .TryAddCoreServices();

        services.TryAddScoped<SalesforceUpsertTracker>();
        services.TryAddScoped<SalesforceSaveOutcomeTracker>();
        services.TryAddScoped<SalesforceRecordTypeResolver>();
        services.TryAddScoped<SalesforceSearchBatch>();
        services.TryAddScoped<SalesforceBulkClientAccessor>();
        services.TryAddScoped<SalesforceSoapClientAccessor>();
        services.TryAddScoped<ISalesforceQueryExecutor, SalesforceQueryExecutor>();

        if (Config != null)
        {
            var config = Config;
            services.AddSalesforce(options =>
                {
                    var copy = CopyConfig(config);
                    options.DomainUrl = copy.DomainUrl;
                    options.ApiVersion = copy.ApiVersion;
                    options.Authentication = copy.Authentication;
                    options.Resilience = copy.Resilience;
                    options.Telemetry = copy.Telemetry;
                })
                .AddRestClient()
                .AddBulkClient()
                .AddSoapClient();

            // The client lives in EF Core's service provider: forward the application's user context, if any, so calls
            // still act as the signed-in user.
            services.TryAddScoped(sp => sp.GetRequiredService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()
                ?.ApplicationServiceProvider?.GetService<Sussman.Salesforce.Authentication.ISalesforceUserContext>()!);
        }
        else
        {
            // Resolved per context so that contexts with different clients share one internal service provider.
            services.TryAddScoped(ResolveClient);
        }
    }

    private static ISalesforceClient ResolveClient(IServiceProvider internalServiceProvider)
    {
        var options = internalServiceProvider.GetRequiredService<IDbContextOptions>();

        options.FindExtension<SalesforceOptionsExtension>()?.ValidateConnection();
        if (options.FindExtension<SalesforceOptionsExtension>()?.Client is { } client)
        {
            return client;
        }

        var applicationServiceProvider = options.FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider;

        if (options.FindExtension<SalesforceOptionsExtension>()?.FindConnectionKey(options) is { } key)
        {
            return applicationServiceProvider?.GetKeyedService<ISalesforceClient>(key)
                   ?? throw new InvalidOperationException(
                       $"No ISalesforceClient is registered for the Salesforce connection '{key}': register it with "
                       + $"services.AddKeyedSalesforce(\"{key}\", ...).AddRestClient() (with .AddBulkClient() for the Bulk API), and the context with AddDbContext so EF Core can resolve it.");
        }

        return applicationServiceProvider?.GetService<ISalesforceClient>()
               ?? throw new InvalidOperationException(
                   "No ISalesforceClient is configured for the Salesforce provider. Either pass the connection details "
                   + "with UseSalesforce(config => ...), pass a client with UseSalesforce(client), or register one with "
                   + "services.AddSalesforce().AddRestClient() (with .AddBulkClient() for the Bulk API) and register the context with "
                   + "AddDbContext so EF Core can resolve it.");
    }

    public void Validate(IDbContextOptions options)
    {
        if (Config != null && !Uri.TryCreate(Config.DomainUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException(
                $"The Salesforce DomainUrl '{Config.DomainUrl}' is not an absolute URL, e.g. https://yourdomain.my.salesforce.com.");
        }
    }

    /// <summary>
    /// UseConnection(key) only picks one of the application's connections, with its own clients. Checked per context:
    /// contexts over different connections share the internal service provider (and so <see cref="Validate"/>).
    /// </summary>
    internal void ValidateConnection()
    {
        if (UsesConnectionKey && (Config != null || Client != null))
        {
            throw new InvalidOperationException(
                "UseConnection(key) picks one of the application's connections, for UseSalesforce() without a configuration or client: "
                + "drop it, or the configuration or client passed to UseSalesforce.");
        }

        if (UsesConnectionKey && SoapClient != null)
        {
            var key = ConnectionKey != null ? $"\"{ConnectionKey}\"" : "...";
            throw new InvalidOperationException(
                $"UseConnection({key}) uses the connection's own SOAP API client, so UseSoapClient(...) would send its calls elsewhere: "
                + $"drop it, and add the SOAP client to the connection (AddKeyedSalesforce({key}, ...).AddSoapClient()).");
        }

        if (UsesConnectionKey && BulkClient != null)
        {
            var key = ConnectionKey != null ? $"\"{ConnectionKey}\"" : "...";
            throw new InvalidOperationException(
                $"UseConnection({key}) uses the connection's own Bulk API client, so UseBulkClient(...) would send bulk saves elsewhere: "
                + $"drop it, and add the bulk client to the connection (AddKeyedSalesforce({key}, ...).AddBulkClient()).");
        }
    }

    /// <summary>
    /// UseBulkApi needs a bulk client for this connection: checked when a context first queries or saves (the internal
    /// service provider, and so <see cref="Validate"/>, is shared by contexts), rather than at the first large save.
    /// </summary>
    internal void ValidateBulkClient(IDbContextOptions options)
    {
        ValidateConnection();

        if (BulkApiThreshold != null && Config == null && BulkClient == null && Client is not ISalesforceBulkClient)
        {
            if (Client is Storage.Internal.ISalesforceClientWithoutBulkApi)
            {
                // An in-memory org: smaller saves work, and one that needs a job is refused before anything is sent.
                return;
            }

            if (Client != null)
            {
                throw new InvalidOperationException(
                    "UseBulkApi() with UseSalesforce(client) needs the Bulk API client of the same connection: pass it with UseBulkClient(...).");
            }

            if (options.FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider is { } application)
            {
                var connectionKey = FindConnectionKey(options);
                if (connectionKey != null
                    ? application.GetService<IServiceProviderIsKeyedService>() is { } isKeyed && !isKeyed.IsKeyedService(typeof(ISalesforceBulkClient), connectionKey)
                    : application.GetService<IServiceProviderIsService>() is { } isService && !isService.IsService(typeof(ISalesforceBulkClient)))
                {
                    throw new InvalidOperationException(connectionKey != null
                        ? $"UseBulkApi() needs the connection's ISalesforceBulkClient: register it with services.AddKeyedSalesforce(\"{connectionKey}\", ...).AddRestClient().AddBulkClient()."
                        : "UseBulkApi() needs an ISalesforceBulkClient: register it with services.AddSalesforce().AddRestClient().AddBulkClient().");
                }
            }
        }

    }

    private static SalesforceConfig CopyConfig(SalesforceConfig config)
        => config with
        {
            Authentication = config.Authentication is null ? null : config.Authentication with { },
            Resilience = config.Resilience with { },
            Telemetry = config.Telemetry with { }
        };

    private sealed class ExtensionInfo(SalesforceOptionsExtension extension) : DbContextOptionsExtensionInfo(extension)
    {
        private new SalesforceOptionsExtension Extension => (SalesforceOptionsExtension)base.Extension;

        public override bool IsDatabaseProvider => true;

        // Never include credentials here: the log fragment is written to logs.
        public override string LogFragment
            => Extension.Config != null ? $"DomainUrl={Extension.Config.DomainUrl} " : "";

        // The explicit client is resolved per context, so only the config affects the service provider. The other
        // settings (e.g. the picklist cache's lifetime: the cache is the connection's, registered either way) are read per
        // call, so contexts that differ only in them share one; the client text comparison, which queries are compiled
        // with, is in their cache keys (SalesforceCompiledQueryCacheKeyGenerator).
        public override int GetServiceProviderHashCode()
            => Extension.Config?.GetHashCode() ?? 0;

        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other)
            => other is ExtensionInfo otherInfo && Equals(Extension.Config, otherInfo.Extension.Config);

        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo)
            => debugInfo["Salesforce:DomainUrl"] = Extension.Config?.DomainUrl
                                                   ?? (Extension.ConnectionKey != null ? $"(application connection '{Extension.ConnectionKey}')"
                                                       : Extension.ConnectionKeySelector != null ? "(application connection picked per scope)"
                                                       : "(application services)");
    }
}
