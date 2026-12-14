using Microsoft.EntityFrameworkCore.Query;

namespace Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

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
