using Microsoft.EntityFrameworkCore.Infrastructure;
using Sussman.EntityFrameworkCore.Salesforce.Migrations;
using Sussman.EntityFrameworkCore.Salesforce.Migrations.Internal;

namespace Microsoft.EntityFrameworkCore;

/// <summary>Turns EF Core migrations on for a Salesforce context.</summary>
public static class SalesforceMigrationsExtensions
{
    /// <summary>
    /// Makes <c>dotnet ef migrations</c>, <c>dotnet ef database update</c> and <c>context.Database.Migrate()</c> work for
    /// a context that uses <c>UseSalesforce</c>. Queries and saves aren't affected.
    /// </summary>
    public static DbContextOptionsBuilder UseSalesforceMigrations(
        this DbContextOptionsBuilder optionsBuilder, Action<SalesforceMigrationsOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);
        var options = new SalesforceMigrationsOptions();
        configure?.Invoke(options);
        var extension = optionsBuilder.Options.FindExtension<SalesforceMigrationsOptionsExtension>() ?? new SalesforceMigrationsOptionsExtension();
        ((IDbContextOptionsBuilderInfrastructure)optionsBuilder).AddOrUpdateExtension(extension.WithOptions(options));
        return optionsBuilder;
    }
}
