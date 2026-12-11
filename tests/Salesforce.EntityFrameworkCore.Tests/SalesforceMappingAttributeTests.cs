using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Salesforce.Rest;

namespace Salesforce.EntityFrameworkCore.Tests;

/// <summary>[SalesforceObject], [SalesforceField] and [SalesforceExternalId] as the attribute forms of the fluent mappings.</summary>
public class SalesforceMappingAttributeTests
{
    [Fact]
    public void Attributes_map_objects_fields_and_external_Ids_and_fluent_configuration_wins()
    {
        using var context = new AttributeContext(new DbContextOptionsBuilder<AttributeContext>().UseSalesforce(Substitute.For<ISalesforceClient>()).Options);
        var invoice = context.Model.FindEntityType(typeof(Invoice))!;

        Assert.Equal("Invoice__c", invoice.GetSalesforceObjectName());
        Assert.Equal("Due_Date__c", invoice.FindProperty(nameof(Invoice.DueDate))!.GetSalesforceFieldName());
        Assert.Equal("Erp_Key__c", invoice.FindProperty(nameof(Invoice.ErpKey))!.GetSalesforceFieldName());
        Assert.Same(invoice.FindProperty(nameof(Invoice.ErpKey)), invoice.FindSalesforceExternalIdProperty());

        // Fluent configuration over attributes.
        Assert.Equal("Total_Amount__c", invoice.FindProperty(nameof(Invoice.Amount))!.GetSalesforceFieldName());
        Assert.Contains("FROM Invoice__c", context.Invoices.Where(i => i.DueDate != null).ToQueryString());
        Assert.Contains("Due_Date__c", context.Invoices.Where(i => i.DueDate != null).ToQueryString());
    }

    private class AttributeContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Invoice> Invoices => Set<Invoice>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Invoice>().Property(i => i.Amount).HasSalesforceFieldName("Total_Amount__c");
    }

    [SalesforceObject("Invoice__c")]
    private class Invoice
    {
        public string Id { get; set; } = null!;

        [SalesforceField("Due_Date__c")]
        public DateOnly? DueDate { get; set; }

        [SalesforceField("Erp_Key__c")]
        [SalesforceExternalId]
        public string? ErpKey { get; set; }

        [SalesforceField("Amount__c")]
        public decimal? Amount { get; set; }
    }
}
