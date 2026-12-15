using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>Record types as an inheritance hierarchy (TPH on RecordType.DeveloperName).</summary>
public class SalesforceRecordTypeInheritanceTests
{
    private const string Accounts = """
        [{"attributes":{"type":"Account"},"Id":"001E","Name":"Big","OwnerId":null,"RecordTypeId":"012E","Tier__c":"Gold","NumberOfEmployees":null,"RecordType":{"DeveloperName":"Enterprise"}},
         {"attributes":{"type":"Account"},"Id":"001S","Name":"Small","OwnerId":null,"RecordTypeId":"012S","Tier__c":null,"NumberOfEmployees":12,"RecordType":{"DeveloperName":"small_business"}},
         {"attributes":{"type":"Account"},"Id":"001P","Name":"Partner","OwnerId":null,"RecordTypeId":"012P","Tier__c":null,"NumberOfEmployees":null,"RecordType":{"DeveloperName":"Partner"}},
         {"attributes":{"type":"Account"},"Id":"001N","Name":"None","OwnerId":null,"RecordTypeId":null,"Tier__c":null,"NumberOfEmployees":null,"RecordType":null}]
        """;

    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();
    private readonly List<string> _executedSoql = [];
    private readonly List<IReadOnlyList<SalesforceCompositeSubrequest>> _saves = [];
    private string _records = Accounts;
    private int _created;

    public SalesforceRecordTypeInheritanceTests()
    {
        _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var soql = call.Arg<string>();
                _executedSoql.Add(soql);
                var records = soql.Contains("FROM RecordType")
                    ? """[{"attributes":{"type":"RecordType"},"Id":"012E","DeveloperName":"Enterprise"},{"attributes":{"type":"RecordType"},"Id":"012S","DeveloperName":"Small_Business"}]"""
                    : soql.Contains("WHERE (RecordType.DeveloperName = 'Enterprise')")
                        ? """[{"attributes":{"type":"Account"},"Id":"001E","Name":"Big","OwnerId":null,"RecordTypeId":"012E","Tier__c":"Gold","NumberOfEmployees":null,"RecordType":{"DeveloperName":"Enterprise"}}]"""
                        : _records;
                return JsonSerializer.Deserialize<SalesforceQueryResult>($$"""{"totalSize":1,"done":true,"records":{{records}}}""")!;
            });
        _client.ExecuteCompositeAsync(Arg.Any<IReadOnlyList<SalesforceCompositeSubrequest>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var requests = call.Arg<IReadOnlyList<SalesforceCompositeSubrequest>>();
                _saves.Add(requests);
                return (IReadOnlyList<SalesforceCompositeSubresponse>)requests
                    .Select(r => new SalesforceCompositeSubresponse(r.ReferenceId, 201,
                        JsonDocument.Parse($$"""{"id":"001NEW{{_created++}}","success":true,"errors":[]}""").RootElement.Clone()))
                    .ToList();
            });
    }

    private CrmContext CreateContext() => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(_client).Options);

    [Fact]
    public void Each_record_is_materialized_as_its_record_type_and_others_as_the_root()
    {
        using var context = CreateContext();

        var accounts = context.Accounts.OrderBy(a => a.Id).ToList();

        Assert.DoesNotContain("WHERE", _executedSoql.Single());
        Assert.Contains("RecordType.DeveloperName", _executedSoql.Single());
        Assert.Contains("Tier__c", _executedSoql.Single());
        Assert.Contains("NumberOfEmployees", _executedSoql.Single());

        var byId = accounts.ToDictionary(a => a.Id);
        Assert.Equal("Gold", Assert.IsType<EnterpriseAccount>(byId["001E"]).Tier);
        Assert.Equal(12, Assert.IsType<SmallBusinessAccount>(byId["001S"]).Employees);
        Assert.IsType<Account>(byId["001P"]);
        Assert.IsType<Account>(byId["001N"]);
        Assert.Equal(["Big", "None", "Partner", "Small"], accounts.Select(a => a.Name).Order());
    }

    [Fact]
    public void Derived_sets_OfType_and_type_checks_filter_by_record_type()
    {
        _records = "[]";
        using var context = CreateContext();

        _ = context.Set<EnterpriseAccount>().Select(a => a.Tier).ToList();
        _ = context.Accounts.OfType<SmallBusinessAccount>().Select(a => a.Employees).ToList();
        _ = context.Accounts.Where(a => a is EnterpriseAccount || a.Name == "x").Select(a => a.Id).ToList();
        _ = context.Accounts.Where(a => ((EnterpriseAccount)a).Tier == "Gold").Select(a => a.Id).ToList();
        _ = context.Contacts.Where(c => c.Account is SmallBusinessAccount).Select(c => c.Id).ToList();

        Assert.Equal(
        [
            "SELECT Tier__c FROM Account WHERE (RecordType.DeveloperName = 'Enterprise')",
            "SELECT NumberOfEmployees FROM Account WHERE (RecordType.DeveloperName = 'Small_Business')",
            "SELECT Id FROM Account WHERE ((RecordType.DeveloperName = 'Enterprise') OR (Name = 'x'))",
            "SELECT Id FROM Account WHERE ((RecordType.DeveloperName = 'Enterprise') AND (Tier__c = 'Gold'))",
            "SELECT Id FROM Contact WHERE (Account.RecordType.DeveloperName = 'Small_Business')"
        ], _executedSoql);
    }

    [Fact]
    public void Parents_are_checked_by_their_own_record_type()
    {
        _records = "[]";
        using var context = CreateContext();

        _ = context.Contacts.Select(c => c.Account).OfType<EnterpriseAccount>().Select(a => a.Tier).ToList();
        _ = context.Contacts.Where(c => ((EnterpriseAccount)c.Account!).Tier == "Gold").Select(c => c.Id).ToList();
        _ = context.Contacts.Where(c => c.Account is Account).Select(c => c.Id).ToList();
        _ = context.Set<EnterpriseAccount>().Where(a => a.Tier == "Gold").Select(a => a.Id).ToList();

        Assert.Equal(
        [
            "SELECT Account.Tier__c FROM Contact WHERE (Account.RecordType.DeveloperName = 'Enterprise')",
            "SELECT Id FROM Contact WHERE ((Account.RecordType.DeveloperName = 'Enterprise') AND (Account.Tier__c = 'Gold'))",
            "SELECT Id FROM Contact WHERE (Account.Id != null)",
            "SELECT Id FROM Account WHERE ((RecordType.DeveloperName = 'Enterprise') AND (Tier__c = 'Gold'))"
        ], _executedSoql);
    }

    [Fact]
    public void FromSoql_on_a_hierarchy_must_select_the_record_type()
    {
        _records = """[{"attributes":{"type":"Account"},"Id":"001E","Name":"Big","OwnerId":null,"RecordTypeId":"012E","Tier__c":"Gold","NumberOfEmployees":null}]""";
        using var context = CreateContext();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.FromSoqlRaw("SELECT Id, Name, OwnerId, RecordTypeId, Tier__c, NumberOfEmployees FROM Account").ToList());

        Assert.Contains("didn't select RecordType.DeveloperName", exception.Message);

        _records = Accounts;
        var accounts = context.Accounts.FromSoqlRaw("SELECT Id, Name, OwnerId, RecordTypeId, Tier__c, NumberOfEmployees, RecordType.DeveloperName FROM Account").ToList();
        Assert.Single(accounts.OfType<EnterpriseAccount>());
    }

    [Fact]
    public void A_CLR_property_named_Discriminator_keeps_its_field()
    {
        using var context = new DiscriminatorPropertyContext(new DbContextOptionsBuilder<DiscriminatorPropertyContext>().UseSalesforce(_client).Options);

        var property = context.Model.FindEntityType(typeof(TaggedAccount))!.FindProperty(nameof(TaggedAccount.Discriminator))!;

        Assert.Equal("Discriminator", property.GetSalesforceFieldName());
        Assert.NotEqual(property, context.Model.FindEntityType(typeof(TaggedAccount))!.FindDiscriminatorProperty());
    }

    [Fact]
    public void Explicit_discriminator_values_are_rejected()
    {
        using var context = new ExplicitValuesContext(new DbContextOptionsBuilder<ExplicitValuesContext>().UseSalesforce(_client).Options);

        var exception = Assert.Throws<InvalidOperationException>(() => context.Model);

        Assert.Contains("discriminator value of", exception.Message);
    }

    [Fact]
    public void Included_parents_are_materialized_as_their_record_type()
    {
        _records = """
            [{"attributes":{"type":"Contact"},"Id":"003A","AccountId":"001E","Account":{"attributes":{"type":"Account"},"Id":"001E","Name":"Big","OwnerId":null,"RecordTypeId":"012E","Tier__c":"Gold","NumberOfEmployees":null,"RecordType":{"DeveloperName":"Enterprise"}}},
             {"attributes":{"type":"Contact"},"Id":"003B","AccountId":"001P","Account":{"attributes":{"type":"Account"},"Id":"001P","Name":"Partner","OwnerId":null,"RecordTypeId":"012P","Tier__c":null,"NumberOfEmployees":null,"RecordType":{"DeveloperName":"Partner"}}}]
            """;
        using var context = CreateContext();

        var contacts = context.Contacts.Include(c => c.Account).OrderBy(c => c.Id).ToList();

        Assert.Equal("Gold", Assert.IsType<EnterpriseAccount>(contacts[0].Account).Tier);
        Assert.IsType<Account>(contacts[1].Account);
    }

    [Fact]
    public void An_abstract_root_returns_only_its_record_types()
    {
        _records = "[]";
        using var context = new AbstractContext(new DbContextOptionsBuilder<AbstractContext>().UseSalesforce(_client).Options);

        _ = context.Cases.Select(c => c.Id).ToList();

        Assert.Equal("SELECT Id FROM Case WHERE RecordType.DeveloperName IN ('Billing', 'Support')", _executedSoql.Single());
    }

    [Fact]
    public async Task Inserts_set_the_record_type_and_identity_is_shared_across_the_hierarchy()
    {
        await using var context = CreateContext();

        context.AddRange(new EnterpriseAccount { Name = "New", Tier = "Silver" }, new Account { Name = "Plain" });
        await context.SaveChangesAsync();

        var bodies = _saves.Single().Select(r => Assert.IsType<Dictionary<string, object?>>(r.Body)).ToList();
        var enterprise = bodies.Single(b => (string?)b["Name"] == "New");
        Assert.Equal("012E", enterprise["RecordTypeId"]);
        Assert.Equal("Silver", enterprise["Tier__c"]);
        Assert.DoesNotContain(bodies, b => b.Keys.Any(k => k.Contains('.')));
        Assert.False(bodies.Single(b => (string?)b["Name"] == "Plain").ContainsKey("RecordTypeId"));

        _records = Accounts;
        var all = await context.Accounts.ToListAsync();
        var enterpriseOnly = await context.Set<EnterpriseAccount>().ToListAsync();
        Assert.Same(all.Single(a => a.Id == "001E"), enterpriseOnly.Single(a => a.Id == "001E"));
    }

    [Fact]
    public void Child_collections_and_searches_of_a_hierarchy_read_the_record_type()
    {
        _records = "[]";
        _client.SearchAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _executedSoql.Add(call.Arg<string>());
                return new SalesforceQueryResult(0, true, null, []);
            });
        using var context = CreateContext();

        _ = context.Owners.Include(o => o.Accounts).ToList();
        _ = context.Accounts.Search("acme").ToList();
        _ = context.Set<EnterpriseAccount>().Search("acme").Select(a => a.Name).ToList();

        Assert.Contains("(SELECT Id, ", _executedSoql[0]);
        Assert.Contains("RecordType.DeveloperName", _executedSoql[0]);
        Assert.Contains("FROM Accounts)", _executedSoql[0]);
        Assert.StartsWith("FIND {acme} IN ALL FIELDS RETURNING Account(Id, ", _executedSoql[1]);
        Assert.Contains("RecordType.DeveloperName", _executedSoql[1]);
        Assert.Equal("FIND {acme} IN ALL FIELDS RETURNING Account(Name WHERE (RecordType.DeveloperName = 'Enterprise'))", _executedSoql[2]);
    }

    [Fact]
    public void A_hierarchy_root_can_be_a_polymorphic_parent_but_its_record_types_can_not()
    {
        _records = """
            [{"attributes":{"type":"Task"},"Id":"00TA","WhatId":"001E","What":{"attributes":{"type":"Account"},"Id":"001E","Name":"Big","OwnerId":null,"RecordTypeId":"012E","Tier__c":"Gold","NumberOfEmployees":null}}]
            """;
        using var context = new PolymorphicContext(new DbContextOptionsBuilder<PolymorphicContext>().UseSalesforce(_client).Options);

        var task = context.Tasks.Include(t => t.What).Single();

        Assert.DoesNotContain("RecordType.DeveloperName", _executedSoql.Single());
        Assert.Equal("Big", Assert.IsType<PolyAccount>(task.What.Value).Name);

        using var invalid = new InvalidPolymorphicContext(new DbContextOptionsBuilder<InvalidPolymorphicContext>().UseSalesforce(_client).Options);
        var exception = Assert.Throws<InvalidOperationException>(() => invalid.Tasks.Include(t => t.What).ToList());
        Assert.Contains("is mapped to record types", exception.Message);
    }

    [Fact]
    public void A_derived_type_without_a_record_type_is_rejected()
    {
        using var context = new InvalidContext(new DbContextOptionsBuilder<InvalidContext>().UseSalesforce(_client).Options);

        var exception = Assert.Throws<InvalidOperationException>(() => context.Model);

        Assert.Contains("'VipAccount' derives from 'Account' but has no record type", exception.Message);
        Assert.Contains("HasSalesforceRecordType", exception.Message);
    }

    [Fact]
    public void Two_types_with_one_record_type_are_rejected()
    {
        using var context = new DuplicateContext(new DbContextOptionsBuilder<DuplicateContext>().UseSalesforce(_client).Options);

        var exception = Assert.Throws<InvalidOperationException>(() => context.Model);

        Assert.Contains("are mapped to the same record type 'Enterprise'", exception.Message);
    }

    [Fact]
    public void An_entity_equals_a_variable_of_a_derived_type_by_key()
    {
        using var context = CreateContext();
        var big = new EnterpriseAccount { Id = "001E" };

        // Not "never" because the variable's type is derived: the same record either way.
        Assert.Matches(@"WHERE \(Id = :\w+\)$", context.Accounts.Where(a => a.Equals(big)).ToQueryString());
        _ = context.Accounts.Where(a => a.Equals(big)).ToList();
        Assert.Contains("WHERE (Id = '001E')", _executedSoql[^1]);
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
        public DbSet<Contact> Contacts => Set<Contact>();
        public DbSet<Owner> Owners => Set<Owner>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Owner>().ToSalesforceObject("User").HasMany(o => o.Accounts).WithOne().HasForeignKey(a => a.OwnerId);
            modelBuilder.Entity<EnterpriseAccount>(b =>
            {
                b.HasSalesforceRecordType("Enterprise");
                b.Property(a => a.Tier).HasSalesforceFieldName("Tier__c");
            });
            modelBuilder.Entity<SmallBusinessAccount>(b =>
            {
                b.HasSalesforceRecordType("Small_Business");
                b.Property(a => a.Employees).HasSalesforceFieldName("NumberOfEmployees");
            });
            modelBuilder.Entity<Contact>().HasOne(c => c.Account).WithMany().HasForeignKey(c => c.AccountId);
        }
    }

    private class DiscriminatorPropertyContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<TaggedAccount> Accounts => Set<TaggedAccount>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<TaggedAccount>().ToSalesforceObject("Account");
            modelBuilder.Entity<TaggedEnterpriseAccount>().HasSalesforceRecordType("Enterprise");
        }
    }

    private class ExplicitValuesContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Account>().HasDiscriminator<string>("SalesforceRecordType").HasValue<EnterpriseAccount>("E");
            modelBuilder.Entity<EnterpriseAccount>().HasSalesforceRecordType("Enterprise").Property(a => a.Tier).HasSalesforceFieldName("Tier__c");
        }
    }

    private class TaggedAccount
    {
        public string Id { get; set; } = null!;
        public string? Discriminator { get; set; }
    }

    private class TaggedEnterpriseAccount : TaggedAccount;

    private class AbstractContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<CaseBase> Cases => Set<CaseBase>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<CaseBase>().ToSalesforceObject("Case");
            modelBuilder.Entity<SupportCase>().HasSalesforceRecordType("Support");
            modelBuilder.Entity<BillingCase>().HasSalesforceRecordType("Billing");
        }
    }

    private class InvalidContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<VipAccount>();
    }

    private class DuplicateContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<EnterpriseAccount>().HasSalesforceRecordType("Enterprise").Property(a => a.Tier).HasSalesforceFieldName("Tier__c");
            modelBuilder.Entity<VipAccount>().HasSalesforceRecordType("Enterprise");
        }
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? RecordTypeId { get; set; }
        public string? OwnerId { get; set; }
    }

    private class Owner
    {
        public string Id { get; set; } = null!;
        public List<Account> Accounts { get; set; } = [];
    }

    private class PolymorphicContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<PolyTask> Tasks => Set<PolyTask>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<PolyAccount>().ToSalesforceObject("Account");
            modelBuilder.Entity<PolyEnterpriseAccount>().HasSalesforceRecordType("Enterprise");
        }
    }

    private class InvalidPolymorphicContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<PolyEnterpriseTask> Tasks => Set<PolyEnterpriseTask>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<PolyEnterpriseTask>().ToSalesforceObject("Task");
            modelBuilder.Entity<PolyAccount>().ToSalesforceObject("Account");
            modelBuilder.Entity<PolyEnterpriseAccount>().HasSalesforceRecordType("Enterprise");
        }
    }

    private class EnterpriseAccount : Account
    {
        public string? Tier { get; set; }
    }

    private class SmallBusinessAccount : Account
    {
        public int? Employees { get; set; }
    }

    private class VipAccount : Account;

    private class Contact
    {
        public string Id { get; set; } = null!;
        public string? AccountId { get; set; }
        public Account? Account { get; set; }
    }

    private abstract class CaseBase
    {
        public string Id { get; set; } = null!;
    }

    private class SupportCase : CaseBase;

    private class BillingCase : CaseBase;

    [SalesforcePolymorphic(typeof(PolyAccount))]
    public readonly struct PolyWhat
    {
        public object? Value { get; }
        public PolyWhat(PolyAccount value) => Value = value;
    }

    [SalesforcePolymorphic(typeof(PolyEnterpriseAccount))]
    public readonly struct PolyEnterpriseWhat
    {
        public object? Value { get; }
        public PolyEnterpriseWhat(PolyEnterpriseAccount value) => Value = value;
    }

    public class PolyAccount
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? RecordTypeId { get; set; }
    }

    public class PolyEnterpriseAccount : PolyAccount
    {
        public string? Tier { get; set; }
    }

    public class PolyTask
    {
        public string Id { get; set; } = null!;
        public string? WhatId { get; set; }
        public PolyWhat What { get; set; }
    }

    public class PolyEnterpriseTask
    {
        public string Id { get; set; } = null!;
        public string? WhatId { get; set; }
        public PolyEnterpriseWhat What { get; set; }
    }
}
