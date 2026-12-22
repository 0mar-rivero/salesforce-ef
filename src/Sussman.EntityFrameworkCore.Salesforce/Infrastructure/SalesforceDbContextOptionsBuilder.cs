using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Sussman.EntityFrameworkCore.Salesforce.Infrastructure.Internal;

namespace Sussman.EntityFrameworkCore.Salesforce.Infrastructure;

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
    /// fit one graph are sent as one, unless <see cref="UseCompositeGraphs"/> turns graphs off. Upserts,
    /// concurrency-checked changes and replaced records use composite requests.
    /// </remarks>
    public virtual SalesforceDbContextOptionsBuilder UseSObjectCollections(bool enabled = true)
        => Update(extension => extension.WithSObjectCollections(enabled));

    /// <summary>
    /// Uses the application's Salesforce connection registered under <paramref name="key"/>
    /// (<c>services.AddKeyedSalesforce(key, ...).AddRestClient()</c>), e.g. one context per org:
    /// <c>AddDbContext&lt;EuContext&gt;(o =&gt; o.UseSalesforce(s =&gt; s.UseConnection("eu")))</c>. Its bulk client is the
    /// connection's too.
    /// </summary>
    public virtual SalesforceDbContextOptionsBuilder UseConnection(object key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return Update(extension => extension.WithConnectionKey(key));
    }

    /// <summary>
    /// Uses the application's Salesforce connection whose key <paramref name="selectKey"/> picks for each context, from the
    /// context's application services (the request's scope), e.g. the tenant's in a multi-tenant app:
    /// <c>o.UseSalesforce(s =&gt; s.UseConnection(sp =&gt; sp.GetRequiredService&lt;ITenant&gt;().Id))</c>, with the tenants'
    /// connections registered by key (<c>AddKeyedSalesforce</c>) or created on first use (<c>AddSalesforceConnections</c>).
    /// </summary>
    /// <remarks>
    /// Register the context with <c>AddDbContext</c> (scoped options: each context gets its scope's services). A pooled
    /// context's options are shared, and resolve the key from the root services: use a factory per tenant instead.
    /// </remarks>
    public virtual SalesforceDbContextOptionsBuilder UseConnection(Func<IServiceProvider, object> selectKey)
    {
        ArgumentNullException.ThrowIfNull(selectKey);
        return Update(extension => extension.WithConnectionKeySelector(selectKey));
    }

    /// <summary>
    /// Keeps the picklist values <c>GetPicklistAsync</c>/<c>GetPicklistsAsync</c> read for <paramref name="lifetime"/>, in
    /// this process's memory, e.g. for forms that read them on every request:
    /// <c>o.UseSalesforce(..., s =&gt; s.CachePicklists(TimeSpan.FromMinutes(10)))</c>. Off by default: each call reads the org.
    /// </summary>
    /// <remarks>
    /// The cache is the connection's (<c>SalesforcePicklistCache</c>, a singleton of each connection's services: tenants
    /// never share entries), by org, API version, user, object and record type. Concurrent reads of the same values make one
    /// request. Picklists change when an admin edits them: clear the cache (<c>SalesforcePicklistCache.Clear()</c>) or
    /// rely on the lifetime. Clients that don't cache (an in-memory org) read the values each time.
    /// <para>
    /// The user in the key is the client's <c>UserContext</c> (<c>ISalesforceUserContext</c>: its own token, else its
    /// username), or the configured user without one. A client passed to <c>UseSalesforce(client)</c> whose
    /// <c>HttpClient</c> authenticates per user some other way (its own handler) must not cache, or must have a cache per
    /// user (<c>SalesforceClient.PicklistCache</c>); one built by hand with neither a user context nor a cache set reads each time.
    /// </para>
    /// </remarks>
    public virtual SalesforceDbContextOptionsBuilder CachePicklists(TimeSpan lifetime)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lifetime, TimeSpan.Zero);
        return Update(extension => extension.WithPicklistCacheLifetime(lifetime));
    }

    /// <summary>
    /// Lets the provider compare and sort text on the client as Salesforce does, where it otherwise refuses a query
    /// because SOQL can't compare it there: a child relationship read twice with different filters on text or in different
    /// orders of text (<c>new { All = a.Contacts.Count(), Smiths = a.Contacts.Count(c =&gt; c.LastName == "Smith") }</c>),
    /// children compared with the enclosing row's text (<c>a.Contacts.Count(c =&gt; c.LastName == a.Name)</c>), and a
    /// condition over a page of distinct values (<c>Select(a =&gt; a.Industry).Distinct().Take(5).Any(i =&gt; i == "Tech")</c>).
    /// Off by default: those queries fail translation, saying why.
    /// </summary>
    /// <remarks>
    /// The client evaluates <c>==</c>, <c>!=</c>, <c>Equals</c> and <c>Contains</c> of a list (SOQL's <c>=</c>, <c>!=</c>
    /// and <c>IN</c>), and <c>StartsWith</c>, <c>EndsWith</c> and <c>Contains</c> of text (SOQL's <c>LIKE</c>), with
    /// Salesforce's null semantics: a null equals only a null, and a <c>LIKE</c> of a null is false. Text ranges
    /// (<c>string.Compare</c>, <c>CompareTo</c>) and orderings follow the order Salesforce sorts text in, checked in an
    /// <c>en_US</c> org: ASCII first (the space, punctuation in the Unicode Collation Algorithm's order, digits, then letters
    /// ignoring their case), then other characters by code point, a null first. Orgs in other locales may sort otherwise
    /// (not checked), which is why this is an option. Ranges of picklists (which Salesforce evaluates inconsistently) and of
    /// Ids stay refused; a string picklist whose values the model lists sorts in their order. Ids (keys, foreign keys, and fields named
    /// like Salesforce's reference fields, ending in <c>Id</c>) are compared as Salesforce matches them, an 18-character Id
    /// as the 15-character one its suffix encodes the case of, and picklists mapped to enums by their values. Text is
    /// compared as Salesforce compares it (checked in an org): both sides uppercased with Unicode's full case mapping, as
    /// Java's <c>toUpperCase(Locale.ROOT)</c> does, so <c>Straße</c> equals <c>STRASSE</c>, <c>Kılıç</c> equals
    /// <c>KILIÇ</c> and <c>ﬁsh</c> equals <c>FISH</c>, while accents differ (<c>René</c> isn't <c>Rene</c>), as do
    /// <c>istanbul</c> and <c>İstanbul</c>; no <see cref="StringComparison"/> does that. A compiled query
    /// (<c>EF.CompileQuery</c>) runs only on contexts with the setting it was compiled for.
    /// </remarks>
    public virtual SalesforceDbContextOptionsBuilder CompareTextOnClient(bool enabled = true)
        => Update(extension => extension.WithTextComparedOnClient(enabled));

    private SalesforceDbContextOptionsBuilder Update(Func<SalesforceOptionsExtension, SalesforceOptionsExtension> update)
    {
        var extension = OptionsBuilder.Options.FindExtension<SalesforceOptionsExtension>() ?? new SalesforceOptionsExtension();
        ((IDbContextOptionsBuilderInfrastructure)OptionsBuilder).AddOrUpdateExtension(update(extension));
        return this;
    }

    /// <summary>
    /// When saves that don't fit one composite request (25 operations) go out as Composite Graphs, which Salesforce applies
    /// all-or-nothing for up to 500 operations each. By default (<see cref="SalesforceCompositeGraphUsage.WhenSaveFits"/>), a
    /// save that fits one graph is sent as one (so it's atomic) and larger ones through sObject Collections;
    /// <see cref="SalesforceCompositeGraphUsage.Always"/> sends larger saves as several graphs too (each atomic, not
    /// together), and <see cref="SalesforceCompositeGraphUsage.Never"/> doesn't use graphs.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Not in a graph by default, as Salesforce doesn't take them there or limits them: concurrency-checked updates and
    /// deletes (conditional requests), chains of more than 15 records referencing each other (a deep hierarchy of new
    /// records), binary content, and API versions before 50.0. With <see cref="SalesforceCompositeGraphUsage.Always"/>, the
    /// first two fail the save before anything is sent. <c>UseBulkApi(n)</c> takes precedence over the default when one of
    /// its jobs would run.
    /// </para>
    /// <para>
    /// Store-generated values (e.g. <c>LastModifiedDate</c>) are read back after the graph commits, in separate
    /// requests. Requires API version 50.0 or later.
    /// </para>
    /// </remarks>
    public virtual SalesforceDbContextOptionsBuilder UseCompositeGraphs(SalesforceCompositeGraphUsage usage)
        => Enum.IsDefined(usage)
            ? Update(extension => extension.WithCompositeGraphs(usage))
            : throw new ArgumentOutOfRangeException(nameof(usage), usage, "Pass one of SalesforceCompositeGraphUsage's values.");

    /// <summary>
    /// Saves binary (<c>byte[]</c>) content of at least <paramref name="minimumBytes"/> in multipart requests of its own
    /// (a ContentVersion's <c>VersionData</c>, an Attachment's <c>Body</c>) instead of as base64 inside composite requests:
    /// the file is sent as it is (a third smaller, files up to 2 GB instead of what fits in a JSON request).
    /// </summary>
    /// <remarks>
    /// Each such record is saved in a request of its own, so a save with one isn't atomic as a whole: the records before
    /// it may be saved when it fails. Records with more than one binary property set, upserts, replaced records and
    /// concurrency-checked updates stay in composite requests. A ContentVersion's content can't be replaced: add a new
    /// ContentVersion of its ContentDocumentId.
    /// </remarks>
    public virtual SalesforceDbContextOptionsBuilder UseMultipartUploadsForBinaryContent(int minimumBytes = 1024 * 1024)
    {
        // An empty file isn't a file to Salesforce: empty content stays in composite requests.
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(minimumBytes);
        var extension = OptionsBuilder.Options.FindExtension<SalesforceOptionsExtension>() ?? new SalesforceOptionsExtension();
        ((IDbContextOptionsBuilderInfrastructure)OptionsBuilder).AddOrUpdateExtension(extension.WithMultipartBinaryThreshold(minimumBytes));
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
    public virtual SalesforceDbContextOptionsBuilder UseBulkApi(int minimumRecords = 10_000, Sussman.Salesforce.Bulk.SalesforceBulkOptions? options = null)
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
    public virtual SalesforceDbContextOptionsBuilder UseBulkClient(Sussman.Salesforce.Bulk.ISalesforceBulkClient bulkClient)
    {
        ArgumentNullException.ThrowIfNull(bulkClient);
        var extension = OptionsBuilder.Options.FindExtension<SalesforceOptionsExtension>() ?? new SalesforceOptionsExtension();
        ((IDbContextOptionsBuilderInfrastructure)OptionsBuilder).AddOrUpdateExtension(extension.WithBulkClient(bulkClient));
        return this;
    }

    /// <summary>
    /// The SOAP API client of the connection passed to <c>UseSalesforce(client)</c>, for the features the REST API lacks
    /// (<c>ConvertLeadAsync</c>, <c>MergeAsync</c>, <c>UndeleteAsync</c>, <c>FindDuplicatesAsync</c>). Not needed with
    /// <c>UseSalesforce(config)</c> or clients registered with <c>AddSalesforce().AddSoapClient()</c>.
    /// </summary>
    public virtual SalesforceDbContextOptionsBuilder UseSoapClient(Sussman.Salesforce.Soap.ISalesforceSoapClient soapClient)
    {
        ArgumentNullException.ThrowIfNull(soapClient);
        var extension = OptionsBuilder.Options.FindExtension<SalesforceOptionsExtension>() ?? new SalesforceOptionsExtension();
        ((IDbContextOptionsBuilderInfrastructure)OptionsBuilder).AddOrUpdateExtension(extension.WithSoapClient(soapClient));
        return this;
    }
}
