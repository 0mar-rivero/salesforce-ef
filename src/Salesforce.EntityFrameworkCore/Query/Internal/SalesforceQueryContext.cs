using Microsoft.EntityFrameworkCore.Query;
using Salesforce.Client;

namespace Salesforce.EntityFrameworkCore.Query.Internal;

public class SalesforceQueryContext : QueryContext
{
    public SalesforceQueryContext(
        QueryContextDependencies dependencies,
        ISalesforceClient salesforceClient)
        : base(dependencies)
    {
        SalesforceClient = salesforceClient;
    }

    public ISalesforceClient SalesforceClient { get; }
}
