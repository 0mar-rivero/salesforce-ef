using Microsoft.EntityFrameworkCore.Query;
using Salesforce.Client;

namespace Salesforce.EntityFrameworkCore.Query.Internal;

public class SalesforceQueryContextFactory : IQueryContextFactory
{
    private readonly QueryContextDependencies _dependencies;
    private readonly ISalesforceClient _salesforceClient;
    private readonly ISalesforceQueryExecutor _queryExecutor;

    public SalesforceQueryContextFactory(
        QueryContextDependencies dependencies,
        ISalesforceClient salesforceClient,
        ISalesforceQueryExecutor queryExecutor)
    {
        _dependencies = dependencies;
        _salesforceClient = salesforceClient;
        _queryExecutor = queryExecutor;
    }

    public QueryContext Create() => new SalesforceQueryContext(_dependencies, _salesforceClient, _queryExecutor);
}
