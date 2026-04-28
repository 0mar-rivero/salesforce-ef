using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Salesforce.EntityFrameworkCore.Infrastructure.Internal;

namespace Salesforce.EntityFrameworkCore;

public static class SalesforceDbContextOptionsExtensions
{
    public static DbContextOptionsBuilder UseSalesforce(
        this DbContextOptionsBuilder optionsBuilder,
        string connectionString)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);

        var extension = optionsBuilder.Options.FindExtension<SalesforceOptionsExtension>()
            ?? new SalesforceOptionsExtension();

        ((IDbContextOptionsBuilderInfrastructure)optionsBuilder).AddOrUpdateExtension(extension);

        return optionsBuilder;
    }
}
