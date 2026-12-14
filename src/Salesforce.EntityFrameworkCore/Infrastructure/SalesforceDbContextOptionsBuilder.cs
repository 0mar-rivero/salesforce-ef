using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Salesforce.EntityFrameworkCore.Infrastructure.Internal;

namespace Salesforce.EntityFrameworkCore.Infrastructure;

/// <summary>Salesforce-specific options, configured through <c>UseSalesforce(..., options => ...)</c>.</summary>
public class SalesforceDbContextOptionsBuilder(DbContextOptionsBuilder optionsBuilder)
{
    protected virtual DbContextOptionsBuilder OptionsBuilder { get; } = optionsBuilder;

    /// <summary>
    /// Whether large saves that aren't sent as one composite graph (over 500 operations, with concurrency-checked changes
    /// or binary content, or with graphs turned off) send inserts, and updates and deletes without a concurrency token,
    /// through sObject Collections: 200 records per request instead of 25. On by default.
    /// </summary>
    /// <remarks>
    /// Each request is all-or-nothing either way; neither mode makes a save spanning several requests atomic. Saves that
    /// fit one graph are sent as one, unless <see cref="UseCompositeGraphForLargeSaves"/> is turned off. Upserts,
    /// concurrency-checked changes and replaced records use composite requests.
    /// </remarks>
    public virtual SalesforceDbContextOptionsBuilder UseSObjectCollectionsForLargeSaves(bool enabled = true)
    {
        var extension = OptionsBuilder.Options.FindExtension<SalesforceOptionsExtension>() ?? new SalesforceOptionsExtension();
        ((IDbContextOptionsBuilderInfrastructure)OptionsBuilder).AddOrUpdateExtension(extension.WithSObjectCollections(enabled));
        return this;
    }

    /// <summary>
    /// Whether saves that don't fit one composite request (25 operations) go out as Composite Graphs, which Salesforce
    /// applies all-or-nothing for up to 500 operations each. By default, a save that fits one graph is sent as one (so it's
    /// atomic) and larger ones through sObject Collections; <c>true</c> sends larger saves as several graphs too (each
    /// atomic, not together), and <c>false</c> never uses graphs.
    /// </summary>
    /// <remarks>
    /// Not in a graph by default, as Salesforce doesn't take them there or limits them: concurrency-checked updates and
    /// deletes (conditional requests), chains of more than 15 records referencing each other (a deep hierarchy of new
    /// records), binary content, and API versions before 50.0. Asked for with <c>true</c>, the first two fail the save
    /// before anything is sent. <c>UseBulkApi(n)</c> takes precedence over the default when one of its jobs would run.
    /// </remarks>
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

    /// <summary>
    /// Runs <c>ExecuteUpdate</c>/<c>ExecuteDelete</c> over at least <paramref name="minimumRecords"/> records as Bulk API
    /// 2.0 jobs instead of sObject Collections calls (200 records each): a few jobs instead of thousands of API calls.
    /// Smaller operations, and queries marked with <c>WithBulkApi()</c>, are unaffected by the threshold (the latter always
    /// use the Bulk API).
    /// </summary>
    /// <remarks>
    /// Bulk jobs take seconds to minutes (Salesforce queues them), and aren't atomic: each record succeeds or fails on its
    /// own. A failure throws <see cref="DbUpdateException"/> after the job, reporting what was changed.
    /// </remarks>
    public virtual SalesforceDbContextOptionsBuilder UseBulkApi(int minimumRecords = 10_000, Salesforce.Bulk.SalesforceBulkOptions? options = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(minimumRecords);
        var extension = OptionsBuilder.Options.FindExtension<SalesforceOptionsExtension>() ?? new SalesforceOptionsExtension();
        ((IDbContextOptionsBuilderInfrastructure)OptionsBuilder).AddOrUpdateExtension(extension.WithBulkApi(minimumRecords, options));
        return this;
    }

    /// <summary>
    /// The Bulk API client of the connection passed to <c>UseSalesforce(client)</c>, for the Bulk API features
    /// (<c>UseBulkApi</c>, <c>WithBulkApi</c>, <c>BulkInsertAsync</c>). Not needed with <c>UseSalesforce(config)</c> or clients
    /// registered with <c>AddSalesforce().AddBulkClient()</c>.
    /// </summary>
    public virtual SalesforceDbContextOptionsBuilder UseBulkClient(Salesforce.Bulk.ISalesforceBulkClient bulkClient)
    {
        ArgumentNullException.ThrowIfNull(bulkClient);
        var extension = OptionsBuilder.Options.FindExtension<SalesforceOptionsExtension>() ?? new SalesforceOptionsExtension();
        ((IDbContextOptionsBuilderInfrastructure)OptionsBuilder).AddOrUpdateExtension(extension.WithBulkClient(bulkClient));
        return this;
    }
}
