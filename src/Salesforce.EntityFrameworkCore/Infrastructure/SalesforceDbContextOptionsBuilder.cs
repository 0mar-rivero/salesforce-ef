using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Salesforce.EntityFrameworkCore.Infrastructure.Internal;

namespace Salesforce.EntityFrameworkCore.Infrastructure;

/// <summary>Salesforce-specific options, configured through <c>UseSalesforce(..., options => ...)</c>.</summary>
public class SalesforceDbContextOptionsBuilder(DbContextOptionsBuilder optionsBuilder)
{
    protected virtual DbContextOptionsBuilder OptionsBuilder { get; } = optionsBuilder;

    /// <summary>
    /// Saves changes that don't fit one composite request (25 operations) as a Composite Graph, which Salesforce applies
    /// all-or-nothing for up to 500 operations. Without it, such saves are split into several composite requests that
    /// are each all-or-nothing, but not together.
    /// </summary>
    /// <remarks>
    /// Store-generated values (e.g. <c>LastModifiedDate</c>) are read back after the graph commits, in separate
    /// requests. Requires API version 50.0 or later.
    /// </remarks>
    public virtual SalesforceDbContextOptionsBuilder UseCompositeGraphForLargeSaves(bool enabled = true)
    {
        var extension = OptionsBuilder.Options.FindExtension<SalesforceOptionsExtension>() ?? new SalesforceOptionsExtension();
        ((IDbContextOptionsBuilderInfrastructure)OptionsBuilder).AddOrUpdateExtension(extension.WithCompositeGraph(enabled));
        return this;
    }
}
