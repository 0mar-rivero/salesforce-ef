using Microsoft.EntityFrameworkCore.Query;
using Salesforce.Client;

namespace Salesforce.EntityFrameworkCore.Query.Internal;

public class SalesforceQueryContextFactory : IQueryContextFactory
{
    private readonly QueryContextDependencies _dependencies;
    private readonly ISalesforceClient _salesforceClient;

    public SalesforceQueryContextFactory(
        QueryContextDependencies dependencies,
        ISalesforceClient salesforceClient)
    {
        _dependencies = dependencies;
        _salesforceClient = salesforceClient;
    }

    public QueryContext Create() => new SalesforceQueryContext(_dependencies, _salesforceClient);
}
