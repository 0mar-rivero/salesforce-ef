using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Sussman.EntityFrameworkCore.Salesforce.Infrastructure.Internal;

namespace Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

/// <summary>
/// Compiled queries' cache keys, with the context's options that change how a query is compiled: the client text
/// comparison (<c>CompareTextOnClient</c>), so contexts with and without it, which share the internal service provider
/// (and its query cache), don't share their queries.
/// </summary>
public class SalesforceCompiledQueryCacheKeyGenerator(CompiledQueryCacheKeyGeneratorDependencies dependencies, IDbContextOptions contextOptions)
    : CompiledQueryCacheKeyGenerator(dependencies)
{
    public override object GenerateCacheKey(System.Linq.Expressions.Expression query, bool async)
        => new SalesforceCompiledQueryCacheKey(GenerateCacheKeyCore(query, async), SalesforceOptionsExtension.ClientTextComparisonOf(contextOptions));

    private readonly record struct SalesforceCompiledQueryCacheKey(CompiledQueryCacheKey Key, StringComparison? ClientTextComparison);
}
