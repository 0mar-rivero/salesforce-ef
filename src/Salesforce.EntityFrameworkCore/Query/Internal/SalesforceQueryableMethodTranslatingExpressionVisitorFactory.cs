using Microsoft.EntityFrameworkCore.Query;

namespace Salesforce.EntityFrameworkCore.Query.Internal;

public class SalesforceQueryableMethodTranslatingExpressionVisitorFactory : IQueryableMethodTranslatingExpressionVisitorFactory
{
    private readonly QueryableMethodTranslatingExpressionVisitorDependencies _dependencies;

    public SalesforceQueryableMethodTranslatingExpressionVisitorFactory(
        QueryableMethodTranslatingExpressionVisitorDependencies dependencies)
    {
        _dependencies = dependencies;
    }

    public QueryableMethodTranslatingExpressionVisitor Create(QueryCompilationContext queryCompilationContext)
        => new SalesforceQueryableMethodTranslatingExpressionVisitor(_dependencies, queryCompilationContext);
}
