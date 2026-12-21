using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.TestModels.Northwind;
using Sussman.EntityFrameworkCore.Salesforce.TestUtilities;
using Microsoft.Extensions.DependencyInjection;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;
using NSubstitute;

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

        // Salesforce relationships are single string lookups to the parent's Id. Northwind's customers have string keys,
        // so Customer's CustomerID is mapped as its Id, and Order.Customer/Customer.Orders (and OrderQuery.Customer) are a
        // lookup and its child relationship (Customer, Orders). The other relationships use int, uint and composite keys,
        // which no Salesforce relationship can, so they're removed and their navigations ignored.
        modelBuilder.Entity<Customer>().Property(c => c.CustomerID).HasSalesforceFieldName("Id");

        // Northwind's suite filters customers by their key (c.CustomerID.StartsWith("A")) in a few hundred tests, mostly to
        // test something else (includes, projections, subqueries). A real org rejects LIKE of an Id, and the provider refuses
        // it; Northwind's keys ("ALFKI") aren't Salesforce Ids, so this model annotation (SoqlTranslator's
        // SpecificationLikeOfKeysAnnotation, internal, for this fixture only) lets LIKE of a key or a foreign key through, and
        // InMemorySoqlExecutor evaluates it with case, as LINQ does. Ids' other rules (Equals ignoring case) still apply.
        modelBuilder.HasAnnotation("Sussman:Specification:LikeOfKeys", true);
        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            foreach (var foreignKey in entityType.GetDeclaredForeignKeys().Where(fk => fk.Properties is not [{ ClrType: var type }] || type != typeof(string)).ToList())
            {
                foreach (var navigation in new[] { foreignKey.DependentToPrincipal, foreignKey.PrincipalToDependent }.OfType<IMutableNavigation>().ToList())
                {
                    navigation.DeclaringEntityType.AddIgnored(navigation.Name);
                }

                entityType.RemoveForeignKey(foreignKey);
            }
        }
    }
}
