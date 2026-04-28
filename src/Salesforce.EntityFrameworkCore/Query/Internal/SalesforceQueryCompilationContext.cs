using Microsoft.EntityFrameworkCore.Query;

namespace Salesforce.EntityFrameworkCore.Query.Internal;

public class SalesforceQueryCompilationContext : QueryCompilationContext
{
    public SalesforceQueryCompilationContext(
        QueryCompilationContextDependencies dependencies,
        bool @async)
        : base(dependencies, @async)
    {
    }
}
