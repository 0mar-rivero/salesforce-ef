using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>[SalesforceObject], [SalesforceField], [SalesforceExternalId] and [SalesforcePicklist] as the attribute forms of the fluent mappings.</summary>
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

    [Fact]
    public void Picklist_attributes_mark_properties_and_complex_members_and_their_text_ranges_are_refused()
    {
        using var context = new PicklistContext(new DbContextOptionsBuilder<PicklistContext>().UseSalesforce(Substitute.For<ISalesforceClient>()).Options);
        var lead = context.Model.FindEntityType(typeof(Lead))!;
        Assert.True(lead.FindProperty(nameof(Lead.Rating))!.IsSalesforcePicklist());
        Assert.True(lead.FindComplexProperty(nameof(Lead.Address))!.ComplexType.FindProperty(nameof(LeadAddress.CountryCode))!.IsSalesforcePicklist());
        Assert.False(lead.FindProperty(nameof(Lead.Company))!.IsSalesforcePicklist());

        var error = Assert.Throws<InvalidOperationException>(() => context.Leads.Where(l => string.Compare(l.Rating, "M") < 0).ToQueryString());
        Assert.Contains("picklist 'Rating'", error.Message);
        error = Assert.Throws<InvalidOperationException>(() => context.Leads.Where(l => l.Address.CountryCode!.CompareTo("M") > 0).ToQueryString());
        Assert.Contains(".Contains(x.Address.CountryCode)", error.Message);

        // Equality and unmarked strings' ranges translate as usual.
        Assert.EndsWith("WHERE (Rating = 'Hot')", context.Leads.Where(l => l.Rating == "Hot").ToQueryString());
        Assert.EndsWith("WHERE (Company < 'M')", context.Leads.Where(l => string.Compare(l.Company, "M") < 0).ToQueryString());
    }

    [Fact]
    public void Misplaced_picklist_attributes_are_reported()
    {
        using var number = new MarkedNumberContext(new DbContextOptionsBuilder<MarkedNumberContext>().UseSalesforce(Substitute.For<ISalesforceClient>()).Options);
        var exception = Assert.Throws<InvalidOperationException>(() => number.Model);
        Assert.Contains("'MarkedNumber.Score' is marked as a picklist ([SalesforcePicklist]", exception.Message);

        using var navigation = new MarkedNavigationContext(new DbContextOptionsBuilder<MarkedNavigationContext>().UseSalesforce(Substitute.For<ISalesforceClient>()).Options);
        exception = Assert.Throws<InvalidOperationException>(() => navigation.Model);
        Assert.Contains("[SalesforcePicklist] on 'MarkedNavigation.Invoice' has no effect: it's a navigation", exception.Message);
    }

    private class PicklistContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Lead> Leads => Set<Lead>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Lead>().ComplexProperty(l => l.Address).HasSalesforceFieldPrefix("Billing");
    }

    private class Lead
    {
        public string Id { get; set; } = null!;
        public string? Company { get; set; }

        [SalesforcePicklist]
        public string? Rating { get; set; }

        public LeadAddress Address { get; set; } = new();
    }

    private class LeadAddress
    {
        public string? City { get; set; }

        [SalesforcePicklist]
        public string? CountryCode { get; set; }
    }

    private class MarkedNumberContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<MarkedNumber> Numbers => Set<MarkedNumber>();
    }

    private class MarkedNumber
    {
        public string Id { get; set; } = null!;

        [SalesforcePicklist]
        public decimal? Score { get; set; }
    }

    private class MarkedNavigationContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<MarkedNavigation> Items => Set<MarkedNavigation>();
    }

    private class MarkedNavigation
    {
        public string Id { get; set; } = null!;
        public string? InvoiceId { get; set; }

        [SalesforcePicklist]
        public Invoice? Invoice { get; set; }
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
