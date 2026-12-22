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
        Describe(new SalesforceObjectDescription
        {
            Name = "Account",
            Fields = [
                new SalesforceFieldDescription { Name = "Id", Type = "id", Nillable = false, Createable = false, Updateable = false },
                new SalesforceFieldDescription { Name = "Name", Type = "string", Nillable = false },
                new SalesforceFieldDescription { Name = "AnnualRevenue", Type = "currency" },
                new SalesforceFieldDescription { Name = "Score__c", Type = "double", Createable = false, Updateable = false },
                new SalesforceFieldDescription { Name = "OwnerId", Type = "reference", Nillable = false, RelationshipName = "Owner", ReferenceTo = ["User"] }
            ],
            ChildRelationships = [new SalesforceChildRelationship("Contacts", "Contact", "AccountId")]
        });

        Describe(new SalesforceObjectDescription
        {
            Name = "Contact",
            Fields = [
                new SalesforceFieldDescription { Name = "Id", Type = "id", Nillable = false, Createable = false, Updateable = false },
                new SalesforceFieldDescription { Name = "LastName", Type = "string", Nillable = false },
                new SalesforceFieldDescription { Name = "Birthdate", Type = "date" },
                new SalesforceFieldDescription { Name = "AccountId", Type = "reference", RelationshipName = "Account", ReferenceTo = ["Account"] }
            ]
        });

        Describe(new SalesforceObjectDescription
        {
            Name = "Product2",
            Fields = [
                new SalesforceFieldDescription { Name = "Id", Type = "id", Nillable = false, Createable = false, Updateable = false },
                new SalesforceFieldDescription { Name = "ProductCode", Type = "string" },
                new SalesforceFieldDescription { Name = "Views__c", Type = "long" },
                new SalesforceFieldDescription { Name = "Sku__c", Type = "string", ExternalId = true }
            ]
        });

        Describe(new SalesforceObjectDescription
        {
            Name = "Lead",
            Fields = [
                new SalesforceFieldDescription { Name = "Id", Type = "id", Nillable = false, Createable = false, Updateable = false },
                new SalesforceFieldDescription { Name = "Company", Type = "string", Nillable = false },
                new SalesforceFieldDescription { Name = "Status", Type = "picklist", Nillable = false },
                new SalesforceFieldDescription { Name = "Rating", Type = "picklist" },
                new SalesforceFieldDescription { Name = "LeadSource", Type = "picklist" },
                new SalesforceFieldDescription { Name = "Industry", Type = "picklist" },
                new SalesforceFieldDescription { Name = "Interests__c", Type = "multipicklist" }
            ]
        });

        Describe(new SalesforceObjectDescription
        {
            Name = "Opportunity",
            Fields = [
                new SalesforceFieldDescription { Name = "Id", Type = "id", Nillable = false, Createable = false, Updateable = false },
                new SalesforceFieldDescription { Name = "Name", Type = "string", Nillable = false },
                new SalesforceFieldDescription
                {
                    Name = "CreatedDate",
                    Type = "datetime",
                    Nillable = false,
                    Createable = false,
                    Updateable = false,
                    Groupable = false
                },
                new SalesforceFieldDescription { Name = "CloseDate", Type = "date" },
                new SalesforceFieldDescription { Name = "Amount", Type = "currency", Groupable = false },
                new SalesforceFieldDescription { Name = "Probability", Type = "percent", Groupable = false },
                new SalesforceFieldDescription { Name = "TotalOpportunityQuantity", Type = "double", Groupable = false },
                new SalesforceFieldDescription { Name = "Stage__c", Type = "string" },
                new SalesforceFieldDescription { Name = "Kind__c", Type = "combobox" },
                new SalesforceFieldDescription { Name = "DeliveryCity", Type = "string" },
                new SalesforceFieldDescription { Name = "DeliveryLatitude", Type = "double", Groupable = false },
                new SalesforceFieldDescription { Name = "Priority__c", Type = "picklist" },
                new SalesforceFieldDescription { Name = "Partner__c", Type = "reference", RelationshipName = "Partner__r", ReferenceTo = ["Account"] },
                new SalesforceFieldDescription { Name = "LegacyId", Type = "string" },
                new SalesforceFieldDescription { Name = "OwnerId", Type = "reference", Nillable = false, RelationshipName = "Owner", ReferenceTo = ["User"] },
                new SalesforceFieldDescription { Name = "Description", Type = "textarea", Groupable = false, Filterable = false, Sortable = false },
                new SalesforceFieldDescription
                {
                    Name = "HasOpenActivity",
                    Type = "boolean",
                    Nillable = false,
                    Createable = false,
                    Updateable = false,
                    Filterable = false,
                    Sortable = false
                },
                new SalesforceFieldDescription { Name = "Comments__c", Type = "textarea", Groupable = false, Filterable = false }
            ]
        });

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

    [Fact]
    public async Task Fields_Salesforce_can_t_group_by_and_enums_on_text_fields_are_warnings()
    {
        await using var context = new FieldMetadataContext(new DbContextOptionsBuilder<FieldMetadataContext>().UseSalesforce(_client).Options);

        var result = await context.Database.ValidateSalesforceModelAsync();
        var issues = result.Issues.Select(i => i.ToString()).ToList();

        // One warning for the entity's unmarked fields that can't be grouped (CreatedDate is marked by convention,
        // Probability by hand), complex members by their path; Name and Location.City are marked but groupable. A string
        // taken for a lookup only by its name (OwnerId, a lookup; LegacyId, text) is reported in every mode: comparisons that
        // differ for lookups and text are refused on that guess.
        Assert.False(result.HasErrors);
        Assert.Equal(12, issues.Count);
        Assert.Contains(issues, i => i.StartsWith("Warning: Opportunity.OwnerId:") && i.Contains("only by its name") && i.Contains("IsSalesforceReference()"));
        Assert.Contains(issues, i => i.StartsWith("Warning: Opportunity.LegacyId:") && i.Contains("is a text field") && i.Contains("IsSalesforceReference(false)"));
        Assert.Contains(issues, i => i.StartsWith(
                                         "Warning: Opportunity: Salesforce can't group by Amount, Quantity ('TotalOpportunityQuantity'), Location.Latitude ('DeliveryLatitude') ")
                                     && i.Contains("IsSalesforceGroupable(false)"));
        Assert.Contains(issues, i => i.StartsWith("Warning: Opportunity.Name:") && i.Contains("refused needlessly"));
        Assert.Contains(issues, i => i.StartsWith("Warning: Opportunity.Location.City:") && i.Contains("refused needlessly"));
        Assert.Contains(issues, i => i.StartsWith("Warning: Opportunity.Stage:") && i.Contains("a text field") && i.Contains("IsSalesforcePicklist(false)"));
        Assert.Contains(issues, i => i.StartsWith("Warning: Opportunity.Kind:") && i.Contains("'combobox'") && i.Contains("IsSalesforcePicklist(false)"));
        Assert.Contains(issues, i => i.StartsWith("Warning: Opportunity.Priority:") && i.Contains("is a picklist") && i.Contains("Remove IsSalesforcePicklist(false)"));

        // Fields Salesforce can't filter on or sort by, one warning per property, and a marker on a field it can sort by.
        Assert.Contains(issues, i => i.StartsWith("Warning: Opportunity.Description: Salesforce can't filter on or sort by 'Description' (not filterable or sortable")
                                     && i.Contains("IsSalesforceFilterable(false) and IsSalesforceSortable(false) (or [SalesforceFilterable(false), SalesforceSortable(false)])"));
        Assert.Contains(issues, i => i.StartsWith("Warning: Opportunity.HasOpenActivity: Salesforce can't filter on or sort by 'HasOpenActivity'"));
        Assert.Contains(issues, i => i.StartsWith("Warning: Opportunity.Comments: Salesforce can't filter on 'Comments__c' (not filterable in the describe), so a Where")
                                     && i.Contains("\"can not be filtered in a query call\"") && i.Contains("IsSalesforceFilterable(false) (or [SalesforceFilterable(false)])"));
        Assert.Contains(issues, i => i.StartsWith("Warning: Opportunity.Comments: The property is marked as not sortable") && i.Contains("Remove the marker"));
    }

    [Fact]
    public async Task With_text_compared_on_the_client_lookups_and_text_the_model_mistakes_are_warnings()
    {
        await using var context = new FieldMetadataContext(
            new DbContextOptionsBuilder<FieldMetadataContext>().UseSalesforce(_client, o => o.CompareTextOnClient()).Options);

        var issues = (await context.Database.ValidateSalesforceModelAsync()).Issues.Select(i => i.ToString()).ToList();

        // Partner__c is a lookup the name doesn't tell; LegacyId text named as one; OwnerId a lookup told only by its name.
        Assert.Equal(13, issues.Count);
        Assert.Contains(issues, i => i.StartsWith("Warning: Opportunity.Partner:") && i.Contains("is a lookup") && i.Contains("IsSalesforceReference()"));
        Assert.Contains(issues, i => i.StartsWith("Warning: Opportunity.LegacyId:") && i.Contains("is a text field") && i.Contains("IsSalesforceReference(false)"));
    }

    [Fact]
    public async Task Marked_fields_match_the_org()
    {
        await using var context = new MarkedFieldMetadataContext(
            new DbContextOptionsBuilder<MarkedFieldMetadataContext>().UseSalesforce(_client, o => o.CompareTextOnClient()).Options);

        Assert.Empty((await context.Database.ValidateSalesforceModelAsync()).Issues);
    }

    // Models are cached per context type: one with the markers, one without.
    private class MarkedFieldMetadataContext(DbContextOptions options) : FieldMetadataContext(options)
    {
        protected override bool Marked => true;
    }

    private class FieldMetadataContext(DbContextOptions options) : DbContext(options)
    {
        protected virtual bool Marked => false;

        public DbSet<Opportunity> Opportunities => Set<Opportunity>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Opportunity>(b =>
            {
                b.Property(o => o.Probability).IsSalesforceGroupable(false);
                b.Property(o => o.Quantity).HasSalesforceFieldName("TotalOpportunityQuantity");
                b.Property(o => o.Stage).HasSalesforceFieldName("Stage__c");
                b.Property(o => o.Priority).HasSalesforceFieldName("Priority__c");
                b.Property(o => o.Partner).HasSalesforceFieldName("Partner__c");
                b.Property(o => o.Kind).HasSalesforceFieldName("Kind__c");
                b.Property(o => o.Description).IsSalesforceGroupable(false);
                b.Property(o => o.HasOpenActivity).ValueGeneratedOnAddOrUpdate();
                b.Property(o => o.Comments).HasSalesforceFieldName("Comments__c").IsSalesforceGroupable(false);
                b.ComplexProperty(o => o.Location, c =>
                {
                    c.HasSalesforceFieldPrefix("Delivery");
                    if (Marked)
                    {
                        c.Property(l => l.Latitude).IsSalesforceGroupable(false);
                    }
                    else
                    {
                        c.Property(l => l.City).IsSalesforceGroupable(false);
                    }
                });
                if (Marked)
                {
                    b.Property(o => o.Kind).IsSalesforcePicklist(false);
                    b.Property(o => o.Amount).IsSalesforceGroupable(false);
                    b.Property(o => o.Quantity).IsSalesforceGroupable(false);
                    b.Property(o => o.Stage).IsSalesforcePicklist(false);
                    b.Property(o => o.Partner).IsSalesforceReference();
                    b.Property(o => o.LegacyId).IsSalesforceReference(false);
                    b.Property(o => o.OwnerId).IsSalesforceReference();
                    b.Property(o => o.Description).IsSalesforceFilterable(false).IsSalesforceSortable(false);
                    b.Property(o => o.HasOpenActivity).IsSalesforceFilterable(false).IsSalesforceSortable(false);
                    b.Property(o => o.Comments).IsSalesforceFilterable(false);
                }
                else
                {
                    b.Property(o => o.Comments).IsSalesforceSortable(false);
                    b.Property(o => o.Name).IsSalesforceGroupable(false);
                    b.Property(o => o.Priority).IsSalesforcePicklist(false);
                }
            });
    }

    private class Opportunity
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public DateTime CreatedDate { get; set; }
        public DateOnly? CloseDate { get; set; }
        public decimal? Amount { get; set; }
        public decimal? Probability { get; set; }
        public double? Quantity { get; set; }
        public LeadSource? Stage { get; set; }
        public LeadSource? Priority { get; set; }
        public LeadSource? Kind { get; set; }
        public Delivery Location { get; set; } = new();
        public string? Partner { get; set; }
        public string? LegacyId { get; set; }
        public string OwnerId { get; set; } = null!;
        public string? Description { get; set; }
        public bool HasOpenActivity { get; set; }
        public string? Comments { get; set; }
    }

    private class Delivery
    {
        public string? City { get; set; }
        public double? Latitude { get; set; }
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
