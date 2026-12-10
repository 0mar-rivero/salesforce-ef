using Microsoft.EntityFrameworkCore.Query;

namespace Salesforce.EntityFrameworkCore.Query.Internal;

/// <summary>Enables <c>EF.Constant(...)</c>: the value is inlined into the SOQL text instead of being a parameter.</summary>
public class SalesforceQueryTranslationPreprocessor(
    QueryTranslationPreprocessorDependencies dependencies,
    QueryCompilationContext queryCompilationContext)
    : QueryTranslationPreprocessor(dependencies, queryCompilationContext)
{
    // Every value is inlined as an escaped literal anyway, so a constant changes only the compiled-query cache key.
    protected override bool IsEfConstantSupported => true;
}

public class SalesforceQueryTranslationPreprocessorFactory(QueryTranslationPreprocessorDependencies dependencies)
    : IQueryTranslationPreprocessorFactory
{
    public virtual QueryTranslationPreprocessor Create(QueryCompilationContext queryCompilationContext)
        => new SalesforceQueryTranslationPreprocessor(dependencies, queryCompilationContext);
}
