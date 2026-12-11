using Microsoft.EntityFrameworkCore.Query;
using Salesforce.Bulk;
using Salesforce.Rest;

namespace Salesforce.EntityFrameworkCore.Query.Internal;

public class SalesforceQueryContextFactory : IQueryContextFactory
{
    private readonly QueryContextDependencies _dependencies;
    private readonly ISalesforceClient _salesforceClient;
    private readonly ISalesforceQueryExecutor _queryExecutor;
    private readonly SalesforceSearchBatch _searchBatch;

    public SalesforceQueryContextFactory(
        QueryContextDependencies dependencies,
        ISalesforceClient salesforceClient,
        ISalesforceQueryExecutor queryExecutor,
        SalesforceSearchBatch? searchBatch = null)
    {
        _dependencies = dependencies;
        _salesforceClient = salesforceClient;
        _queryExecutor = queryExecutor;
        _searchBatch = searchBatch ?? new SalesforceSearchBatch();
    }

    public QueryContext Create() => new SalesforceQueryContext(_dependencies, _salesforceClient, _queryExecutor, _searchBatch);
}
