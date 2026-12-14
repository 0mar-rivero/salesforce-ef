using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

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

        // Checked once per context, at its first query (see SalesforceOptionsExtension.ValidateBulkClient).
        var options = dependencies.CurrentContext.Context.GetService<IDbContextOptions>();
        options.FindExtension<Infrastructure.Internal.SalesforceOptionsExtension>()?.ValidateBulkClient(options);
    }

    public QueryContext Create() => new SalesforceQueryContext(_dependencies, _salesforceClient, _queryExecutor, _searchBatch);
}
