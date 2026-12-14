using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sussman.Aspire.Salesforce;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce;

namespace Microsoft.Extensions.Hosting;

/// <summary>The Salesforce EF Core integration for .NET Aspire.</summary>
public static class SalesforceDbContextAspireExtensions
{
    /// <summary>
    /// Registers <typeparamref name="TContext"/> over the Salesforce connection named <paramref name="connectionName"/>
    /// (see <see cref="SalesforceAspireExtensions.AddSalesforceClient"/>: the REST and Bulk API clients, a health check,
    /// tracing and metrics), e.g. <c>builder.AddSalesforceDbContext&lt;CrmContext&gt;("salesforce")</c>.
    /// </summary>
    /// <remarks>
    /// Contexts over another connection than the app's first (e.g. one context per org) use it beside the first one, keyed
    /// by its name (see <see cref="SalesforceAspireExtensions.AddKeyedSalesforceClient"/>).
    /// </remarks>
    /// <param name="configureSalesforce">The provider's options, e.g. <c>s =&gt; s.UseBulkApi()</c>.</param>
    /// <param name="configureDbContextOptions">The context's other options, e.g. logging.</param>
    public static IHostApplicationBuilder AddSalesforceDbContext<TContext>(
        this IHostApplicationBuilder builder,
        string connectionName,
        Action<SalesforceClientSettings>? configureSettings = null,
        Action<Sussman.EntityFrameworkCore.Salesforce.Infrastructure.SalesforceDbContextOptionsBuilder>? configureSalesforce = null,
        Action<DbContextOptionsBuilder>? configureDbContextOptions = null)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(builder);

        // The app's first connection is its default one; contexts over other connections use them by name, beside it.
        if (SalesforceAspireExtensions.IsAnotherThanTheDefault(builder.Services, connectionName))
        {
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

        builder.AddSalesforceClient(connectionName, configureSettings).AddBulkClient();
        builder.Services.AddDbContext<TContext>(options =>
        {
            options.UseSalesforce(configureSalesforce);
            configureDbContextOptions?.Invoke(options);
        });
        return builder;
    }
}
