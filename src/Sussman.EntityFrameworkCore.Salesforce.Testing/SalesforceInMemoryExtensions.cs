using Microsoft.EntityFrameworkCore;
using Sussman.EntityFrameworkCore.Salesforce.Infrastructure;
using Sussman.EntityFrameworkCore.Salesforce.Query.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Testing;

namespace Microsoft.EntityFrameworkCore;

/// <summary>Configures a context over an <see cref="InMemorySalesforceOrg"/>.</summary>
public static class SalesforceInMemoryExtensions
{
    /// <summary>
    /// Uses the Salesforce provider over the in-memory <paramref name="org"/>: queries and saves run against its records,
    /// e.g. <c>new DbContextOptionsBuilder&lt;CrmContext&gt;().UseSalesforceInMemory(org).Options</c>, or in a test host's
    /// <c>AddDbContext&lt;CrmContext&gt;(o =&gt; o.UseSalesforceInMemory(org))</c>.
    /// </summary>
    /// <remarks>
    /// Raw SOQL (<c>FromSoql</c>), search, the Bulk API and the org's metadata (<c>ValidateSalesforceModelAsync</c>) aren't
    /// available in memory: they fail with a <see cref="NotSupportedException"/> saying so.
    /// </remarks>
    public static DbContextOptionsBuilder UseSalesforceInMemory(
        this DbContextOptionsBuilder optionsBuilder, InMemorySalesforceOrg org, Action<SalesforceDbContextOptionsBuilder>? salesforceOptionsAction = null)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);
        ArgumentNullException.ThrowIfNull(org);

        return optionsBuilder
            .UseSalesforce(org.Client, salesforceOptionsAction)
            .ReplaceService<ISalesforceQueryExecutor, InMemoryQueryExecutor>();
    }

    /// <inheritdoc cref="UseSalesforceInMemory(DbContextOptionsBuilder, InMemorySalesforceOrg, Action{SalesforceDbContextOptionsBuilder})"/>
    public static DbContextOptionsBuilder<TContext> UseSalesforceInMemory<TContext>(
        this DbContextOptionsBuilder<TContext> optionsBuilder, InMemorySalesforceOrg org, Action<SalesforceDbContextOptionsBuilder>? salesforceOptionsAction = null)
        where TContext : DbContext
        => (DbContextOptionsBuilder<TContext>)UseSalesforceInMemory((DbContextOptionsBuilder)optionsBuilder, org, salesforceOptionsAction);
}
