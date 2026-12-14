using Microsoft.EntityFrameworkCore.Query;

namespace Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

public class SalesforceQueryCompilationContext : QueryCompilationContext
{
    public SalesforceQueryCompilationContext(
        QueryCompilationContextDependencies dependencies,
        bool @async)
        : base(dependencies, @async)
    {
    }
}
