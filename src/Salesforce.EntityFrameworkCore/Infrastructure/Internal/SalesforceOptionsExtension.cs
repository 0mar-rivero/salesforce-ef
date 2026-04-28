using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Salesforce.Client;
using Salesforce.EntityFrameworkCore.Diagnostics.Internal;
using Salesforce.EntityFrameworkCore.Query.Internal;
using Salesforce.EntityFrameworkCore.Storage.Internal;

namespace Salesforce.EntityFrameworkCore.Infrastructure.Internal;

public class SalesforceOptionsExtension : IDbContextOptionsExtension
{
    public DbContextOptionsExtensionInfo Info => new ExtensionInfo(this);

    public void ApplyServices(IServiceCollection services)
    {
        var builder = new EntityFrameworkServicesBuilder(services)
            .TryAdd<IQueryCompilationContextFactory, SalesforceQueryCompilationContextFactory>()
            .TryAdd<IQueryableMethodTranslatingExpressionVisitorFactory, SalesforceQueryableMethodTranslatingExpressionVisitorFactory>()
            .TryAdd<IShapedQueryCompilingExpressionVisitorFactory, SalesforceShapedQueryCompilingExpressionVisitorFactory>()
            .TryAdd<IQueryContextFactory, SalesforceQueryContextFactory>()
            .TryAdd<IDatabase, SalesforceDatabase>()
            .TryAdd<IDatabaseCreator, SalesforceDatabaseCreator>()
            .TryAdd<ITypeMappingSource, SalesforceTypeMappingSource>()
            .TryAdd<IDbContextTransactionManager, SalesforceTransactionManager>()
            .TryAdd<IDatabaseProvider, DatabaseProvider<SalesforceOptionsExtension>>()
            .TryAdd<LoggingDefinitions, SalesforceLoggingDefinitions>();

        builder.TryAddCoreServices();

        // Register ISalesforceClient if not already registered. 
        // In a real scenario, this might be more complex.
        services.TryAddScoped<ISalesforceClient>(sp => 
        {
            // Fallback or throw if not configured? 
            // For now, let's assume it will be provided or we'll mock it in tests.
            throw new InvalidOperationException("ISalesforceClient must be registered in the service provider.");
        });
    }

    public void Validate(IDbContextOptions options)
    {
    }

    private sealed class ExtensionInfo(IDbContextOptionsExtension extension) : DbContextOptionsExtensionInfo(extension)
    {
        public override bool IsDatabaseProvider => true;
        public override string LogFragment => "using Salesforce ";

        public override int GetServiceProviderHashCode() => 0;

        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other) => true;

        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo)
        {
            debugInfo["Salesforce"] = "1";
        }
    }
}
