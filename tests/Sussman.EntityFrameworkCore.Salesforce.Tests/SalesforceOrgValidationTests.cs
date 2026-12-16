using System.Net;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;
using Sussman.Salesforce;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

public class SalesforceOrgValidationTests
{
    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();

    public SalesforceOrgValidationTests()
    {
        Describe(new SalesforceObjectDescription("Account",
        [
            new SalesforceFieldDescription("Id", "id", Nillable: false, Createable: false, Updateable: false),
            new SalesforceFieldDescription("Name", "string", Nillable: false),
            new SalesforceFieldDescription("AnnualRevenue", "currency"),
            new SalesforceFieldDescription("Score__c", "double", Createable: false, Updateable: false),
            new SalesforceFieldDescription("OwnerId", "reference", Nillable: false, RelationshipName: "Owner", ReferenceTo: ["User"])
        ],
        [new SalesforceChildRelationship("Contacts", "Contact", "AccountId")]));

        Describe(new SalesforceObjectDescription("Contact",
        [
            new SalesforceFieldDescription("Id", "id", Nillable: false, Createable: false, Updateable: false),
            new SalesforceFieldDescription("LastName", "string", Nillable: false),
            new SalesforceFieldDescription("Birthdate", "date"),
            new SalesforceFieldDescription("AccountId", "reference", RelationshipName: "Account", ReferenceTo: ["Account"])
        ]));

        Describe(new SalesforceObjectDescription("Product2",
        [
            new SalesforceFieldDescription("Id", "id", Nillable: false, Createable: false, Updateable: false),
            new SalesforceFieldDescription("ProductCode", "string"),
            new SalesforceFieldDescription("Views__c", "long"),
            new SalesforceFieldDescription("Sku__c", "string", ExternalId: true)
        ]));

        Describe(new SalesforceObjectDescription("Lead",
        [
            new SalesforceFieldDescription("Id", "id", Nillable: false, Createable: false, Updateable: false),
            new SalesforceFieldDescription("Company", "string", Nillable: false),
            new SalesforceFieldDescription("Status", "picklist", Nillable: false),
            new SalesforceFieldDescription("Rating", "picklist"),
            new SalesforceFieldDescription("LeadSource", "picklist"),
            new SalesforceFieldDescription("Industry", "picklist"),
            new SalesforceFieldDescription("Interests__c", "multipicklist")
        ]));

        _client.DescribeAsync("Nope__c", Arg.Any<CancellationToken>())
            .ThrowsAsync(new SalesforceApiException(HttpStatusCode.NotFound,
                [new SalesforceError("NOT_FOUND", "The requested resource does not exist")], null));
    }

    private void Describe(SalesforceObjectDescription description)
        => _client.DescribeAsync(description.Name, Arg.Any<CancellationToken>()).Returns(description);

    [Fact]
    public async Task A_matching_model_has_no_issues()
    {
        await using var context = new GoodContext(new DbContextOptionsBuilder<GoodContext>().UseSalesforce(_client).Options);

        var result = await context.Database.ValidateSalesforceModelAsync();

        Assert.Empty(result.Issues);
        Assert.False(result.HasErrors);
        result.ThrowIfInvalid();
    }

    [Fact]
    public async Task Every_mismatch_is_reported_with_a_fix()
    {
        await using var context = new BadContext(new DbContextOptionsBuilder<BadContext>().UseSalesforce(_client).Options);

        var result = await context.Database.ValidateSalesforceModelAsync();
        var issues = result.Issues.Select(i => i.ToString()).ToList();

        Assert.True(result.HasErrors);
        Assert.Contains(issues, i => i.StartsWith("Error: BadAccount.Industry:") && i.Contains("no field 'Industry__c'"));
        Assert.Contains(issues, i => i.StartsWith("Error: BadAccount.Name:") && i.Contains("'string'") && i.Contains("can't be mapped to 'Int32'"));
        Assert.Contains(issues, i => i.StartsWith("Warning: BadAccount.AnnualRevenue:") && i.Contains("Make the property nullable (Decimal?)"));
        Assert.Contains(issues, i => i.StartsWith("Error: BadAccount.Score:") && i.Contains("ValueGeneratedOnAddOrUpdate()"));
        Assert.Contains(issues, i => i.StartsWith("Error: BadAccount.ManagerName:") && i.Contains("no relationship named 'Manager'"));
        Assert.Contains(issues, i => i.StartsWith("Error: BadAccount.People:") && i.Contains("HasSalesforceRelationshipName(\"Contacts\")"));
        Assert.Contains(issues, i => i.StartsWith("Error: BadContact.Company:") && i.Contains("HasSalesforceRelationshipName(\"Account\")"));
        Assert.Contains(issues, i => i.StartsWith("Error: BadProduct.Code:") && i.Contains("isn't an External ID field"));
        Assert.Contains(issues, i => i.StartsWith("Error: Missing:") && i.Contains("'Nope__c' doesn't exist"));

        var exception = Assert.Throws<InvalidOperationException>(result.ThrowIfInvalid);
        Assert.Contains("BadAccount.Industry", exception.Message);
        Assert.Contains("BadProduct.Code", exception.Message);
    }

    [Fact]
    public async Task Each_object_is_described_once()
    {
        await using var context = new BadContext(new DbContextOptionsBuilder<BadContext>().UseSalesforce(_client).Options);

        await context.Database.ValidateSalesforceModelAsync();

        await _client.Received(1).DescribeAsync("Account", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Unmarked_string_picklists_and_markers_on_other_fields_are_warnings()
    {
        await using var context = new PicklistContext(new DbContextOptionsBuilder<PicklistContext>().UseSalesforce(_client).Options);

        var result = await context.Database.ValidateSalesforceModelAsync();
        var issues = result.Issues.Select(i => i.ToString()).ToList();

        // Status is a picklist mapped to an unmarked string; Rating is marked, LeadSource is an enum and Industry an enum
        // stored as text (its ranges are refused already), so they're fine; and the marker on a multi-select picklist mapped
        // to a string isn't reported (its ranges aren't verified in an org).
        Assert.False(result.HasErrors);
        Assert.Equal(2, issues.Count);
        Assert.Contains(issues, i => i.StartsWith("Warning: Lead.Status:") && i.Contains("picklist mapped to a string")
                                     && i.Contains("IsSalesforcePicklist()") && i.Contains("enum"));
        Assert.Contains(issues, i => i.StartsWith("Warning: Lead.Company:") && i.Contains("type 'string', not a picklist")
                                     && i.Contains("Remove the marker"));
    }

    private class PicklistContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Lead> Leads => Set<Lead>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Lead>(b =>
            {
                b.Property(l => l.Company).IsSalesforcePicklist();
                b.Property(l => l.Rating).IsSalesforcePicklist();
                b.Property(l => l.Industry).HasConversion<string>();
                b.Property(l => l.Interests).HasSalesforceFieldName("Interests__c").IsSalesforcePicklist();
            });
    }

    private class Lead
    {
        public string Id { get; set; } = null!;
        public string? Company { get; set; }
        public string? Status { get; set; }
        public string? Rating { get; set; }
        public LeadSource? LeadSource { get; set; }
        public LeadSource? Industry { get; set; }
        public string? Interests { get; set; }
    }

    private enum LeadSource { Web, Phone }

    private class GoodContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
        public DbSet<Contact> Contacts => Set<Contact>();
        public DbSet<Product> Products => Set<Product>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Account>().Property(a => a.Score).HasSalesforceFieldName("Score__c").ValueGeneratedOnAddOrUpdate();
            modelBuilder.Entity<Product>(b =>
            {
                b.ToSalesforceObject("Product2");
                b.Property(p => p.Sku).HasSalesforceFieldName("Sku__c").IsSalesforceExternalId();
                b.Property(p => p.Views).HasSalesforceFieldName("Views__c");
            });
        }
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public decimal? AnnualRevenue { get; set; }
        public double? Score { get; set; }
        public List<Contact> Contacts { get; set; } = [];
    }

    private class Contact
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public DateOnly? Birthdate { get; set; }
        public string? AccountId { get; set; }
        public Account? Account { get; set; }
    }

    private class Product
    {
        public string Id { get; set; } = null!;
        public string? Sku { get; set; }
        public long? Views { get; set; }
    }

    private class BadContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<BadAccount> Accounts => Set<BadAccount>();
        public DbSet<BadContact> Contacts => Set<BadContact>();
        public DbSet<BadProduct> Products => Set<BadProduct>();
        public DbSet<Missing> Missing => Set<Missing>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<BadAccount>(b =>
            {
                b.ToSalesforceObject("Account");
                b.Property(a => a.Industry).HasSalesforceFieldName("Industry__c");
                b.Property(a => a.Score).HasSalesforceFieldName("Score__c");
                b.Property(a => a.ManagerName).HasSalesforceFieldName("Manager.Name");
                b.HasMany(a => a.People).WithOne(c => c.Company).HasForeignKey(c => c.AccountId);
            });

            modelBuilder.Entity<BadContact>(b =>
            {
                b.ToSalesforceObject("Contact");
                b.Navigation(c => c.Company).HasSalesforceRelationshipName("Company");
            });

            modelBuilder.Entity<BadProduct>(b =>
            {
                b.ToSalesforceObject("Product2");
                b.Property(p => p.Code).HasSalesforceFieldName("ProductCode").IsSalesforceExternalId();
            });

            modelBuilder.Entity<Missing>().ToSalesforceObject("Nope__c");
        }
    }

    private class BadAccount
    {
        public string Id { get; set; } = null!;
        public int Name { get; set; }
        public decimal AnnualRevenue { get; set; }
        public double? Score { get; set; }
        public string? Industry { get; set; }
        public string? ManagerName { get; set; }
        public List<BadContact> People { get; set; } = [];
    }

    private class BadContact
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public string? AccountId { get; set; }
        public BadAccount? Company { get; set; }
    }

    private class BadProduct
    {
        public string Id { get; set; } = null!;
        public string? Code { get; set; }
    }

    private class Missing
    {
        public string Id { get; set; } = null!;
    }
}
