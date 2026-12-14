using Microsoft.EntityFrameworkCore.Query;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

public class SalesforceQueryContext : QueryContext
{
    public SalesforceQueryContext(
        QueryContextDependencies dependencies,
        ISalesforceClient salesforceClient,
        ISalesforceQueryExecutor queryExecutor,
        SalesforceSearchBatch? searchBatch = null)
        : base(dependencies)
    {
        SalesforceClient = salesforceClient;
        QueryExecutor = queryExecutor;
        SearchBatch = searchBatch ?? new SalesforceSearchBatch();
    }

    /// <summary>Set while <c>context.SearchAsync(...)</c> runs several searches as one request.</summary>
    public SalesforceSearchBatch SearchBatch { get; }

    public ISalesforceClient SalesforceClient { get; }

    public ISalesforceQueryExecutor QueryExecutor { get; }
}
