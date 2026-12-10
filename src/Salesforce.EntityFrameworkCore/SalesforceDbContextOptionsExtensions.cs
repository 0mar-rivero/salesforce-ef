using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Salesforce.Client;
using Salesforce.Client.Configuration;
using Salesforce.EntityFrameworkCore.Infrastructure.Internal;

namespace Salesforce.EntityFrameworkCore;

public static class SalesforceDbContextOptionsExtensions
{
    /// <summary>
    /// Uses Salesforce, resolving <see cref="ISalesforceClient"/> from the application's service provider
    /// (register it with <c>services.AddSalesforceClient()</c> and the context with <c>AddDbContext</c>).
    /// </summary>
    public static DbContextOptionsBuilder UseSalesforce(this DbContextOptionsBuilder optionsBuilder)
        => ApplyExtension(optionsBuilder, extension => extension);

    /// <summary>Uses Salesforce with connection and authentication settings configured in code.</summary>
    public static DbContextOptionsBuilder UseSalesforce(this DbContextOptionsBuilder optionsBuilder, Action<SalesforceConfig> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        var config = new SalesforceConfig { DomainUrl = "", Authentication = null };
        configure(config);

        return optionsBuilder.UseSalesforce(config);
    }

    /// <summary>Uses Salesforce with the given connection and authentication settings.</summary>
    public static DbContextOptionsBuilder UseSalesforce(this DbContextOptionsBuilder optionsBuilder, SalesforceConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(config.DomainUrl, $"{nameof(config)}.{nameof(SalesforceConfig.DomainUrl)}");

        return ApplyExtension(optionsBuilder, extension => extension.WithConfig(config));
    }

    /// <summary>Uses Salesforce through the given client, e.g. one with a custom authentication handler.</summary>
    public static DbContextOptionsBuilder UseSalesforce(this DbContextOptionsBuilder optionsBuilder, ISalesforceClient client)
    {
        ArgumentNullException.ThrowIfNull(client);

        return ApplyExtension(optionsBuilder, extension => extension.WithClient(client));
    }

    /// <inheritdoc cref="UseSalesforce(DbContextOptionsBuilder)" />
    public static DbContextOptionsBuilder<TContext> UseSalesforce<TContext>(this DbContextOptionsBuilder<TContext> optionsBuilder)
        where TContext : DbContext
        => (DbContextOptionsBuilder<TContext>)UseSalesforce((DbContextOptionsBuilder)optionsBuilder);

    /// <inheritdoc cref="UseSalesforce(DbContextOptionsBuilder, Action{SalesforceConfig})" />
    public static DbContextOptionsBuilder<TContext> UseSalesforce<TContext>(
        this DbContextOptionsBuilder<TContext> optionsBuilder, Action<SalesforceConfig> configure)
        where TContext : DbContext
        => (DbContextOptionsBuilder<TContext>)UseSalesforce((DbContextOptionsBuilder)optionsBuilder, configure);

    /// <inheritdoc cref="UseSalesforce(DbContextOptionsBuilder, SalesforceConfig)" />
    public static DbContextOptionsBuilder<TContext> UseSalesforce<TContext>(
        this DbContextOptionsBuilder<TContext> optionsBuilder, SalesforceConfig config)
        where TContext : DbContext
        => (DbContextOptionsBuilder<TContext>)UseSalesforce((DbContextOptionsBuilder)optionsBuilder, config);

    /// <inheritdoc cref="UseSalesforce(DbContextOptionsBuilder, ISalesforceClient)" />
    public static DbContextOptionsBuilder<TContext> UseSalesforce<TContext>(
        this DbContextOptionsBuilder<TContext> optionsBuilder, ISalesforceClient client)
        where TContext : DbContext
        => (DbContextOptionsBuilder<TContext>)UseSalesforce((DbContextOptionsBuilder)optionsBuilder, client);

    private static DbContextOptionsBuilder ApplyExtension(
        DbContextOptionsBuilder optionsBuilder,
        Func<SalesforceOptionsExtension, SalesforceOptionsExtension> configure)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);

        var extension = optionsBuilder.Options.FindExtension<SalesforceOptionsExtension>() ?? new SalesforceOptionsExtension();
        ((IDbContextOptionsBuilderInfrastructure)optionsBuilder).AddOrUpdateExtension(configure(extension));

        return optionsBuilder;
    }
}
