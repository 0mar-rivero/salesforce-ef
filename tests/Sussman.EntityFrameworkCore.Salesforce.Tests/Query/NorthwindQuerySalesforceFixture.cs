using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.TestModels.Northwind;
using Sussman.EntityFrameworkCore.Salesforce.TestUtilities;
using Microsoft.Extensions.DependencyInjection;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;
using NSubstitute;
using System.Reflection;

using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore.TestUtilities;

namespace Sussman.EntityFrameworkCore.Salesforce.Query;

public class NorthwindQuerySalesforceFixture<TModelCustomizer> : NorthwindQueryFixtureBase<TModelCustomizer>
    where TModelCustomizer : ITestModelCustomizer, new()
{
    protected override ITestStoreFactory TestStoreFactory => SalesforceTestStoreFactory.Instance;

    public ListLoggerFactory TestSqlLoggerFactory
        => (ListLoggerFactory)ServiceProvider.GetRequiredService<ILoggerFactory>();

    public override DbContextOptionsBuilder AddOptions(DbContextOptionsBuilder builder)
        => base.AddOptions(builder)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.MappedNavigationIgnoredWarning));

    // Query events (e.g. QueryCanceled) are logged, as relational providers' fixtures do.
    protected override bool ShouldLogCategory(string logCategory)
        => logCategory == DbLoggerCategory.Query.Name;

    protected override Task SeedAsync(NorthwindContext context)
    {
        return Task.CompletedTask;
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder, DbContext context)
    {
        base.OnModelCreating(modelBuilder, context);
        
        foreach (var entityType in modelBuilder.Model.GetEntityTypes().ToList())
        {
            var clrType = entityType.ClrType;
            if (clrType == null) continue;

            foreach (var property in clrType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!IsScalar(property.PropertyType))
                {
                    modelBuilder.Entity(clrType).Ignore(property.Name);
                }
            }
        }
    }

    private static bool IsScalar(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return type.IsPrimitive || type == typeof(string) || type == typeof(decimal) || type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(TimeSpan) || type == typeof(Guid) || type.IsEnum;
    }
}
