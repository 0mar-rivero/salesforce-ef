using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Sussman.EntityFrameworkCore.Salesforce.Migrations.Internal;

/// <summary>
/// Adds the migration services to the context's, and replaces none of them. Not a <see cref="RelationalOptionsExtension"/>:
/// <c>Database.IsRelational()</c> is true for a context with one.
/// </summary>
public class SalesforceMigrationsOptionsExtension : IDbContextOptionsExtension
{
    private DbContextOptionsExtensionInfo? _info;

    public SalesforceMigrationsOptions Options { get; private set; } = new();

    public DbContextOptionsExtensionInfo Info => _info ??= new ExtensionInfo(this);

    public SalesforceMigrationsOptionsExtension WithOptions(SalesforceMigrationsOptions options)
        => new() { Options = options };

    public void Validate(IDbContextOptions options)
    {
    }

    public void ApplyServices(IServiceCollection services)
    {
        services.TryAddSingleton<IMigrationsIdGenerator>(_ => SchemaModel.Services.MigrationsIdGenerator);
        services.TryAddSingleton<IRelationalTypeMappingSource>(_ => SchemaModel.Services.TypeMappingSource);
        services.TryAddScoped<IMigrationsModelDiffer, SalesforceMigrationsModelDiffer>();
        services.TryAddScoped<IMigrationsAssembly, SalesforceMigrationsAssembly>();
        services.TryAddScoped<IHistoryRepository, SalesforceHistoryRepository>();
        services.TryAddScoped<IMigrator, SalesforceMigrator>();
        services.TryAddScoped<ToolingClientAccessor>();
    }

    private sealed class ExtensionInfo(IDbContextOptionsExtension extension) : DbContextOptionsExtensionInfo(extension)
    {
        public override bool IsDatabaseProvider => false;
        public override string LogFragment => "SalesforceMigrations ";
        public override int GetServiceProviderHashCode() => 0;
        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other) => other is ExtensionInfo;
        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo) => debugInfo["Salesforce:Migrations"] = "1";
    }
}
