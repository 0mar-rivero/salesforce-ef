using Microsoft.EntityFrameworkCore.Query;

namespace Salesforce.EntityFrameworkCore.Query.Internal;

public class SalesforceQueryCompilationContextFactory : IQueryCompilationContextFactory
{
    private readonly QueryCompilationContextDependencies _dependencies;

    public SalesforceQueryCompilationContextFactory(QueryCompilationContextDependencies dependencies)
    {
        _dependencies = dependencies;
    }

    public QueryCompilationContext Create(bool @async)
        => new SalesforceQueryCompilationContext(_dependencies, @async);
}
