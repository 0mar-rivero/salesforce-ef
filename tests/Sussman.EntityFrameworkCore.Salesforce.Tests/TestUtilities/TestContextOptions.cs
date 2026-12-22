using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Sussman.EntityFrameworkCore.Salesforce.Infrastructure;
using Sussman.EntityFrameworkCore.Salesforce.Testing;
using Sussman.Salesforce.Configuration;
using Sussman.Salesforce.Rest;

// The tests' namespaces (Sussman.EntityFrameworkCore.Salesforce.Tests, .Query, ...) are inside this one, so their calls
// to UseSalesforce/UseSalesforceInMemory bind to these methods before the provider's (C# looks for extension methods in
// the enclosing namespaces before the imported ones).
namespace Sussman.EntityFrameworkCore.Salesforce;

/// <summary>
/// The provider's <c>UseSalesforce</c>/<c>UseSalesforceInMemory</c> for the test contexts, which also ignore EF Core's
/// <see cref="CoreEventId.ManyServiceProvidersCreatedWarning"/>. EF Core throws it in whichever context builds the 21st
/// internal service provider of the process, and the suite's contexts with their own services (ReplaceService, LogTo,
/// compiled models, ...) are about that many, so a test would otherwise fail or pass depending on the order the tests
/// run in. That one-provider-per-client isn't happening is tested on its own (SalesforceProviderTests).
/// </summary>
internal static class TestContextOptions
{
    private static TBuilder Tolerant<TBuilder>(TBuilder builder)
        where TBuilder : DbContextOptionsBuilder
    {
        IgnoreManyServiceProviders(builder);
        return builder;
    }

    /// <summary>
    /// The same for a context that isn't configured with these methods: another provider's, or one registered by the Aspire
    /// integration (<c>configureDbContextOptions</c>), whose sharing of one provider SalesforceKeyedConnectionTests tests.
    /// </summary>
    public static void IgnoreManyServiceProviders(DbContextOptionsBuilder builder)
        => builder.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));

    public static DbContextOptionsBuilder UseSalesforce(
        this DbContextOptionsBuilder optionsBuilder, Action<SalesforceDbContextOptionsBuilder>? salesforceOptionsAction = null)
        => Tolerant(SalesforceDbContextOptionsExtensions.UseSalesforce(optionsBuilder, salesforceOptionsAction));

    public static DbContextOptionsBuilder UseSalesforce(
        this DbContextOptionsBuilder optionsBuilder, Action<SalesforceConfig> configure, Action<SalesforceDbContextOptionsBuilder>? salesforceOptionsAction = null)
        => Tolerant(SalesforceDbContextOptionsExtensions.UseSalesforce(optionsBuilder, configure, salesforceOptionsAction));

    public static DbContextOptionsBuilder UseSalesforce(
        this DbContextOptionsBuilder optionsBuilder, SalesforceConfig config, Action<SalesforceDbContextOptionsBuilder>? salesforceOptionsAction = null)
        => Tolerant(SalesforceDbContextOptionsExtensions.UseSalesforce(optionsBuilder, config, salesforceOptionsAction));

    public static DbContextOptionsBuilder UseSalesforce(
        this DbContextOptionsBuilder optionsBuilder, ISalesforceClient client, Action<SalesforceDbContextOptionsBuilder>? salesforceOptionsAction = null)
        => Tolerant(SalesforceDbContextOptionsExtensions.UseSalesforce(optionsBuilder, client, salesforceOptionsAction));

    public static DbContextOptionsBuilder<TContext> UseSalesforce<TContext>(
        this DbContextOptionsBuilder<TContext> optionsBuilder, Action<SalesforceDbContextOptionsBuilder>? salesforceOptionsAction = null)
        where TContext : DbContext
        => Tolerant(SalesforceDbContextOptionsExtensions.UseSalesforce(optionsBuilder, salesforceOptionsAction));

    public static DbContextOptionsBuilder<TContext> UseSalesforce<TContext>(
        this DbContextOptionsBuilder<TContext> optionsBuilder, Action<SalesforceConfig> configure, Action<SalesforceDbContextOptionsBuilder>? salesforceOptionsAction = null)
        where TContext : DbContext
        => Tolerant(SalesforceDbContextOptionsExtensions.UseSalesforce(optionsBuilder, configure, salesforceOptionsAction));

    public static DbContextOptionsBuilder<TContext> UseSalesforce<TContext>(
        this DbContextOptionsBuilder<TContext> optionsBuilder, SalesforceConfig config, Action<SalesforceDbContextOptionsBuilder>? salesforceOptionsAction = null)
        where TContext : DbContext
        => Tolerant(SalesforceDbContextOptionsExtensions.UseSalesforce(optionsBuilder, config, salesforceOptionsAction));

    public static DbContextOptionsBuilder<TContext> UseSalesforce<TContext>(
        this DbContextOptionsBuilder<TContext> optionsBuilder, ISalesforceClient client, Action<SalesforceDbContextOptionsBuilder>? salesforceOptionsAction = null)
        where TContext : DbContext
        => Tolerant(SalesforceDbContextOptionsExtensions.UseSalesforce(optionsBuilder, client, salesforceOptionsAction));

    public static DbContextOptionsBuilder UseSalesforceInMemory(
        this DbContextOptionsBuilder optionsBuilder, InMemorySalesforceOrg org, Action<SalesforceDbContextOptionsBuilder>? salesforceOptionsAction = null)
        => Tolerant(SalesforceInMemoryExtensions.UseSalesforceInMemory(optionsBuilder, org, salesforceOptionsAction));

    public static DbContextOptionsBuilder<TContext> UseSalesforceInMemory<TContext>(
        this DbContextOptionsBuilder<TContext> optionsBuilder, InMemorySalesforceOrg org, Action<SalesforceDbContextOptionsBuilder>? salesforceOptionsAction = null)
        where TContext : DbContext
        => Tolerant(SalesforceInMemoryExtensions.UseSalesforceInMemory(optionsBuilder, org, salesforceOptionsAction));
}
