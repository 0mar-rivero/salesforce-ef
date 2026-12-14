using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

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

    [Fact]
    public void Fluent_external_Ids_take_over_and_ignored_attributes_are_reported()
    {
        // A context type of its own: models are cached per context type.
        using var context = new FluentExternalIdContext(new DbContextOptionsBuilder<FluentExternalIdContext>().UseSalesforce(Substitute.For<ISalesforceClient>()).Options);
        var invoice = context.Model.FindEntityType(typeof(Invoice))!;
        Assert.Equal(nameof(Invoice.Amount), invoice.FindSalesforceExternalIdProperty()!.Name);

        using var wrong = new MisplacedContext(new DbContextOptionsBuilder<MisplacedContext>().UseSalesforce(Substitute.For<ISalesforceClient>()).Options);
        var exception = Assert.Throws<InvalidOperationException>(() => wrong.Model);
        Assert.Contains("[SalesforceField] on 'Line.Invoice' has no effect: it's a navigation", exception.Message);
    }

    private class MisplacedContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Line> Lines => Set<Line>();
    }

    private class Line
    {
        public string Id { get; set; } = null!;
        public string? InvoiceId { get; set; }

        [SalesforceField("Invoice__r")]
        public Invoice? Invoice { get; set; }
    }

    private class FluentExternalIdContext(DbContextOptions options) : AttributeContext(options, fluentExternalId: true);

    private class AttributeContext(DbContextOptions options, bool fluentExternalId = false) : DbContext(options)
    {
        public DbSet<Invoice> Invoices => Set<Invoice>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var amount = modelBuilder.Entity<Invoice>().Property(i => i.Amount).HasSalesforceFieldName("Total_Amount__c");
            if (fluentExternalId)
            {
                amount.IsSalesforceExternalId();
            }
        }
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
