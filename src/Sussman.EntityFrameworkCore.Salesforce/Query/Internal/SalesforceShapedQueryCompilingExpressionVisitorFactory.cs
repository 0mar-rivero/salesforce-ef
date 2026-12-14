using Microsoft.EntityFrameworkCore.Query;

namespace Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

public class SalesforceShapedQueryCompilingExpressionVisitorFactory : IShapedQueryCompilingExpressionVisitorFactory
{
    private readonly ShapedQueryCompilingExpressionVisitorDependencies _dependencies;

    public SalesforceShapedQueryCompilingExpressionVisitorFactory(
        ShapedQueryCompilingExpressionVisitorDependencies dependencies)
    {
        _dependencies = dependencies;
    }

    public ShapedQueryCompilingExpressionVisitor Create(QueryCompilationContext queryCompilationContext)
        => new SalesforceShapedQueryCompilingExpressionVisitor(_dependencies, queryCompilationContext);
}
