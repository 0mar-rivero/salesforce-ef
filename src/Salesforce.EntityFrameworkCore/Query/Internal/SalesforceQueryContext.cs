using Microsoft.EntityFrameworkCore.Query;
using Salesforce.Client;

namespace Salesforce.EntityFrameworkCore.Query.Internal;

public class SalesforceQueryContext : QueryContext
{
    public SalesforceQueryContext(
        QueryContextDependencies dependencies,
        ISalesforceClient salesforceClient,
        ISalesforceQueryExecutor queryExecutor,
        SalesforceSearchBatch searchBatch)
        : base(dependencies)
    {
        SalesforceClient = salesforceClient;
        QueryExecutor = queryExecutor;
        SearchBatch = searchBatch;
    }

    /// <summary>Set while <c>context.SearchAsync(...)</c> runs several searches as one request.</summary>
    public SalesforceSearchBatch SearchBatch { get; }

    public ISalesforceClient SalesforceClient { get; }

    public ISalesforceQueryExecutor QueryExecutor { get; }
}
