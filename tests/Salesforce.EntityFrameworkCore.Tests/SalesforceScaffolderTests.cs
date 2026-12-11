using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using NSubstitute;
using Salesforce.Bulk;
using Salesforce.Rest;
using Salesforce.EntityFrameworkCore.Design;

namespace Salesforce.EntityFrameworkCore.Tests;

public class SalesforceScaffolderTests
{
    private static readonly SalesforceFieldDescription IdField = new("Id", "id", Nillable: false, Createable: false, Updateable: false, Label: "Record ID");

    private static readonly SalesforceFieldDescription[] SystemFields =
    [
        new("CreatedDate", "datetime", Nillable: false, Createable: false, Updateable: false),
        new("LastModifiedDate", "datetime", Nillable: false, Createable: false, Updateable: false),
        new("IsDeleted", "boolean", Nillable: false, Createable: false, Updateable: false)
    ];

    private static readonly SalesforceObjectDescription Account = new("Account",
    [
        IdField, .. SystemFields,
        new("Name", "string", Nillable: false, Label: "Account Name"),
        new("Type", "picklist", PicklistValues: [new("Customer - Direct"), new("Partner"), new("Old", Active: false)]),
        new("AnnualRevenue", "currency"),
        new("Regions__c", "multipicklist", PicklistValues: [new("EMEA"), new("North America"), new("Old", Active: false)]),
        new("NumberOfEmployees", "int"),
        new("BillingAddress", "address", Createable: false, Updateable: false),
        new("BillingCity", "string", CompoundFieldName: "BillingAddress"),
        new("Logo__c", "base64"),
        new("Anything__c", "anyType"),
        new("External_Key__c", "string", ExternalId: true, Custom: true),
        new("Score__c", "double", Createable: false, Updateable: false, Calculated: true, Custom: true),
        new("Parent__c", "reference", RelationshipName: "Parent__r", ReferenceTo: ["Account"], Custom: true),
        new("OwnerId", "reference", Nillable: false, RelationshipName: "Owner", ReferenceTo: ["User"]),
        new("RecordTypeId", "reference", RelationshipName: "RecordType", ReferenceTo: ["RecordType"])
    ],
    [
        new("Contacts", "Contact", "AccountId", CascadeDelete: true),
        new("Tasks", "Task", "WhatId", CascadeDelete: true),
        new("Children__r", "Account", "Parent__c"),
        new(null, "AccountHistory", "AccountId")
    ], Label: "Account", RecordTypeInfos:
    [
        new("Enterprise", "012E", "Enterprise Account"),
        new("Small_Business", "012S"),
        new("Retired", "012R", Active: false),
        new("Master", "012000000000000AAA", Master: true)
    ]);

    private static readonly SalesforceObjectDescription Contact = new("Contact",
    [
        IdField, .. SystemFields,
        new("LastName", "string", Nillable: false),
        new("Birthdate", "date"),
        new("DoNotCall", "boolean", Nillable: false),
        new("AccountId", "reference", RelationshipName: "Account", ReferenceTo: ["Account"]),
        new("Legacy_Code__c", "string", Createable: true, Updateable: false, Custom: true)
    ],
    [new("Tasks", "Task", "WhoId")]);

    private static readonly SalesforceObjectDescription Opportunity = new("Opportunity",
    [
        IdField, .. SystemFields,
        new("Name", "string", Nillable: false),
        new("Amount", "currency"),
        new("CloseDate", "date", Nillable: false),
        new("AccountId", "reference", RelationshipName: "Account", ReferenceTo: ["Account"])
    ],
    [new("Tasks", "Task", "WhatId")]);

    private static readonly SalesforceObjectDescription Task = new("Task",
    [
        IdField, .. SystemFields,
        new("Subject", "combobox"),
        new("ActivityDate", "date"),
        new("Status", "picklist", Nillable: false, PicklistValues: [new("Not Started"), new("In Progress"), new("Completed")]),
        new("WhatId", "reference", RelationshipName: "What", ReferenceTo: ["Account", "Opportunity"]),
        new("WhoId", "reference", RelationshipName: "Who", ReferenceTo: ["Contact", "Lead"])
    ]);

    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();

    public SalesforceScaffolderTests()
    {
        foreach (var description in new[] { Account, Contact, Opportunity, Task })
        {
            _client.DescribeAsync(description.Name, Arg.Any<CancellationToken>()).Returns(description);
        }
    }

    private Task<IReadOnlyList<ScaffoldedFile>> ScaffoldAsync(bool enums = false, bool recordTypes = false)
        => new SalesforceScaffolder(_client).ScaffoldAsync(new SalesforceScaffoldingOptions
        {
            Objects = ["Account", "Contact", "Opportunity", "Task"],
            Namespace = "Crm.Models",
            ContextName = "CrmContext",
            PicklistsAsEnums = enums,
            RecordTypes = recordTypes
        });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Scaffolded_code_compiles_and_matches_the_org(bool enums, bool recordTypes)
    {
        var files = await ScaffoldAsync(enums, recordTypes);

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

        Assert.Equal(["Account.cs", "Contact.cs", "Opportunity.cs", "SalesforceTask.cs", "CrmContext.cs"], files.Select(f => f.FileName));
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
        Assert.Contains("public string? BillingCity { get; set; }", account);
        Assert.DoesNotContain("BillingAddress", account);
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
    public async Task Configures_names_generated_values_and_relationships()
    {
        var context = (await ScaffoldAsync()).Single(f => f.FileName == "CrmContext.cs").Content;

        Assert.Contains("public DbSet<SalesforceTask> SalesforceTasks => Set<SalesforceTask>();", context);
        Assert.Contains("b.ToSalesforceObject(\"Task\");", context);
        Assert.Contains("b.Property(e => e.LastModifiedDate).IsConcurrencyToken();", context);
        Assert.Contains("b.Property(e => e.ExternalKey).HasSalesforceFieldName(\"External_Key__c\").IsSalesforceExternalId();", context);
        Assert.Contains("b.Property(e => e.Score).HasSalesforceFieldName(\"Score__c\").ValueGeneratedOnAddOrUpdate();", context);
        Assert.Contains("b.Property(e => e.IsDeleted).ValueGeneratedOnAddOrUpdate();", context);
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
    public async Task Polymorphic_lookups_are_union_properties()
    {
        var task = (await ScaffoldAsync()).Single(f => f.FileName == "SalesforceTask.cs").Content;

        Assert.Contains("public SalesforceTaskWhat What { get; set; }", task);
        // Lead isn't scaffolded: Who can only hold a Contact (its Id is still in WhoId either way).
        Assert.Contains("public SalesforceTaskWho Who { get; set; }", task);
        Assert.Contains("""
            [global::Salesforce.EntityFrameworkCore.SalesforcePolymorphic(typeof(Account), typeof(Opportunity))]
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
            new SalesforceObjectDescription("Contact", [IdField, new("Status", "picklist", PicklistValues: [new("1"), new("2")])]),
            new SalesforceObjectDescription("Contact_Status__c", [IdField])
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
    public void A_polymorphic_lookup_without_a_free_property_name_is_listed_as_skipped()
    {
        // A plain field already takes the name "What": the lookup's Id is mapped, its parent property isn't.
        var files = SalesforceScaffolder.Generate(
        [
            new SalesforceObjectDescription("Note__c",
            [
                IdField,
                new("What__c", "string"),
                new("WhatId", "reference", RelationshipName: "What", ReferenceTo: ["Account", "Contact"])
            ]),
            Account, Contact
        ], new SalesforceScaffoldingOptions { Objects = [] });

        var note = files.Single(f => f.FileName == "Note.cs").Content;
        Assert.Contains("public string? WhatId { get; set; }", note);
        Assert.Contains("// Skipped: WhatId (polymorphic lookup): no property name 'What' available", note);
        Compile(files);
    }

        [Fact]
    public void Names_are_valid_identifiers()
    {
        var files = SalesforceScaffolder.Generate(
        [
            new SalesforceObjectDescription("Event", [IdField, new("class__c", "string"), new("2nd_Phone__c", "phone"), new("Event", "string")]),
            new SalesforceObjectDescription("Ns__Thing__c", [IdField])
        ], new SalesforceScaffoldingOptions { Objects = [] });

        var compiled = Compile(files);
        var entity = compiled.GetType("SalesforceModels.SalesforceEvent")!;
        Assert.NotNull(entity.GetProperty("Class"));
        Assert.NotNull(entity.GetProperty("_2ndPhone"));
        Assert.NotNull(entity.GetProperty("Event"));
        Assert.NotNull(compiled.GetType("SalesforceModels.NsThing"));
    }

    private DbContext CreateContext(Assembly assembly, string contextTypeName)
    {
        var contextType = assembly.GetType(contextTypeName)!;
        var optionsBuilder = (DbContextOptionsBuilder)Activator.CreateInstance(typeof(DbContextOptionsBuilder<>).MakeGenericType(contextType))!;
        optionsBuilder.UseSalesforce(_client);
        return (DbContext)Activator.CreateInstance(contextType, optionsBuilder.Options)!;
    }

    private static Assembly Compile(IReadOnlyList<ScaffoldedFile> files)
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
