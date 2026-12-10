using Microsoft.EntityFrameworkCore.Query;
using Salesforce.Client;

namespace Salesforce.EntityFrameworkCore.Query.Internal;

public class SalesforceQueryContext : QueryContext
{
    public SalesforceQueryContext(
        QueryContextDependencies dependencies,
        ISalesforceClient salesforceClient,
        ISalesforceQueryExecutor queryExecutor)
        : base(dependencies)
    {
        SalesforceClient = salesforceClient;
        QueryExecutor = queryExecutor;
    }

    public ISalesforceClient SalesforceClient { get; }

    public ISalesforceQueryExecutor QueryExecutor { get; }
}
