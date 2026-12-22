using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using NSubstitute;
using Sussman.EntityFrameworkCore.Salesforce.Migrations.Internal;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>The migrations prototype: the schema's relational model, and that the provider's own model and queries don't change.</summary>
public class SalesforceMigrationsTests
{
    [Fact]
    public void Creates_custom_objects_and_only_the_custom_fields_of_standard_ones()
    {
        using var context = new ShopContext(true);
        var operations = context.GetService<IMigrationsModelDiffer>().GetDifferences(null, SchemaModel.For(context).GetRelationalModel());

        var column = Assert.Single(operations.OfType<AddColumnOperation>());
        Assert.Equal(("Account", "Tier__c", "Text(20)"), (column.Table, column.Name, column.ColumnType));
        var table = Assert.Single(operations.OfType<CreateTableOperation>());
        Assert.Equal("Order__c", table.Name);
        Assert.Equal(["Account__c", "Id", "Total__c"], table.Columns.Select(c => c.Name).Order(StringComparer.Ordinal));
        Assert.Equal("Account", Assert.Single(table.ForeignKeys).PrincipalTable);
        Assert.Equal(2, operations.Count);
    }

    [Fact]
    public void The_provider_model_and_queries_stay_as_they_are()
    {
        using var plain = new ShopContext(false);
        using var migrated = new ShopContext(true);
        _ = SchemaModel.For(migrated).GetRelationalModel();

        Assert.Equal(plain.GetService<IDesignTimeModel>().Model.ToDebugString(MetadataDebugStringOptions.LongDefault),
            migrated.GetService<IDesignTimeModel>().Model.ToDebugString(MetadataDebugStringOptions.LongDefault));
        Assert.Equal(Query(plain), Query(migrated));
        Assert.False(migrated.Database.IsRelational());

        static string Query(ShopContext context) => context.Orders.Where(o => o.Total > 5 && o.Account!.Tier == "Gold").OrderBy(o => o.Total).ToQueryString();
    }

    [Fact]
    public void A_context_without_migrations_has_no_migrator()
    {
        using var context = new ShopContext(false);
        Assert.Null(((IInfrastructure<IServiceProvider>)context).Instance.GetService(typeof(IMigrator)));
        Assert.Throws<InvalidOperationException>(() => context.Database.Migrate());
    }

    [Fact]
    public void A_rename_is_refused_with_what_to_do_instead()
    {
        var e = Assert.Throws<NotSupportedException>(() => MigrationDeployment.Create(
            [new RenameColumnOperation { Table = "Order__c", Name = "Total__c", NewName = "Sum__c" }], "20260101000000_Rename", false, null, "Set", "67.0"));
        Assert.Contains("can't be renamed", e.Message);
    }

    private sealed class ShopContext(bool migrations) : DbContext
    {
        public DbSet<Order> Orders => Set<Order>();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            optionsBuilder.UseSalesforce(Substitute.For<ISalesforceClient>());
            if (migrations)
            {
                optionsBuilder.UseSalesforceMigrations();
            }
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Customer>(b => b.ToSalesforceObject("Account").Property(c => c.Tier).HasSalesforceFieldName("Tier__c").HasMaxLength(20));
            modelBuilder.Entity<Order>(b =>
            {
                b.ToSalesforceObject("Order__c").Property(o => o.Total).HasSalesforceFieldName("Total__c");
                b.Property(o => o.AccountId).HasSalesforceFieldName("Account__c");
            });
        }
    }

    public class Customer
    {
        public string? Id { get; set; }
        public string? Tier { get; set; }
    }

    public class Order
    {
        public string? Id { get; set; }
        public decimal? Total { get; set; }
        public string? AccountId { get; set; }
        public Customer? Account { get; set; }
    }
}
