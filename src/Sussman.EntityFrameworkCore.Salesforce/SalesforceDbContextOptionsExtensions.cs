using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;
using Sussman.Salesforce.Configuration;
using Sussman.EntityFrameworkCore.Salesforce.Infrastructure;
using Sussman.EntityFrameworkCore.Salesforce.Infrastructure.Internal;
using Sussman.EntityFrameworkCore.Salesforce;
using Sussman.Salesforce;

namespace Microsoft.EntityFrameworkCore;

public static class SalesforceDbContextOptionsExtensions
{
    /// <summary>
    /// Uses Salesforce, resolving <see cref="ISalesforceClient"/> from the application's service provider
    /// (register it with <c>services.AddSalesforceClient()</c> and the context with <c>AddDbContext</c>).
    /// </summary>
    /// <param name="salesforceOptionsAction">Salesforce-specific options, e.g. <c>o => o.UseCompositeGraphForLargeSaves()</c>.</param>
    public static DbContextOptionsBuilder UseSalesforce(
        this DbContextOptionsBuilder optionsBuilder,
        Action<SalesforceDbContextOptionsBuilder>? salesforceOptionsAction = null)
        => ApplyExtension(optionsBuilder, extension => extension, salesforceOptionsAction);

    /// <summary>Uses Salesforce with connection and authentication settings configured in code.</summary>
    /// <param name="salesforceOptionsAction">Salesforce-specific options, e.g. <c>o => o.UseCompositeGraphForLargeSaves()</c>.</param>
    public static DbContextOptionsBuilder UseSalesforce(
        this DbContextOptionsBuilder optionsBuilder,
        Action<SalesforceConfig> configure,
        Action<SalesforceDbContextOptionsBuilder>? salesforceOptionsAction = null)
    {
        ArgumentNullException.ThrowIfNull(configure);

        var config = new SalesforceConfig { DomainUrl = "", Authentication = null };
        configure(config);

        return optionsBuilder.UseSalesforce(config, salesforceOptionsAction);
    }

    /// <summary>Uses Salesforce with the given connection and authentication settings.</summary>
    /// <param name="salesforceOptionsAction">Salesforce-specific options, e.g. <c>o => o.UseCompositeGraphForLargeSaves()</c>.</param>
    public static DbContextOptionsBuilder UseSalesforce(
        this DbContextOptionsBuilder optionsBuilder,
        SalesforceConfig config,
        Action<SalesforceDbContextOptionsBuilder>? salesforceOptionsAction = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(config.DomainUrl, $"{nameof(config)}.{nameof(SalesforceConfig.DomainUrl)}");

        return ApplyExtension(optionsBuilder, extension => extension.WithConfig(config), salesforceOptionsAction);
    }

    /// <summary>Uses Salesforce through the given client, e.g. one with a custom authentication handler.</summary>
    /// <param name="salesforceOptionsAction">Salesforce-specific options, e.g. <c>o => o.UseCompositeGraphForLargeSaves()</c>.</param>
    public static DbContextOptionsBuilder UseSalesforce(
        this DbContextOptionsBuilder optionsBuilder,
        ISalesforceClient client,
        Action<SalesforceDbContextOptionsBuilder>? salesforceOptionsAction = null)
    {
        ArgumentNullException.ThrowIfNull(client);

        return ApplyExtension(optionsBuilder, extension => extension.WithClient(client), salesforceOptionsAction);
    }

    /// <inheritdoc cref="UseSalesforce(DbContextOptionsBuilder, Action{SalesforceDbContextOptionsBuilder})" />
    public static DbContextOptionsBuilder<TContext> UseSalesforce<TContext>(
        this DbContextOptionsBuilder<TContext> optionsBuilder,
        Action<SalesforceDbContextOptionsBuilder>? salesforceOptionsAction = null)
        where TContext : DbContext
        => (DbContextOptionsBuilder<TContext>)UseSalesforce((DbContextOptionsBuilder)optionsBuilder, salesforceOptionsAction);

    /// <inheritdoc cref="UseSalesforce(DbContextOptionsBuilder, Action{SalesforceConfig}, Action{SalesforceDbContextOptionsBuilder})" />
    public static DbContextOptionsBuilder<TContext> UseSalesforce<TContext>(
        this DbContextOptionsBuilder<TContext> optionsBuilder,
        Action<SalesforceConfig> configure,
        Action<SalesforceDbContextOptionsBuilder>? salesforceOptionsAction = null)
        where TContext : DbContext
        => (DbContextOptionsBuilder<TContext>)UseSalesforce((DbContextOptionsBuilder)optionsBuilder, configure, salesforceOptionsAction);

    /// <inheritdoc cref="UseSalesforce(DbContextOptionsBuilder, SalesforceConfig, Action{SalesforceDbContextOptionsBuilder})" />
    public static DbContextOptionsBuilder<TContext> UseSalesforce<TContext>(
        this DbContextOptionsBuilder<TContext> optionsBuilder,
        SalesforceConfig config,
        Action<SalesforceDbContextOptionsBuilder>? salesforceOptionsAction = null)
        where TContext : DbContext
        => (DbContextOptionsBuilder<TContext>)UseSalesforce((DbContextOptionsBuilder)optionsBuilder, config, salesforceOptionsAction);

    /// <inheritdoc cref="UseSalesforce(DbContextOptionsBuilder, ISalesforceClient, Action{SalesforceDbContextOptionsBuilder})" />
    public static DbContextOptionsBuilder<TContext> UseSalesforce<TContext>(
        this DbContextOptionsBuilder<TContext> optionsBuilder,
        ISalesforceClient client,
        Action<SalesforceDbContextOptionsBuilder>? salesforceOptionsAction = null)
        where TContext : DbContext
        => (DbContextOptionsBuilder<TContext>)UseSalesforce((DbContextOptionsBuilder)optionsBuilder, client, salesforceOptionsAction);

    private static DbContextOptionsBuilder ApplyExtension(
        DbContextOptionsBuilder optionsBuilder,
        Func<SalesforceOptionsExtension, SalesforceOptionsExtension> configure,
        Action<SalesforceDbContextOptionsBuilder>? salesforceOptionsAction)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);

        var extension = optionsBuilder.Options.FindExtension<SalesforceOptionsExtension>() ?? new SalesforceOptionsExtension();
        ((IDbContextOptionsBuilderInfrastructure)optionsBuilder).AddOrUpdateExtension(configure(extension));

        // Polymorphic lookups (task.What = opportunity) are written to their foreign key when saving.
        var interceptors = optionsBuilder.Options.FindExtension<CoreOptionsExtension>()?.Interceptors ?? [];
        if (!interceptors.Contains(Sussman.EntityFrameworkCore.Salesforce.Storage.Internal.SalesforcePolymorphicSaveInterceptor.Instance))
        {
            optionsBuilder.AddInterceptors(Sussman.EntityFrameworkCore.Salesforce.Storage.Internal.SalesforcePolymorphicSaveInterceptor.Instance);
        }

        salesforceOptionsAction?.Invoke(new SalesforceDbContextOptionsBuilder(optionsBuilder));

        return optionsBuilder;
    }
}
