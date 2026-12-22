using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using NSubstitute;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;
using Sussman.EntityFrameworkCore.Salesforce.Design;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

public class SalesforceScaffolderTests
{
    private static readonly SalesforceFieldDescription IdField = new()
    {
        Name = "Id",
        Type = "id",
        Nillable = false,
        Createable = false,
        Updateable = false,
        Label = "Record ID"
    };

    private static readonly SalesforceFieldDescription[] SystemFields =
    [
        new() { Name = "CreatedDate", Type = "datetime", Nillable = false, Createable = false, Updateable = false, Groupable = false },
        new() { Name = "LastModifiedDate", Type = "datetime", Nillable = false, Createable = false, Updateable = false, Groupable = false },
        new() { Name = "IsDeleted", Type = "boolean", Nillable = false, Createable = false, Updateable = false }
    ];

    private static readonly SalesforceObjectDescription Account = new()
    {
        Name = "Account",
        Fields = [
            IdField, .. SystemFields,
            new() { Name = "Name", Type = "string", Nillable = false, Label = "Account Name" },
            new() { Name = "Type", Type = "picklist", PicklistValues = [new("Customer - Direct"), new("Partner"), new("Old", Active: false)] },
            new() { Name = "AnnualRevenue", Type = "currency", Groupable = false },
            new() { Name = "Description", Type = "textarea", Groupable = false, Filterable = false, Sortable = false },
            new() { Name = "JigsawCompanyId", Type = "string", Createable = false, Updateable = false },
            new() { Name = "Regions__c", Type = "multipicklist", PicklistValues = [new("EMEA"), new("North America"), new("Old", Active: false)] },
            new() { Name = "NumberOfEmployees", Type = "int" },
            new() { Name = "BillingAddress", Type = "address", Createable = false, Updateable = false },
            new() { Name = "BillingCity", Type = "string", CompoundFieldName = "BillingAddress" },
            new() { Name = "Logo__c", Type = "base64" },
            new() { Name = "Anything__c", Type = "anyType" },
            new() { Name = "External_Key__c", Type = "string", ExternalId = true, Custom = true },
            new() { Name = "Score__c", Type = "double", Createable = false, Updateable = false, Calculated = true, Custom = true, Groupable = false },
            new() { Name = "Parent__c", Type = "reference", RelationshipName = "Parent__r", ReferenceTo = ["Account"], Custom = true },
            new() { Name = "Manager__c", Type = "reference", RelationshipName = "Manager__r", ReferenceTo = ["User"], Custom = true },
            new() { Name = "OwnerId", Type = "reference", Nillable = false, RelationshipName = "Owner", ReferenceTo = ["User"] },
            new() { Name = "RecordTypeId", Type = "reference", RelationshipName = "RecordType", ReferenceTo = ["RecordType"] }
        ],
        ChildRelationships = [
            new("Contacts", "Contact", "AccountId", CascadeDelete: true),
            new("Tasks", "Task", "WhatId", CascadeDelete: true),
            new("Children__r", "Account", "Parent__c"),
            new(null, "AccountHistory", "AccountId")
        ],
        Label = "Account",
        RecordTypeInfos = [
            new() { DeveloperName = "Enterprise", RecordTypeId = "012E", Name = "Enterprise Account" },
            new() { DeveloperName = "Small_Business", RecordTypeId = "012S" },
            new() { DeveloperName = "Retired", RecordTypeId = "012R", Active = false },
            new() { DeveloperName = "Master", RecordTypeId = "012000000000000AAA", Master = true }
        ]
    };

    private static readonly SalesforceObjectDescription Contact = new()
    {
        Name = "Contact",
        Fields = [
            IdField, .. SystemFields,
            new() { Name = "LastName", Type = "string", Nillable = false },
            new() { Name = "Birthdate", Type = "date" },
            new() { Name = "DoNotCall", Type = "boolean", Nillable = false },
            new() { Name = "AccountId", Type = "reference", RelationshipName = "Account", ReferenceTo = ["Account"] },
            new() { Name = "Legacy_Code__c", Type = "string", Createable = true, Updateable = false, Custom = true },
            new() { Name = "MailingAddress", Type = "address", Createable = false, Updateable = false, Label = "Mailing Address" },
            new() { Name = "MailingStreet", Type = "textarea", CompoundFieldName = "MailingAddress" },
            new() { Name = "MailingCity", Type = "string", CompoundFieldName = "MailingAddress" },
            new() { Name = "MailingLatitude", Type = "double", CompoundFieldName = "MailingAddress", Groupable = false },
            new() { Name = "MailingGeocodeAccuracy", Type = "picklist", Createable = false, Updateable = false, CompoundFieldName = "MailingAddress" },
            new() { Name = "Home_Address__c", Type = "address", Createable = false, Updateable = false, Custom = true },
            new() { Name = "Home_Address__Street__s", Type = "textarea", CompoundFieldName = "Home_Address__c", Custom = true },
            new() { Name = "Home_Address__City__s", Type = "string", CompoundFieldName = "Home_Address__c", Custom = true }
        ],
        ChildRelationships = [new("Tasks", "Task", "WhoId")]
    };

    private static readonly SalesforceObjectDescription Opportunity = new()
    {
        Name = "Opportunity",
        Fields = [
            IdField, .. SystemFields,
            new() { Name = "Name", Type = "string", Nillable = false },
            new() { Name = "Amount", Type = "currency", Groupable = false },
            new() { Name = "CloseDate", Type = "date", Nillable = false },
            new() { Name = "HasOpenActivity", Type = "boolean", Nillable = false, Createable = false, Updateable = false, Filterable = false, Sortable = false },
            new() { Name = "Notes__c", Type = "textarea", Custom = true, Groupable = false, Filterable = false },
            new() { Name = "AccountId", Type = "reference", RelationshipName = "Account", ReferenceTo = ["Account"] }
        ],
        ChildRelationships = [new("Tasks", "Task", "WhatId")]
    };

    private static readonly SalesforceObjectDescription Task = new()
    {
        Name = "Task",
        Fields = [
            IdField, .. SystemFields,
            new() { Name = "Subject", Type = "combobox" },
            new() { Name = "ActivityDate", Type = "date" },
            new() { Name = "Status", Type = "picklist", Nillable = false, PicklistValues = [new("Not Started"), new("In Progress"), new("Completed")] },
            new() { Name = "WhatId", Type = "reference", RelationshipName = "What", ReferenceTo = ["Account", "Opportunity"] },
            new() { Name = "WhoId", Type = "reference", RelationshipName = "Who", ReferenceTo = ["Contact", "Lead"] }
        ]
    };

    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();

    public SalesforceScaffolderTests()
    {
        foreach (var description in new[] { Account, Contact, Opportunity, Task })
        {
            _client.DescribeAsync(description.Name, Arg.Any<CancellationToken>()).Returns(description);
        }
    }

    private Task<IReadOnlyList<SalesforceScaffoldedFile>> ScaffoldAsync(
        bool enums = false, bool recordTypes = false, bool flatAddresses = false, bool dataAnnotations = false, bool apiNames = false, bool pluralize = true)
        => new SalesforceScaffolder(_client).ScaffoldAsync(new SalesforceScaffoldingOptions
        {
            Objects = ["Account", "Contact", "Opportunity", "Task"],
            Namespace = "Crm.Models",
            ContextName = "CrmContext",
            PicklistsAsEnums = enums,
            RecordTypes = recordTypes,
            FlattenAddresses = flatAddresses,
            UseDataAnnotations = dataAnnotations,
            UseApiNames = apiNames,
            PluralizeSets = pluralize
        });

    [Fact]
    public async Task A_child_that_needs_its_parent_and_is_deleted_with_it_is_required()
    {
        // CaseComment.ParentId isn't nillable or updateable: removing a comment from its case deletes it.
        _client.DescribeAsync("Case", Arg.Any<CancellationToken>()).Returns(new SalesforceObjectDescription
        {
            Name = "Case",
            Fields = [IdField, new() { Name = "ParentId", Type = "reference", RelationshipName = "Parent", ReferenceTo = ["Case"] }],
            ChildRelationships = [new("CaseComments", "CaseComment", "ParentId", CascadeDelete: true), new("Cases", "Case", "ParentId")]
        });
        _client.DescribeAsync("CaseComment", Arg.Any<CancellationToken>()).Returns(new SalesforceObjectDescription
        {
            Name = "CaseComment",
            Fields = [IdField, new() { Name = "ParentId", Type = "reference", Nillable = false, Createable = true, Updateable = false, RelationshipName = "Parent", ReferenceTo = ["Case"] }]
        });

        var files = await new SalesforceScaffolder(_client).ScaffoldAsync(new SalesforceScaffoldingOptions
        {
            Objects = ["Case", "CaseComment"], Namespace = "Desk.Models", ContextName = "DeskContext"
        });

        var context = files.Single(f => f.FileName == "DeskContext.cs").Content;
        Assert.Contains("b.HasOne(e => e.Parent).WithMany(p => p.CaseComments).HasForeignKey(e => e.ParentId).IsRequired().OnDelete(DeleteBehavior.Cascade);", context);
        Assert.Contains("b.HasOne(e => e.Parent).WithMany(p => p.Cases).HasForeignKey(e => e.ParentId);", context);
    }

    [Theory]
    [InlineData(false, false, false, false, false)]
    [InlineData(true, false, false, false, false)]
    [InlineData(false, true, false, false, false)]
    [InlineData(false, false, true, false, false)]
    [InlineData(false, false, false, true, false)]
    [InlineData(false, false, false, false, true)]
    [InlineData(true, true, false, true, true)]
    [InlineData(true, true, false, false, false, false)]
    [InlineData(true, true, false, true, true, false)]
    public async Task Scaffolded_code_compiles_and_matches_the_org(
        bool enums, bool recordTypes, bool flatAddresses, bool dataAnnotations, bool apiNames, bool pluralize = true)
    {
        var files = await ScaffoldAsync(enums, recordTypes, flatAddresses, dataAnnotations, apiNames, pluralize);

        await using var context = CreateContext(Compile(files), "Crm.Models.CrmContext");
        var result = await context.Database.ValidateSalesforceModelAsync();

        Assert.Empty(result.Issues);
    }

    [Fact]
    public async Task Record_types_become_derived_classes()
    {
        var files = await ScaffoldAsync(recordTypes: true);
        var account = files.Single(f => f.FileName == "Account.cs").Content;
        var context = files.Single(f => f.FileName == "CrmContext.cs").Content;

        Assert.Contains("public partial class AccountEnterprise : Account", account);
        Assert.Contains("public partial class AccountSmallBusiness : Account", account);
        Assert.DoesNotContain("Retired", account);
        Assert.DoesNotContain("AccountMaster", account);
        Assert.Contains("modelBuilder.Entity<AccountEnterprise>().HasSalesforceRecordType(\"Enterprise\");", context);
        Assert.Contains("modelBuilder.Entity<AccountSmallBusiness>().HasSalesforceRecordType(\"Small_Business\");", context);

        await using var compiled = CreateContext(Compile(files), "Crm.Models.CrmContext");
        var enterprise = compiled.Model.GetEntityTypes().Single(t => t.ClrType.Name == "AccountEnterprise");
        Assert.Equal("Account", enterprise.BaseType!.ClrType.Name);
    }

    [Fact]
    public async Task Generates_one_file_per_object_and_the_context()
    {
        var files = await ScaffoldAsync();

        Assert.Equal(["Account.cs", "Contact.cs", "Opportunity.cs", "SalesforceTask.cs", "Address.cs", "CrmContext.cs"], files.Select(f => f.FileName));
    }

    [Fact]
    public async Task Maps_fields_to_typed_properties()
    {
        var account = (await ScaffoldAsync()).Single(f => f.FileName == "Account.cs").Content;

        Assert.Contains("/// <summary>Account Name (<c>Name</c>).</summary>", account);
        Assert.Contains("public string Id { get; set; } = null!;", account);
        Assert.Contains("public string? Name { get; set; }", account);
        Assert.Contains("public decimal? AnnualRevenue { get; set; }", account);
        Assert.Contains("public int? NumberOfEmployees { get; set; }", account);
        Assert.Contains("public bool IsDeleted { get; set; }", account);
        Assert.Contains("public Address BillingAddress { get; set; } = new();", account);
        Assert.DoesNotContain("BillingCity", account);
        Assert.Contains("public byte[]? Logo { get; set; }", account);
        Assert.Contains("// Skipped: Anything__c (anyType) isn't supported by the provider.", account);
        Assert.Contains("public string? ExternalKey { get; set; }", account);
        Assert.Contains("public string? ParentId { get; set; }", account);
        Assert.Contains("public Account? Parent { get; set; }", account);
        Assert.Contains("public List<Account> Children { get; set; } = [];", account);
        Assert.Contains("public List<Contact> Contacts { get; set; } = [];", account);
        Assert.Contains("public List<SalesforceTask> Tasks { get; set; } = [];", account);

        // User isn't scaffolded: the lookup is kept as an Id, without a navigation.
        Assert.Contains("public string? OwnerId { get; set; }", account);
        Assert.DoesNotContain("Owner {", account);
    }

    [Fact]
    public async Task Data_annotations_map_names_and_generated_values_on_the_classes()
    {
        var files = await ScaffoldAsync(dataAnnotations: true);
        var account = files.Single(f => f.FileName == "Account.cs").Content;
        var task = files.Single(f => f.FileName == "SalesforceTask.cs").Content;
        var context = files.Single(f => f.FileName == "CrmContext.cs").Content;

        Assert.Contains("""
                [SalesforceField("External_Key__c")]
                [SalesforceExternalId]
                public string? ExternalKey { get; set; }
            """.ReplaceLineEndings(), account);
        Assert.Contains("""
                [SalesforceField("Score__c")]
                [DatabaseGenerated(DatabaseGeneratedOption.Computed)]
            """.ReplaceLineEndings(), account);
        Assert.Contains("[ConcurrencyCheck]", account);
        Assert.Contains("using System.ComponentModel.DataAnnotations.Schema;", account);
        Assert.Contains("[SalesforceObject(\"Task\")]", task);
        Assert.Contains("""
                [SalesforcePicklist("Not Started", "In Progress", "Completed")]
                public string? Status { get; set; }
            """.ReplaceLineEndings(), task);
        Assert.Contains("""
                [SalesforcePicklist("Customer - Direct", "Partner")]
                public string? Type { get; set; }
            """.ReplaceLineEndings(), account);

        // Only what has no attribute stays fluent: an address's members are configured in the context.
        Assert.DoesNotContain("HasSalesforceFieldName(\"External_Key__c\")", context);
        Assert.DoesNotContain("b.Property(e => e.Status).IsSalesforcePicklist()", context);
        Assert.DoesNotContain("b.Property(e => e.Type).IsSalesforcePicklist()", context);
        Assert.Contains("c.Property(a => a.GeocodeAccuracy).IsSalesforcePicklist().ValueGeneratedOnAddOrUpdate();", context);
        Assert.DoesNotContain("ToSalesforceObject", context);
        Assert.Contains("b.Property(e => e.LegacyCode).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);", context);
        Assert.Contains("b.HasOne(e => e.Parent)", context);
    }

    [Fact]
    public void Sets_never_take_DbContext_member_names_and_API_names_pluralize_before_their_suffix()
    {
        var singular = SalesforceScaffolder.Generate(
            [new SalesforceObjectDescription { Name = "Model__c", Fields = [IdField] }, new SalesforceObjectDescription { Name = "Set__c", Fields = [IdField] }],
            new SalesforceScaffoldingOptions { Objects = [], PluralizeSets = false });
        var context = singular.Single(f => f.FileName == "SalesforceContext.cs").Content;
        Assert.Contains("public DbSet<Model> Model2 => Set<Model>();", context);
        Assert.Contains("public DbSet<Set> Set2 => Set<Set>();", context);
        Compile(singular);

        var apiNamed = SalesforceScaffolder.Generate([new SalesforceObjectDescription
        {
            Name = "Invoice__c",
            Fields = [IdField,
                    new() { Name = "Status__c", Type = "picklist", PicklistValues = [new("Open")] }],
            RecordTypeInfos = [new() { DeveloperName = "Enterprise", RecordTypeId = "012E" }]
        }],
            new SalesforceScaffoldingOptions { Objects = [], UseApiNames = true, PicklistsAsEnums = true, RecordTypes = true });
        Assert.Contains("public DbSet<Invoice__c> Invoices__c => Set<Invoice__c>();", apiNamed.Single(f => f.FileName == "SalesforceContext.cs").Content);
        var invoice = apiNamed.Single(f => f.FileName == "Invoice__c.cs").Content;
        Assert.Contains("public partial class Invoice__c_Enterprise : Invoice__c", invoice);
        Assert.Contains("public enum Invoice__c_Status__c", invoice);
    }

    [Fact]
    public async Task API_names_and_singular_sets_can_be_kept()
    {
        var files = await ScaffoldAsync(apiNames: true, pluralize: false);
        var account = files.Single(f => f.FileName == "Account.cs").Content;
        var context = files.Single(f => f.FileName == "CrmContext.cs").Content;

        Assert.Contains("public string? External_Key__c { get; set; }", account);
        Assert.Contains("public Account? Parent__r { get; set; }", account);
        Assert.Contains("public List<Account> Children__r { get; set; } = [];", account);
        Assert.Contains("public Address BillingAddress { get; set; } = new();", account);
        Assert.Contains("public DbSet<Account> Account => Set<Account>();", context);
        Assert.Contains("public DbSet<SalesforceTask> SalesforceTask => Set<SalesforceTask>();", context);

        // Names match the fields and relationships: nothing to map.
        Assert.DoesNotContain("HasSalesforceFieldName(\"External_Key__c\")", context);
        Assert.DoesNotContain("HasSalesforceRelationshipName(\"Children__r\")", context);
    }

    [Fact]
    public async Task Compound_addresses_are_complex_properties_of_one_Address_type()
    {
        var files = await ScaffoldAsync();
        var address = files.Single(f => f.FileName == "Address.cs").Content;
        var contact = files.Single(f => f.FileName == "Contact.cs").Content;
        var context = files.Single(f => f.FileName == "CrmContext.cs").Content;

        // Every member of every address, in an address's order.
        Assert.Contains("""
            public partial record Address
            {
                public string? Street { get; set; }

                public string? City { get; set; }

                public decimal? Latitude { get; set; }

                public string? GeocodeAccuracy { get; set; }
            }
            """.ReplaceLineEndings(), address);
        Assert.Contains("public Address MailingAddress { get; set; } = new();", contact);
        Assert.Contains("public Address HomeAddress { get; set; } = new();", contact);
        Assert.DoesNotContain("MailingCity", contact);

        // Standard addresses by prefix; members they lack ignored; custom addresses' components named.
        Assert.Contains("""
                        b.ComplexProperty(e => e.BillingAddress, c =>
                        {
                            c.HasSalesforceFieldPrefix("Billing");
                            c.Ignore("Street");
                            c.Ignore("Latitude");
                            c.Ignore("GeocodeAccuracy");
                        });
            """.ReplaceLineEndings(), context);
        // A picklist: its text ranges are refused.
        Assert.Contains("c.Property(a => a.GeocodeAccuracy).IsSalesforcePicklist().ValueGeneratedOnAddOrUpdate();", context);
        Assert.Contains("c.Property(a => a.Street).HasSalesforceFieldName(\"Home_Address__Street__s\");", context);
        Assert.Contains("c.Property(a => a.City).HasSalesforceFieldName(\"Home_Address__City__s\");", context);

        // Members of the complex type are queried as the component fields.
        await using var compiled = CreateContext(Compile(files), "Crm.Models.CrmContext");
        var contacts = (IQueryable<object>)compiled.GetType().GetProperty("Contacts")!.GetValue(compiled)!;
        var soql = contacts.ToQueryString();
        Assert.All(["MailingStreet", "MailingCity", "MailingLatitude", "MailingGeocodeAccuracy", "Home_Address__Street__s", "Home_Address__City__s"],
            field => Assert.Matches($@"[ ,]{field}[, ]", soql));
        Assert.DoesNotContain("MailingAddress", soql);
    }

    [Fact]
    public async Task Addresses_can_stay_flat()
    {
        var files = await ScaffoldAsync(flatAddresses: true);

        Assert.Contains("public string? BillingCity { get; set; }", files.Single(f => f.FileName == "Account.cs").Content);
        Assert.DoesNotContain(files, f => f.FileName == "Address.cs");
    }

    [Fact]
    public void Objects_are_selected_by_name_pattern_and_custom()
    {
        IReadOnlyList<SalesforceObjectSummary> org =
        [
            new() { Name = "Account" }, new() { Name = "AccountShare" }, new() { Name = "AccountHistory" }, new() { Name = "Contact" },
            new() { Name = "Invoice__c", Custom = true }, new() { Name = "Invoice_Line__c", Custom = true }, new() { Name = "Invoice__Share", Custom = true },
            new() { Name = "Settings__c", Custom = true, CustomSetting = true }, new() { Name = "Hidden__c", Custom = true, Queryable = false },
            new() { Name = "Old__c", Custom = true, DeprecatedAndHidden = true }, new() { Name = "Config__mdt", Custom = true }
        ];

        Assert.Equal(["Account", "AccountHistory", "AccountShare"], SalesforceScaffolder.SelectObjects(org, ["account*"], false));
        Assert.Equal(["Account", "AccountHistory"], SalesforceScaffolder.SelectObjects(org, ["Account*", "!*Share"], false));
        Assert.Equal(["Contact", "Invoice_Line__c", "Invoice__c"], SalesforceScaffolder.SelectObjects(org, ["contact"], true));
        Assert.Equal(["Invoice__c"], SalesforceScaffolder.SelectObjects(org, ["!Invoice_Line__c"], true));
        Assert.Equal(["Account", "Custom__c"], SalesforceScaffolder.SelectObjects(null, ["Account", "Custom__c", "Account"], false));
        Assert.Throws<InvalidOperationException>(() => SalesforceScaffolder.SelectObjects(org, ["Nope*"], false));
    }

    [Fact]
    public async Task Patterns_are_expanded_from_the_org()
    {
        _client.DescribeGlobalAsync(Arg.Any<CancellationToken>()).Returns([new SalesforceObjectSummary
        {
            Name = "Account"
        }, new SalesforceObjectSummary { Name = "Contact" }]);

        var files = await new SalesforceScaffolder(_client).ScaffoldAsync(new SalesforceScaffoldingOptions { Objects = ["Acc*"] });

        Assert.Contains(files, f => f.FileName == "Account.cs");
        Assert.DoesNotContain(files, f => f.FileName == "Contact.cs");

        // Plain names need no global describe.
        _client.ClearReceivedCalls();
        await new SalesforceScaffolder(_client).ScaffoldAsync(new SalesforceScaffoldingOptions { Objects = ["Contact"] });
        await _client.DidNotReceiveWithAnyArgs().DescribeGlobalAsync(default);
    }

    [Fact]
    public async Task Regenerating_replaces_only_files_that_are_still_as_generated()
    {
        var directory = Path.Combine(Path.GetTempPath(), "efcore-scaffold-" + Guid.NewGuid().ToString("N"));
        try
        {
            var files = await ScaffoldAsync();
            Assert.All(await SalesforceScaffoldedFiles.WriteAsync(files, directory), r => Assert.Equal(ScaffoldedFileOutcome.Written, r.Outcome));
            Assert.All(files, f => Assert.Equal((true, false), SalesforceScaffoldedFiles.Inspect(f.Content)));

            // Edited, hand-written, line endings changed by git, and a file of an object no longer scaffolded.
            var accountPath = Path.Combine(directory, "Account.cs");
            await File.WriteAllTextAsync(accountPath, (await File.ReadAllTextAsync(accountPath)).Replace("public string? Name", "public string Name"));
            await File.WriteAllTextAsync(Path.Combine(directory, "Address.cs"), "public record Address(string Street);");
            var contactPath = Path.Combine(directory, "Contact.cs");
            await File.WriteAllTextAsync(contactPath, "\uFEFF" + (await File.ReadAllTextAsync(contactPath)).ReplaceLineEndings("\r\n"));
            var stale = files.Single(f => f.FileName == "Opportunity.cs");
            await File.WriteAllTextAsync(Path.Combine(directory, "Old.cs"), stale.Content);

            // The org changed: the context differs.
            var regenerated = files.Select(f => f.FileName == "CrmContext.cs" ? f with { Content = SalesforceScaffoldedFiles.Stamp(f.Content + "// changed\n") } : f).ToList();

            // By default, nothing is written while some files are kept: half-regenerated code may not compile.
            var held = (await SalesforceScaffoldedFiles.WriteAsync(regenerated, directory)).ToDictionary(r => Path.GetFileName(r.Path), r => r.Outcome);
            Assert.Equal(ScaffoldedFileOutcome.NotWritten, held["CrmContext.cs"]);
            Assert.Equal(ScaffoldedFileOutcome.SkippedEdited, held["Account.cs"]);
            Assert.DoesNotContain("// changed", await File.ReadAllTextAsync(Path.Combine(directory, "CrmContext.cs")));

            var outcomes = (await SalesforceScaffoldedFiles.WriteAsync(regenerated, directory, writePartially: true)).ToDictionary(r => Path.GetFileName(r.Path), r => r.Outcome);

            Assert.Equal(ScaffoldedFileOutcome.SkippedEdited, outcomes["Account.cs"]);
            Assert.Equal(ScaffoldedFileOutcome.SkippedNotGenerated, outcomes["Address.cs"]);
            // Only line endings and a byte order mark differ: not an edit.
            Assert.Equal(ScaffoldedFileOutcome.Unchanged, outcomes["Contact.cs"]);
            Assert.Equal(ScaffoldedFileOutcome.Unchanged, outcomes["Opportunity.cs"]);
            Assert.Equal(ScaffoldedFileOutcome.Written, outcomes["CrmContext.cs"]);
            Assert.Equal(ScaffoldedFileOutcome.Stale, outcomes["Old.cs"]);
            Assert.Contains("public string Name", await File.ReadAllTextAsync(accountPath));
            Assert.Contains("// changed", await File.ReadAllTextAsync(Path.Combine(directory, "CrmContext.cs")));

            // Forced: everything is replaced.
            var forced = (await SalesforceScaffoldedFiles.WriteAsync(regenerated, directory, force: true)).ToDictionary(r => Path.GetFileName(r.Path), r => r.Outcome);
            Assert.Equal(ScaffoldedFileOutcome.Written, forced["Account.cs"]);
            Assert.Equal(ScaffoldedFileOutcome.Written, forced["Address.cs"]);
            Assert.Equal(files.Single(f => f.FileName == "Account.cs").Content, await File.ReadAllTextAsync(accountPath));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static SalesforceObjectDescription Invoice(bool changed) => new()
    {
        Name = "Invoice__c",
        Fields = [
            IdField, .. SystemFields,
            new() { Name = "Name", Type = "string", Nillable = false, Label = "Invoice Number" },
            new() { Name = "Amount__c", Type = "currency", Custom = true },
            new() { Name = "Status__c", Type = "picklist", Custom = true, PicklistValues = changed ? [new("Open"), new("Paid"), new("Overdue")] : [new("Open"), new("Paid")] },
            .. changed
                ? new SalesforceFieldDescription[]
                {
                    new() { Name = "Due_Date__c", Type = "date", Custom = true },
                    new() { Name = "Customer__c", Type = "reference", RelationshipName = "Customer__r", ReferenceTo = ["Customer__c"], Custom = true }
                }
                : [new() { Name = "Notes__c", Type = "textarea", Custom = true }]
        ]
    };

    private static readonly SalesforceObjectDescription Customer = new()
    {
        Name = "Customer__c",
        Fields = [IdField, .. SystemFields, new() { Name = "Name", Type = "string", Nillable = false }]
    };

    private static readonly SalesforceObjectDescription Payment = new()
    {
        Name = "Payment__c",
        Fields = [IdField, .. SystemFields, new() { Name = "Name", Type = "string", Nillable = false }, new() { Name = "Paid_On__c", Type = "date", Custom = true }]
    };

    private static IReadOnlyList<SalesforceScaffoldedFile> Billing(bool changed)
        => SalesforceScaffolder.Generate(changed ? [Invoice(true), Customer, Payment] : [Invoice(false), Customer],
            new SalesforceScaffoldingOptions { Objects = [], PicklistsAsEnums = true, ContextName = "BillingContext", Namespace = "Billing" });

    [Fact]
    public async Task Merging_adds_the_org_s_changes_to_edited_files_and_keeps_the_edits()
    {
        var directory = Path.Combine(Path.GetTempPath(), "efcore-scaffold-" + Guid.NewGuid().ToString("N"));
        try
        {
            await SalesforceScaffoldedFiles.WriteAsync(Billing(false), directory);

            // Edited: a property's type, a method, an enum's last value without its comma, and a configuration line.
            var invoicePath = Path.Combine(directory, "Invoice.cs");
            await File.WriteAllTextAsync(invoicePath, (await File.ReadAllTextAsync(invoicePath))
                .Replace("public decimal? Amount { get; set; }", "public decimal Amount { get; set; }")
                .Replace("    public string? Notes { get; set; }", "    public string? Notes { get; set; }\n\n    public bool IsLarge() => Amount > 1000m;\n\n    public string Label => Name + \" \" + Amount;")
                .Replace("    Paid,", "    Paid"));
            var contextPath = Path.Combine(directory, "BillingContext.cs");
            await File.WriteAllTextAsync(contextPath, (await File.ReadAllTextAsync(contextPath))
                .Replace("            b.Property(e => e.Status).HasSalesforceFieldName(\"Status__c\");",
                    "            b.Property(e => e.Status).HasSalesforceFieldName(\"Status__c\");\n            b.Property(e => e.Name).HasMaxLength(80);"));

            // The org changed: a date and a lookup on invoices, a picklist value, a new object, a field gone.
            var regenerated = Billing(true);
            var results = (await SalesforceScaffoldedFiles.WriteWithDetailsAsync(regenerated, directory, false, false, merge: true, CancellationToken.None))
                .ToDictionary(r => Path.GetFileName(r.Path));

            Assert.Equal(ScaffoldedFileOutcome.Merged, results["Invoice.cs"].Outcome);
            Assert.Equal(ScaffoldedFileOutcome.Merged, results["BillingContext.cs"].Outcome);
            Assert.Equal(ScaffoldedFileOutcome.Written, results["Payment.cs"].Outcome);
            Assert.Equal(["Invoice.DueDate", "Invoice.CustomerId", "Invoice.Customer", "InvoiceStatus.Overdue"], results["Invoice.cs"].Added);
            Assert.Equal(["Invoice.Notes"], results["Invoice.cs"].NotRegenerated);
            Assert.Equal(
                ["BillingContext.Payments", "Invoice.DueDate configuration", "Invoice.CustomerId configuration", "Invoice.Customer configuration", "Payment configuration"],
                results["BillingContext.cs"].Added);

            var invoice = await File.ReadAllTextAsync(invoicePath);
            Assert.Contains("public decimal Amount { get; set; }", invoice);
            Assert.Contains("public bool IsLarge() => Amount > 1000m;", invoice);
            Assert.Contains("public string? Notes { get; set; }", invoice);
            Assert.Contains("public DateOnly? DueDate { get; set; }", invoice);
            Assert.Contains("    Paid,\n    Overdue,".ReplaceLineEndings(), invoice.ReplaceLineEndings());
            var context = await File.ReadAllTextAsync(contextPath);
            Assert.Contains("b.Property(e => e.Name).HasMaxLength(80);", context);
            Assert.Contains("b.HasOne(e => e.Customer).WithMany().HasForeignKey(e => e.CustomerId);", context);
            Assert.Contains("modelBuilder.Entity<Payment>(b =>", context);
            Assert.True(context.IndexOf("modelBuilder.Entity<Payment>", StringComparison.Ordinal) < context.IndexOf("OnModelCreatingPartial(modelBuilder);", StringComparison.Ordinal));

            // Still edited (not overwritten by the next run without merge), and it compiles into a working model.
            Assert.Equal((true, true), SalesforceScaffoldedFiles.Inspect(invoice));
            var merged = Directory.GetFiles(directory).Select(f => new SalesforceScaffoldedFile(Path.GetFileName(f), File.ReadAllText(f))).ToList();
            await using var compiled = CreateContext(Compile(merged), "Billing.BillingContext");
            var invoices = (IQueryable<object>)compiled.GetType().GetProperty("Invoices")!.GetValue(compiled)!;
            var soql = invoices.Include("Customer").ToQueryString();
            Assert.Contains("Due_Date__c", soql);
            Assert.Contains("Customer__r.", soql);

            // Merging again adds nothing.
            var again = await SalesforceScaffoldedFiles.WriteWithDetailsAsync(regenerated, directory, false, false, merge: true, CancellationToken.None);
            Assert.All(again.Where(r => r.Path.EndsWith("Invoice.cs") || r.Path.EndsWith("BillingContext.cs")), r => Assert.Equal(ScaffoldedFileOutcome.Unchanged, r.Outcome));
            Assert.Equal(invoice, await File.ReadAllTextAsync(invoicePath));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Merged_flags_values_get_bits_of_their_own()
    {
        IReadOnlyList<SalesforceScaffoldedFile> Generate(params string[] values) => SalesforceScaffolder.Generate(
            [new SalesforceObjectDescription
            {
                Name = "Lead",
                Fields = [IdField, new() { Name = "Regions__c", Type = "multipicklist", Custom = true, PicklistValues = values.Select(v => new SalesforcePicklistValue(v)).ToList() }]
            }],
            new SalesforceScaffoldingOptions { Objects = [], PicklistsAsEnums = true, ContextName = "LeadsContext" });
        var directory = Path.Combine(Path.GetTempPath(), "efcore-scaffold-" + Guid.NewGuid().ToString("N"));
        try
        {
            await SalesforceScaffoldedFiles.WriteAsync(Generate("A", "B"), directory);
            var leadPath = Path.Combine(directory, "Lead.cs");
            await File.WriteAllTextAsync(leadPath, (await File.ReadAllTextAsync(leadPath)).Replace("public partial class Lead\n{", "public partial class Lead\n{\n    // mine").Replace("public partial class Lead\r\n{", "public partial class Lead\r\n{\r\n    // mine"));

            // The org removed A and added C: generated, C takes B's bit and B takes A's.
            await SalesforceScaffoldedFiles.WriteAsync(Generate("B", "C"), directory, false, false, merge: true);

            var lead = await File.ReadAllTextAsync(leadPath);
            Assert.Contains("A = 1L << 0,", lead);
            Assert.Contains("B = 1L << 1,", lead);
            Assert.Contains("C = 1L << 2,", lead);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Picklist_enums_declare_the_values_in_the_field_s_order_and_merging_appends_new_ones()
    {
        // Salesforce sorts a picklist by its values' order in the field's definition (the describe's order), not
        // alphabetically, and the in-memory org and client-side orderings sort an enum picklist in the enum's order.
        // Merging (--merge) appends new values, keeping the existing members' values.
        IReadOnlyList<SalesforceScaffoldedFile> Generate(params string[] values) => SalesforceScaffolder.Generate(
            [new SalesforceObjectDescription
            {
                Name = "Opportunity",
                Fields = [IdField, new() { Name = "StageName", Type = "picklist", PicklistValues = values.Select(v => new SalesforcePicklistValue(v)).ToList() }]
            }],
            new SalesforceScaffoldingOptions { Objects = [], PicklistsAsEnums = true, ContextName = "SalesContext" });
        static int[] Positions(string code, params string[] members) => members.Select(m => code.IndexOf($"    {m},", StringComparison.Ordinal)).ToArray();

        var generated = Generate("Prospecting", "Needs Analysis", "Closed Won", "Closed Lost").Single(f => f.FileName == "Opportunity.cs").Content;
        var positions = Positions(generated, "Prospecting", "NeedsAnalysis", "ClosedWon", "ClosedLost");
        Assert.All(positions, p => Assert.True(p > 0));
        Assert.Equal(positions.Order(), positions);

        var directory = Path.Combine(Path.GetTempPath(), "efcore-scaffold-" + Guid.NewGuid().ToString("N"));
        try
        {
            await SalesforceScaffoldedFiles.WriteAsync(Generate("Prospecting", "Closed Won"), directory);
            var path = Path.Combine(directory, "Opportunity.cs");
            await File.WriteAllTextAsync(path, (await File.ReadAllTextAsync(path)).Replace("public partial class Opportunity\n{", "public partial class Opportunity\n{\n    // mine")
                .Replace("public partial class Opportunity\r\n{", "public partial class Opportunity\r\n{\r\n    // mine"));

            // The org added values before, between and after the existing ones. Merging appends them, so the existing
            // members keep their values (inserting would renumber the later ones, or collide with explicit values); the
            // enum is then out of the org's order until it's regenerated without --merge.
            await SalesforceScaffoldedFiles.WriteAsync(Generate("Lead", "Prospecting", "Needs Analysis", "Closed Won", "Closed Lost"), directory, false, false, merge: true);

            var merged = await File.ReadAllTextAsync(path);
            Assert.Contains("// mine", merged);
            var mergedPositions = Positions(merged, "Prospecting", "ClosedWon", "Lead", "NeedsAnalysis", "ClosedLost");
            Assert.All(mergedPositions, p => Assert.True(p > 0, merged));
            Assert.Equal(mergedPositions.Order(), mergedPositions);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task String_picklists_list_their_active_values_in_the_field_s_order_and_merging_appends_new_ones(bool dataAnnotations)
    {
        // Salesforce sorts a picklist in its values' order (the describe's), which the in-memory org and client-side
        // orderings follow when the model lists them. Merging (--merge) writes the marker's values in the field's order.
        IReadOnlyList<SalesforceScaffoldedFile> Generate(params string[] values) => SalesforceScaffolder.Generate(
            [new SalesforceObjectDescription
            {
                Name = "Opportunity",
                Fields = [
                    IdField,
                    new() { Name = "StageName", Type = "picklist", PicklistValues = [.. values.Select(v => new SalesforcePicklistValue(v)), new("Retired", Active: false)] },
                    // Values that repeat (as StateCode's across countries): no list orders it.
                    new() { Name = "Region__c", Type = "picklist", Custom = true, PicklistValues = [new("AL"), new("AK"), new("AL")] }
                ]
            }],
            new SalesforceScaffoldingOptions { Objects = [], ContextName = "SalesContext", Namespace = "Sales", UseDataAnnotations = dataAnnotations });
        string Code(IReadOnlyList<SalesforceScaffoldedFile> files) => files.Single(f => f.FileName == (dataAnnotations ? "Opportunity.cs" : "SalesContext.cs")).Content;

        var generated = Code(Generate("Prospecting", "Needs Analysis", "Closed Won"));
        Assert.Contains(dataAnnotations
            ? "[SalesforcePicklist(\"Prospecting\", \"Needs Analysis\", \"Closed Won\")]"
            : "b.Property(e => e.StageName).IsSalesforcePicklist(\"Prospecting\", \"Needs Analysis\", \"Closed Won\");", generated);
        Assert.Contains(dataAnnotations ? "[SalesforcePicklist]" : ".IsSalesforcePicklist();", generated);
        Assert.DoesNotContain("Retired", generated);

        var directory = Path.Combine(Path.GetTempPath(), "efcore-scaffold-" + Guid.NewGuid().ToString("N"));
        try
        {
            await SalesforceScaffoldedFiles.WriteAsync(Generate("Prospecting", "Closed Won"), directory);
            var path = Path.Combine(directory, dataAnnotations ? "Opportunity.cs" : "SalesContext.cs");
            // An edit: a value of the user's own.
            await File.WriteAllTextAsync(path, (await File.ReadAllTextAsync(path)).Replace("\"Closed Won\")", "\"Closed Won\", \"Mine\")") + "// mine" + Environment.NewLine);
            string Marker(params string[] values)
                => (dataAnnotations ? "[SalesforcePicklist(" : "IsSalesforcePicklist(") + string.Join(", ", values.Select(v => $"\"{v}\"")) + ")";
            IReadOnlyList<string> Added(IReadOnlyList<ScaffoldedFileResult> results)
                => results.Single(r => r.Path.EndsWith(Path.GetFileName(path), StringComparison.Ordinal)).Added;

            // The org added values before and between the existing ones: the list is written in the field's order, the order
            // it sorts in (an enum's new members are appended instead, so that the others keep their values), with the
            // values the org doesn't have after them.
            var results = await SalesforceScaffoldedFiles.WriteWithDetailsAsync(
                Generate("Lead", "Prospecting", "Needs Analysis", "Closed Won"), directory, false, false, merge: true, CancellationToken.None);

            var merged = await File.ReadAllTextAsync(path);
            Assert.Contains("// mine", merged);
            Assert.Contains(Marker("Lead", "Prospecting", "Needs Analysis", "Closed Won", "Mine"), merged);
            Assert.Contains("Opportunity.StageName picklist value \"Lead\"", Added(results));

            // The org reordered them: so is the list.
            results = await SalesforceScaffoldedFiles.WriteWithDetailsAsync(
                Generate("Closed Won", "Lead", "Prospecting", "Needs Analysis"), directory, false, false, merge: true, CancellationToken.None);
            Assert.Contains(Marker("Closed Won", "Lead", "Prospecting", "Needs Analysis", "Mine"), await File.ReadAllTextAsync(path));
            Assert.Equal(["Opportunity.StageName picklist values in the field's order"], Added(results));
            // Nothing changed: nothing merged.
            results = await SalesforceScaffoldedFiles.WriteWithDetailsAsync(
                Generate("Closed Won", "Lead", "Prospecting", "Needs Analysis"), directory, false, false, merge: true, CancellationToken.None);
            Assert.Empty(Added(results));

            // A marker written without values (by an earlier version) gets them all.
            merged = await File.ReadAllTextAsync(path);
            await File.WriteAllTextAsync(path, merged.Replace(Marker("Closed Won", "Lead", "Prospecting", "Needs Analysis", "Mine"),
                dataAnnotations ? "[SalesforcePicklist" : "IsSalesforcePicklist()"));
            Assert.Contains(dataAnnotations ? "[SalesforcePicklist]" : "IsSalesforcePicklist();", await File.ReadAllTextAsync(path));
            await SalesforceScaffoldedFiles.WriteAsync(Generate("Prospecting", "Closed Won"), directory, false, false, merge: true);
            Assert.Contains(Marker("Prospecting", "Closed Won"), await File.ReadAllTextAsync(path));

            if (!dataAnnotations)
            {
                // The marker in a later line configuring the same property.
                await File.WriteAllTextAsync(path, (await File.ReadAllTextAsync(path)).Replace(
                    "b.Property(e => e.StageName).IsSalesforcePicklist(\"Prospecting\", \"Closed Won\");",
                    "b.Property(e => e.StageName).HasMaxLength(255);" + Environment.NewLine + "            b.Property(e => e.StageName).IsSalesforcePicklist(\"Prospecting\");"));
                await SalesforceScaffoldedFiles.WriteAsync(Generate("Prospecting", "Closed Won"), directory, false, false, merge: true);
                var split = await File.ReadAllTextAsync(path);
                Assert.Contains("b.Property(e => e.StageName).HasMaxLength(255);", split);
                Assert.Contains("b.Property(e => e.StageName).IsSalesforcePicklist(\"Prospecting\", \"Closed Won\");", split);
            }

            // Still a model that builds.
            var files = Directory.GetFiles(directory).Select(f => new SalesforceScaffoldedFile(Path.GetFileName(f), File.ReadAllText(f))).ToList();
            await using var compiled = CreateContext(Compile(files), "Sales.SalesContext");
            Assert.Equal(["Prospecting", "Closed Won"],
                compiled.Model.GetEntityTypes().Single().FindProperty("StageName")!.GetSalesforcePicklistValues());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Merging_configures_what_the_context_doesn_t_yet_and_keeps_edited_lines()
    {
        var directory = Path.Combine(Path.GetTempPath(), "efcore-scaffold-" + Guid.NewGuid().ToString("N"));
        try
        {
            await SalesforceScaffoldedFiles.WriteAsync(Billing(false), directory);
            var contextPath = Path.Combine(directory, "BillingContext.cs");
            await File.WriteAllTextAsync(contextPath, (await File.ReadAllTextAsync(contextPath))
                .Replace("b.Property(e => e.Status).HasSalesforceFieldName(\"Status__c\");", "b.Property(e => e.Status).HasSalesforceFieldName(\"Status__c\").IsRequired();"));

            // An earlier run wrote the entities (--keep-edited) but kept the edited context: its members are on disk already.
            await SalesforceScaffoldedFiles.WriteAsync(Billing(true), directory, writePartially: true);
            Assert.Contains("DueDate", await File.ReadAllTextAsync(Path.Combine(directory, "Invoice.cs")));

            await SalesforceScaffoldedFiles.WriteAsync(Billing(true), directory, false, false, merge: true);

            var context = await File.ReadAllTextAsync(contextPath);
            Assert.Contains("b.Property(e => e.DueDate).HasSalesforceFieldName(\"Due_Date__c\");", context);
            Assert.Contains("b.HasOne(e => e.Customer).WithMany().HasForeignKey(e => e.CustomerId);", context);

            // The edited line is the only one for Status.
            Assert.Single(System.Text.RegularExpressions.Regex.Matches(context, @"e => e\.Status\)"));
            Assert.Contains(".IsRequired();", context);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Members_moved_to_a_partial_class_aren_t_merged_back()
    {
        var directory = Path.Combine(Path.GetTempPath(), "efcore-scaffold-" + Guid.NewGuid().ToString("N"));
        try
        {
            await SalesforceScaffoldedFiles.WriteAsync(Billing(false), directory);
            var invoicePath = Path.Combine(directory, "Invoice.cs");
            await File.WriteAllTextAsync(invoicePath, (await File.ReadAllTextAsync(invoicePath)).Replace("public decimal? Amount", "public decimal Amount"));
            await File.WriteAllTextAsync(Path.Combine(directory, "InvoiceExtensions.cs"),
                "using System;\n\nnamespace Billing;\n\npublic partial class Invoice\n{\n    public DateOnly? DueDate { get; set; }\n}\n");

            var results = (await SalesforceScaffoldedFiles.WriteWithDetailsAsync(Billing(true), directory, false, false, merge: true, CancellationToken.None))
                .ToDictionary(r => Path.GetFileName(r.Path));

            Assert.DoesNotContain("Invoice.DueDate", results["Invoice.cs"].Added);
            Assert.Contains("Invoice.CustomerId", results["Invoice.cs"].Added);
            var merged = Directory.GetFiles(directory).Select(f => new SalesforceScaffoldedFile(Path.GetFileName(f), File.ReadAllText(f))).ToList();
            await using var compiled = CreateContext(Compile(merged), "Billing.BillingContext");
            var invoices = (IQueryable<object>)compiled.GetType().GetProperty("Invoices")!.GetValue(compiled)!;
            Assert.Contains("Due_Date__c", invoices.ToQueryString());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task An_edited_file_that_doesn_t_parse_is_kept_as_it_is()
    {
        var directory = Path.Combine(Path.GetTempPath(), "efcore-scaffold-" + Guid.NewGuid().ToString("N"));
        try
        {
            await SalesforceScaffoldedFiles.WriteAsync(Billing(false), directory);
            var invoicePath = Path.Combine(directory, "Invoice.cs");
            var broken = (await File.ReadAllTextAsync(invoicePath)).Replace("public string? Notes { get; set; }", "public string? Notes { get; set; ");
            await File.WriteAllTextAsync(invoicePath, broken);

            var results = (await SalesforceScaffoldedFiles.WriteAsync(Billing(true), directory, false, false, merge: true)).ToDictionary(r => Path.GetFileName(r.Path), r => r.Outcome);

            Assert.Equal(ScaffoldedFileOutcome.SkippedEdited, results["Invoice.cs"]);
            Assert.Equal(ScaffoldedFileOutcome.NotWritten, results["BillingContext.cs"]);
            Assert.Equal(broken, await File.ReadAllTextAsync(invoicePath));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Files_of_older_versions_and_other_contexts_are_recognized()
    {
        var directory = Path.Combine(Path.GetTempPath(), "efcore-scaffold-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(directory);
            var files = await ScaffoldAsync();

            // Generated by an earlier version (no hash), and one with a license comment above the header.
            await File.WriteAllTextAsync(Path.Combine(directory, "Account.cs"),
                "// <auto-generated>\n//   Scaffolded from Salesforce metadata by Sussman.EntityFrameworkCore.Salesforce.Design.\n// </auto-generated>\npublic class Account { }\n");
            await File.WriteAllTextAsync(Path.Combine(directory, "Contact.cs"),
                "// Copyright (c) Acme.\n// <auto-generated>\n//   Scaffolded from Salesforce metadata by Sussman.EntityFrameworkCore.Salesforce.Design.\n// </auto-generated>\npublic class Contact { }\n");

            // Another context's file, and a file of this context no longer generated.
            var other = SalesforceScaffolder.Generate([Opportunity], new SalesforceScaffoldingOptions { Objects = [], ContextName = "SalesContext" });
            await File.WriteAllTextAsync(Path.Combine(directory, "SalesContext.cs"), other.Single(f => f.FileName == "SalesContext.cs").Content);
            await File.WriteAllTextAsync(Path.Combine(directory, "Lead.cs"), files.Single(f => f.FileName == "Opportunity.cs").Content);

            var outcomes = (await SalesforceScaffoldedFiles.WriteAsync(files, directory)).ToDictionary(r => Path.GetFileName(r.Path), r => r.Outcome);

            Assert.Equal(ScaffoldedFileOutcome.Written, outcomes["Account.cs"]);
            Assert.Equal(ScaffoldedFileOutcome.Written, outcomes["Contact.cs"]);
            Assert.Equal(ScaffoldedFileOutcome.Stale, outcomes["Lead.cs"]);
            Assert.False(outcomes.ContainsKey("SalesContext.cs"));
            Assert.Equal("Crm.Models.CrmContext", SalesforceScaffoldedFiles.ContextOf(files[0].Content));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void The_address_type_can_be_named_and_is_only_generated_when_used()
    {
        var named = SalesforceScaffolder.Generate([Account], new SalesforceScaffoldingOptions { Objects = [], AddressTypeName = "PostalAddress" });
        Assert.Contains("public PostalAddress BillingAddress { get; set; } = new();", named.Single(f => f.FileName == "Account.cs").Content);
        Assert.Contains(named, f => f.FileName == "PostalAddress.cs");
        Compile(named);

        // Only a deprecated address: no Address type.
        var deprecated = SalesforceScaffolder.Generate(
        [
            new SalesforceObjectDescription
            {
                Name = "Site__c",
                Fields = [
                    IdField,
                    new() { Name = "Old_Address__c", Type = "address", DeprecatedAndHidden = true },
                    new() { Name = "Old_Address__City__s", Type = "string", CompoundFieldName = "Old_Address__c", DeprecatedAndHidden = true }
                ]
            }
        ], new SalesforceScaffoldingOptions { Objects = [] });
        Assert.DoesNotContain(deprecated, f => f.FileName == "Address.cs");
    }

    [Theory]
    [InlineData(new[] { "!Account" }, false, "removed every object")]
    [InlineData(new string[0], true, "no queryable custom objects")]
    [InlineData(new[] { "Nope*" }, false, "nothing in the org matches Nope*")]
    public void Empty_selections_say_why(string[] entries, bool allCustom, string message)
    {
        IReadOnlyList<SalesforceObjectSummary> org = [new() { Name = "Account" }];
        var selected = entries.Contains("!Account") ? new[] { "Account", "!Account" } : entries;

        var exception = Assert.Throws<InvalidOperationException>(() => SalesforceScaffolder.SelectObjects(org, selected, allCustom));

        Assert.Contains(message, exception.Message);
    }

    [Fact]
    public async Task Configures_names_generated_values_and_relationships()
    {
        var context = (await ScaffoldAsync()).Single(f => f.FileName == "CrmContext.cs").Content;

        Assert.Contains("public DbSet<SalesforceTask> SalesforceTasks => Set<SalesforceTask>();", context);
        Assert.Contains("b.ToSalesforceObject(\"Task\");", context);
        Assert.Contains("b.Property(e => e.LastModifiedDate).IsConcurrencyToken();", context);
        Assert.Contains("b.Property(e => e.ExternalKey).HasSalesforceFieldName(\"External_Key__c\").IsSalesforceExternalId();", context);
        Assert.Contains("b.Property(e => e.Score).HasSalesforceFieldName(\"Score__c\").ValueGeneratedOnAddOrUpdate().IsSalesforceGroupable(false);", context);
        Assert.Contains("b.Property(e => e.IsDeleted).ValueGeneratedOnAddOrUpdate();", context);

        // Picklists as strings are marked, so that their text ranges (which Salesforce evaluates inconsistently) are refused,
        // with their active values in the field's order, which orders them on the client and in the in-memory org.
        Assert.Contains("b.Property(e => e.Type).IsSalesforcePicklist(\"Customer - Direct\", \"Partner\");", context);
        Assert.Contains("b.Property(e => e.Status).IsSalesforcePicklist(\"Not Started\", \"In Progress\", \"Completed\");", context);
        Assert.DoesNotContain("[SalesforcePicklist]", (await ScaffoldAsync()).Single(f => f.FileName == "SalesforceTask.cs").Content);
        Assert.Contains("b.Property(e => e.LegacyCode).HasSalesforceFieldName(\"Legacy_Code__c\").Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);", context);
        Assert.Contains("b.HasOne(e => e.Parent).WithMany(p => p.Children).HasForeignKey(e => e.ParentId);", context);
        Assert.Contains("b.Navigation(e => e.Children).HasSalesforceRelationshipName(\"Children__r\");", context);

        // Polymorphic: the lookups are union properties (mapped by convention); the parents' collections are configured
        // from the parents' side, with Salesforce's cascade where it applies.
        Assert.Contains("b.HasMany(e => e.Tasks).WithOne().HasForeignKey(e => e.WhatId).OnDelete(DeleteBehavior.Cascade);", context);
        Assert.Contains("b.HasMany(e => e.Tasks).WithOne().HasForeignKey(e => e.WhatId);", context);
        Assert.Contains("b.HasMany(e => e.Tasks).WithOne().HasForeignKey(e => e.WhoId);", context);
        Assert.DoesNotContain("WhatAccount", context);
    }

    [Fact]
    public async Task Marks_fields_Salesforce_can_t_group_by_and_lookups_that_aren_t_foreign_keys()
    {
        var context = (await ScaffoldAsync()).Single(f => f.FileName == "CrmContext.cs").Content;

        // As the describe says (groupable: false): numbers with decimals, currencies, long text areas, an address's latitude.
        Assert.Contains("b.Property(e => e.AnnualRevenue).IsSalesforceGroupable(false);", context);
        Assert.Contains("b.Property(e => e.Description).IsSalesforceGroupable(false).IsSalesforceFilterable(false).IsSalesforceSortable(false);", context);
        Assert.Contains("b.Property(e => e.Amount).IsSalesforceGroupable(false);", context);
        Assert.Contains("c.Property(a => a.Latitude).IsSalesforceGroupable(false);", context);
        // CreatedDate and LastModifiedDate are marked by convention, as the system fields' other settings are.
        Assert.DoesNotContain("e.CreatedDate)", context);
        Assert.DoesNotContain("b.Property(e => e.Name)", context);

        // A lookup to an object that isn't scaffolded, not named as lookups are, and text named as they are.
        Assert.Contains("b.Property(e => e.ManagerId).HasSalesforceFieldName(\"Manager__c\").IsSalesforceReference();", context);
        Assert.Contains("b.Property(e => e.JigsawCompanyId).ValueGeneratedOnAddOrUpdate().IsSalesforceReference(false);", context);
        // OwnerId too, a lookup to User, which isn't scaffolded: the provider doesn't apply the Id rules on a guess from a name.
        Assert.Contains("b.Property(e => e.OwnerId).IsSalesforceReference();", context);
        Assert.DoesNotContain("e.ParentId).HasSalesforceFieldName(\"Parent__c\").IsSalesforceReference", context);

        await using var compiled = CreateContext(Compile(await ScaffoldAsync()), "Crm.Models.CrmContext");
        var account = compiled.Model.GetEntityTypes().Single(t => t.ClrType.Name == "Account");
        Assert.False(account.FindProperty("AnnualRevenue")!.IsSalesforceGroupable());
        Assert.False(account.FindProperty("CreatedDate")!.IsSalesforceGroupable());
        Assert.True(account.FindProperty("Name")!.IsSalesforceGroupable());
        Assert.True(account.FindProperty("ManagerId")!.IsSalesforceReference());
        Assert.True(account.FindProperty("OwnerId")!.IsSalesforceReference());
        Assert.False(account.FindProperty("JigsawCompanyId")!.IsSalesforceReference());
        Assert.False(account.FindComplexProperty("BillingAddress")!.ComplexType.FindProperty("City")!.IsSalesforceReference());
    }

    [Fact]
    public async Task Marks_fields_Salesforce_can_t_filter_or_sort()
    {
        var context = (await ScaffoldAsync()).Single(f => f.FileName == "CrmContext.cs").Content;

        // As the describe says (filterable/sortable: false): long text areas, computed checkboxes (Opportunity.HasOpenActivity),
        // and a long text area that sorts (as Case.Comments does).
        Assert.Contains("b.Property(e => e.HasOpenActivity).ValueGeneratedOnAddOrUpdate().IsSalesforceFilterable(false).IsSalesforceSortable(false);", context);
        Assert.Contains("b.Property(e => e.Notes).HasSalesforceFieldName(\"Notes__c\").IsSalesforceGroupable(false).IsSalesforceFilterable(false);", context);
        Assert.DoesNotContain("e.Name).IsSalesforceFilterable", context);

        await using var compiled = CreateContext(Compile(await ScaffoldAsync()), "Crm.Models.CrmContext");
        var opportunity = compiled.Model.GetEntityTypes().Single(t => t.ClrType.Name == "Opportunity");
        Assert.False(opportunity.FindProperty("HasOpenActivity")!.IsSalesforceFilterable());
        Assert.False(opportunity.FindProperty("HasOpenActivity")!.IsSalesforceSortable());
        Assert.False(opportunity.FindProperty("Notes")!.IsSalesforceFilterable());
        Assert.True(opportunity.FindProperty("Notes")!.IsSalesforceSortable());
        Assert.True(opportunity.FindProperty("Name")!.IsSalesforceFilterable());
        Assert.True(opportunity.FindProperty("Name")!.IsSalesforceSortable());
    }

    [Fact]
    public async Task A_polymorphic_lookup_without_child_relationships_is_a_lookup_too()
    {
        // Regarding__c points to Account or Opportunity, neither of which lists it as a child relationship.
        var files = SalesforceScaffolder.Generate(
        [
            new SalesforceObjectDescription { Name = "Account", Fields = [IdField, new() { Name = "Name", Type = "string" }] },
            new SalesforceObjectDescription { Name = "Opportunity", Fields = [IdField, new() { Name = "Name", Type = "string" }] },
            new SalesforceObjectDescription
            {
                Name = "Note__c",
                Fields = [
                    IdField,
                    new() { Name = "Regarding__c", Type = "reference", RelationshipName = "Regarding__r", ReferenceTo = ["Account", "Opportunity"], Custom = true },
                    new() { Name = "Single__c", Type = "reference", RelationshipName = "Single__r", ReferenceTo = ["Account"], Custom = true }
                ]
            }
        ], new SalesforceScaffoldingOptions { Objects = [], Namespace = "Notes", ContextName = "NotesContext" });

        await using var context = CreateContext(Compile(files), "Notes.NotesContext");
        var note = context.Model.GetEntityTypes().Single(t => t.ClrType.Name == "Note");
        foreach (var name in new[] { "RegardingId", "SingleId" })
        {
            var property = note.FindProperty(name)!;
            Assert.True(property.IsForeignKey(), name);
            Assert.True(property.IsSalesforceReference(), name);
        }
    }

    [Fact]
    public async Task Data_annotations_mark_fields_Salesforce_can_t_group_by_and_lookups_on_the_properties()
    {
        var files = await ScaffoldAsync(dataAnnotations: true);
        var account = files.Single(f => f.FileName == "Account.cs").Content;
        var context = files.Single(f => f.FileName == "CrmContext.cs").Content;

        Assert.Contains("""
                [SalesforceGroupable(false)]
                public decimal? AnnualRevenue { get; set; }
            """.ReplaceLineEndings(), account);
        Assert.Contains("""
                [SalesforceGroupable(false)]
                [SalesforceFilterable(false)]
                [SalesforceSortable(false)]
                public string? Description { get; set; }
            """.ReplaceLineEndings(), account);
        Assert.Contains("""
                [SalesforceField("Manager__c")]
                [SalesforceReference]
                public string? ManagerId { get; set; }
            """.ReplaceLineEndings(), account);
        Assert.Contains("""
                [DatabaseGenerated(DatabaseGeneratedOption.Computed)]
                [SalesforceReference(false)]
                public string? JigsawCompanyId { get; set; }
            """.ReplaceLineEndings(), account);
        Assert.DoesNotContain("IsSalesforceGroupable(false);", context.Replace("c.Property(a => a.Latitude).IsSalesforceGroupable(false);", ""));
        Assert.DoesNotContain("IsSalesforceReference", context);
        Assert.DoesNotContain("IsSalesforceFilterable", context);
        Assert.DoesNotContain("IsSalesforceSortable", context);
        // An address's members stay configured in the context: the address type is shared.
        Assert.Contains("c.Property(a => a.Latitude).IsSalesforceGroupable(false);", context);
    }

    [Fact]
    public async Task Polymorphic_lookups_are_union_properties()
    {
        var task = (await ScaffoldAsync()).Single(f => f.FileName == "SalesforceTask.cs").Content;

        Assert.Contains("public SalesforceTaskWhat What { get; set; }", task);
        // Lead isn't scaffolded: Who can only hold a Contact (its Id is still in WhoId either way).
        Assert.Contains("public SalesforceTaskWho Who { get; set; }", task);
        Assert.Contains("""
            [global::Sussman.EntityFrameworkCore.Salesforce.SalesforcePolymorphic(typeof(Account), typeof(Opportunity))]
            #if NET11_0_OR_GREATER
            [global::System.Runtime.CompilerServices.Union]
            #endif
            public readonly partial struct SalesforceTaskWhat
            {
                public object? Value { get; }

                public SalesforceTaskWhat(Account value) => Value = value;
                public SalesforceTaskWhat(Opportunity value) => Value = value;

                public static implicit operator SalesforceTaskWhat(Account value) => new(value);
                public static implicit operator SalesforceTaskWhat(Opportunity value) => new(value);
            }
            """.ReplaceLineEndings(), task);
        Assert.DoesNotContain("WhatAccount", task);
    }

    [Fact]
    public async Task Picklists_can_be_enums()
    {
        var task = (await ScaffoldAsync(enums: true)).Single(f => f.FileName == "SalesforceTask.cs").Content;

        Assert.Contains("public SalesforceTaskStatus? Status { get; set; }", task);
        Assert.Contains("""
                            [JsonStringEnumMemberName("Not Started")]
                            NotStarted,
                        """.ReplaceLineEndings(), task);
        Assert.Contains("    Completed,", task);

        // An enum's ranges are refused anyway: no marker.
        var context = (await ScaffoldAsync(enums: true)).Single(f => f.FileName == "CrmContext.cs").Content;
        Assert.DoesNotContain("b.Property(e => e.Status).IsSalesforcePicklist()", context);
    }

    [Fact]
    public async Task Multi_select_picklists_are_string_arrays_or_flags_enums()
    {
        var plain = (await ScaffoldAsync()).Single(f => f.FileName == "Account.cs").Content;
        Assert.Contains("public string[] Regions { get; set; } = [];", plain);

        var account = (await ScaffoldAsync(enums: true)).Single(f => f.FileName == "Account.cs").Content;
        Assert.Contains("public AccountRegions Regions { get; set; }", account);
        Assert.Contains("""
                            [Flags]
                            public enum AccountRegions : long
                            {
                                None = 0,
                                EMEA = 1L << 0,
                                [JsonStringEnumMemberName("North America")]
                                NorthAmerica = 1L << 1,
                            }
                            """.ReplaceLineEndings(), account);
    }

    [Fact]
    public void Enums_keep_values_starting_with_a_digit_and_never_clash_with_classes()
    {
        var files = SalesforceScaffolder.Generate(
        [
            new SalesforceObjectDescription
            {
                Name = "Contact",
                Fields = [IdField, new() { Name = "Status", Type = "picklist", PicklistValues = [new("1"), new("2")] }]
            },
            new SalesforceObjectDescription { Name = "Contact_Status__c", Fields = [IdField] }
        ], new SalesforceScaffoldingOptions { Objects = [], PicklistsAsEnums = true });

        var contact = files.Single(f => f.FileName == "Contact.cs").Content;
        Assert.Contains("[JsonStringEnumMemberName(\"1\")]", contact);
        Assert.Contains("public ContactStatus2? Status { get; set; }", contact);

        var compiled = Compile(files);
        Assert.True(compiled.GetType("SalesforceModels.ContactStatus2")!.IsEnum);
        Assert.False(compiled.GetType("SalesforceModels.ContactStatus")!.IsEnum);
    }

    [Fact]
    public async Task Scaffolded_polymorphic_lookup_with_one_mapped_target_uses_TYPEOF()
    {
        await using var context = CreateContext(Compile(await ScaffoldAsync()), "Crm.Models.CrmContext");
        var tasks = (IQueryable<object>)context.GetType().GetProperty("SalesforceTasks")!.GetValue(context)!;

        var soql = tasks.Include("Who").ToQueryString();

        Assert.Contains("TYPEOF Who WHEN Contact THEN", soql);
    }

    [Fact]
    public async Task A_polymorphic_lookup_whose_name_is_taken_is_paired_by_ForeignKey()
    {
        // A plain field already takes the name "What"; a custom lookup (Regarding__c) has no "Id" name to pair with.
        var files = SalesforceScaffolder.Generate(
        [
            new SalesforceObjectDescription
            {
                Name = "Note__c",
                Fields = [
                    IdField,
                    new() { Name = "What__c", Type = "string" },
                    new() { Name = "WhatId", Type = "reference", RelationshipName = "What", ReferenceTo = ["Account", "Contact"] },
                    new() { Name = "Regarding__c", Type = "reference", RelationshipName = "Regarding__r", ReferenceTo = ["Account", "Contact"] }
                ]
            },
            Account, Contact
        ], new SalesforceScaffoldingOptions { Objects = [], ContextName = "NotesContext" });

        var note = files.Single(f => f.FileName == "Note.cs").Content;
        Assert.Contains("[global::System.ComponentModel.DataAnnotations.Schema.ForeignKey(nameof(WhatId))]", note);
        Assert.Contains("public NoteWhatRecord WhatRecord { get; set; }", note);
        Assert.Contains("public string? RegardingId { get; set; }", note);
        Assert.Contains("public NoteRegarding Regarding { get; set; }", note);
        Assert.DoesNotContain("nameof(RegardingId)", note);
        Assert.DoesNotContain("Skipped", note);

        await using var context = CreateContext(Compile(files), "SalesforceModels.NotesContext");
        var notes = (IQueryable<object>)context.GetType().GetProperty("Notes")!.GetValue(context)!;
        var soql = notes.Include("WhatRecord").Include("Regarding").ToQueryString();
        Assert.Contains("TYPEOF What WHEN Account THEN", soql);
        Assert.Contains("TYPEOF Regarding__r WHEN Account THEN", soql);
    }

    [Fact]
    public async Task With_API_names_a_custom_polymorphic_lookup_is_paired_by_ForeignKey()
    {
        // Regarding__c and its relationship Regarding__r: no "Id" name to pair the lookup with.
        var files = SalesforceScaffolder.Generate(
        [
            new SalesforceObjectDescription
            {
                Name = "Note__c",
                Fields = [
                    IdField,
                    new() { Name = "Regarding__c", Type = "reference", RelationshipName = "Regarding__r", ReferenceTo = ["Account", "Contact"] },
                    new() { Name = "Linked__c", Type = "reference", RelationshipName = "Linked_Record__r", ReferenceTo = ["Account", "Contact"] }
                ]
            },
            Account, Contact
        ], new SalesforceScaffoldingOptions { Objects = [], UseApiNames = true, ContextName = "ApiNotesContext" });

        // A relationship name that isn't the field's (Linked__c → Linked_Record__r) is configured on the foreign key.
        var context = files.Single(f => f.FileName == "ApiNotesContext.cs").Content;
        Assert.Contains("b.Property(e => e.Linked__c).HasSalesforceRelationshipName(\"Linked_Record__r\");", context);
        Assert.DoesNotContain("e.Regarding__c).HasSalesforceRelationshipName", context);

        var note = files.Single(f => f.FileName == "Note__c.cs").Content;
        Assert.Contains("public string? Regarding__c { get; set; }", note);
        Assert.Contains("[global::System.ComponentModel.DataAnnotations.Schema.ForeignKey(nameof(Regarding__c))]", note);
        Assert.Contains(" Regarding__r { get; set; }", note);
        Assert.DoesNotContain("Skipped", note);

        await using var compiled = CreateContext(Compile(files), "SalesforceModels.ApiNotesContext");
        var notes = (IQueryable<object>)compiled.GetType().GetProperty("Notes__c")!.GetValue(compiled)!;
        Assert.Contains("TYPEOF Regarding__r WHEN Account THEN", notes.Include("Regarding__r").ToQueryString());
        Assert.Contains("TYPEOF Linked_Record__r WHEN Account THEN", notes.Include("Linked_Record__r").ToQueryString());
    }

        [Fact]
    public void Names_are_valid_identifiers()
    {
        var files = SalesforceScaffolder.Generate(
        [
            new SalesforceObjectDescription
            {
                Name = "Event",
                Fields = [IdField, new() { Name = "class__c", Type = "string" }, new() { Name = "2nd_Phone__c", Type = "phone" }, new() { Name = "Event", Type = "string" }]
            },
            new SalesforceObjectDescription { Name = "Ns__Thing__c", Fields = [IdField] }
        ], new SalesforceScaffoldingOptions { Objects = [] });

        var compiled = Compile(files);
        var entity = compiled.GetType("SalesforceModels.SalesforceEvent")!;
        Assert.NotNull(entity.GetProperty("Class"));
        Assert.NotNull(entity.GetProperty("_2ndPhone"));
        Assert.NotNull(entity.GetProperty("Event"));
        Assert.NotNull(compiled.GetType("SalesforceModels.NsThing"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Custom_geolocations_are_scaffolded_as_SalesforceGeolocation(bool dataAnnotations)
    {
        var files = SalesforceScaffolder.Generate(
        [
            new SalesforceObjectDescription { Name = "Store__c", Fields = [IdField,
                new() { Name = "Location__c", Type = "location", Label = "Location" },
                new() { Name = "Location__Latitude__s", Type = "double", CompoundFieldName = "Location__c" },
                new() { Name = "Location__Longitude__s", Type = "double", CompoundFieldName = "Location__c" },
                new() { Name = "ns__Depot__c", Type = "location", Label = "Depot" },
                new() { Name = "ns__Depot__Latitude__s", Type = "double", Createable = false, Updateable = false, CompoundFieldName = "ns__Depot__c" },
                new() { Name = "ns__Depot__Longitude__s", Type = "double", Updateable = false, CompoundFieldName = "ns__Depot__c" }] }
        ], new SalesforceScaffoldingOptions { Objects = [], UseDataAnnotations = dataAnnotations });

        var store = files.Single(f => f.FileName == "Store.cs").Content;
        Assert.Contains("public SalesforceGeolocation Location { get; set; } = new();", store);
        Assert.DoesNotContain("Latitude", store);

        using var context = CreateContext(Compile(files), "SalesforceModels.SalesforceContext");
        var entity = context.Model.GetEntityTypes().Single();
        Assert.Equal(
            ["Location__Latitude__s", "Location__Longitude__s", "ns__Depot__Latitude__s", "ns__Depot__Longitude__s"],
            entity.GetComplexProperties().SelectMany(c => c.ComplexType.GetProperties()).Select(p => p.GetSalesforceFieldName()).Order());

        // Read-only components aren't sent.
        var depot = entity.GetComplexProperties().Single(c => c.GetSalesforceCompoundFieldName() == "ns__Depot__c").ComplexType;
        Assert.Equal(ValueGenerated.OnAddOrUpdate, depot.FindProperty("Latitude")!.ValueGenerated);
        Assert.Equal(PropertySaveBehavior.Ignore, depot.FindProperty("Longitude")!.GetAfterSaveBehavior());
    }

    private DbContext CreateContext(Assembly assembly, string contextTypeName)
    {
        var contextType = assembly.GetType(contextTypeName)!;
        var optionsBuilder = (DbContextOptionsBuilder)Activator.CreateInstance(typeof(DbContextOptionsBuilder<>).MakeGenericType(contextType))!;
        optionsBuilder.UseSalesforce(_client);
        return (DbContext)Activator.CreateInstance(contextType, optionsBuilder.Options)!;
    }

    internal static Assembly Compile(IReadOnlyList<SalesforceScaffoldedFile> files)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Concat([typeof(DbContext).Assembly.Location, typeof(IEntityType).Assembly.Location, typeof(SalesforceModelExtensions).Assembly.Location])
            .Distinct()
            .Select(path => MetadataReference.CreateFromFile(path));

        var compilation = CSharpCompilation.Create(
            "Scaffolded" + Guid.NewGuid().ToString("N"),
            files.Select(f => CSharpSyntaxTree.ParseText(f.Content, path: f.FileName)),
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream);
        var problems = emit.Diagnostics.Where(d => d.Severity >= DiagnosticSeverity.Warning).ToList();
        Assert.True(problems.Count == 0,
            string.Join(Environment.NewLine, problems) + Environment.NewLine + string.Join(Environment.NewLine, files.Select(f => f.Content)));

        stream.Position = 0;
        return AssemblyLoadContext.Default.LoadFromStream(stream);
    }
}
