using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>Entities mapped to one record type of an object (HasSalesforceRecordType).</summary>
public class SalesforceRecordTypeTests
{
    private const string RecordTypes = """
        [{"attributes":{"type":"RecordType"},"Id":"012ENT","DeveloperName":"Enterprise"},
         {"attributes":{"type":"RecordType"},"Id":"012SMB","DeveloperName":"Small_Business"}]
        """;

    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();
    private readonly List<string> _executedSoql = [];
    private readonly List<IReadOnlyList<SalesforceCompositeSubrequest>> _saves = [];
    private string _records = "[]";
    private int _created;

    public SalesforceRecordTypeTests()
    {
        _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var soql = call.Arg<string>();
                _executedSoql.Add(soql);
                var records = soql.Contains("FROM RecordType") ? RecordTypes : _records;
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
    public void Queries_return_only_records_of_the_record_type()
    {
        using var context = CreateContext();

        _ = context.EnterpriseAccounts.ToList();
        _ = context.EnterpriseAccounts.Where(a => a.Name == "Acme").Select(a => a.Name).ToList();
        _ = context.Accounts.ToList();
        _ = context.EnterpriseAccounts.Count();

        Assert.Equal(
        [
            "SELECT Id, Name, RecordTypeId FROM Account WHERE (RecordType.DeveloperName = 'Enterprise')",
            "SELECT Name FROM Account WHERE ((RecordType.DeveloperName = 'Enterprise') AND (Name = 'Acme'))",
            "SELECT Id, Name FROM Account",
            "SELECT COUNT() FROM Account WHERE (RecordType.DeveloperName = 'Enterprise')"
        ], _executedSoql);
    }

    [Fact]
    public void Child_collections_are_filtered_and_FromSoql_is_used_as_written()
    {
        using var context = CreateContext();

        _ = context.Accounts.Include(a => a.Partners).ToList();
        _ = context.EnterpriseAccounts.FromSoql($"SELECT Id, Name FROM Account").ToList();

        Assert.Equal(
        [
            "SELECT Id, Name, (SELECT Id, AccountId, Name FROM Contacts WHERE (RecordType.DeveloperName = 'Partner')) FROM Account",
            "SELECT Id, Name FROM Account"
        ], _executedSoql);
    }

    [Fact]
    public void A_parent_of_another_record_type_is_not_loaded_as_the_entity()
    {
        _records = """
            [{"attributes":{"type":"Opportunity"},"Id":"006A","AccountId":"001A",
              "Account":{"attributes":{"type":"Account"},"Id":"001A","Name":"Big","RecordType":{"DeveloperName":"Enterprise"}}},
             {"attributes":{"type":"Opportunity"},"Id":"006B","AccountId":"001B",
              "Account":{"attributes":{"type":"Account"},"Id":"001B","Name":"Small","RecordType":{"DeveloperName":"Small_Business"}}},
             {"attributes":{"type":"Opportunity"},"Id":"006C","AccountId":"001C",
              "Account":{"attributes":{"type":"Account"},"Id":"001C","Name":"None","RecordType":null}}]
            """;
        using var context = CreateContext();

        var opportunities = context.Opportunities.Include(o => o.Account).OrderBy(o => o.Id).ToList();

        Assert.Equal(
            "SELECT Id, AccountId, Account.Id, Account.Name, Account.RecordTypeId, Account.RecordType.DeveloperName FROM Opportunity ORDER BY Id ASC",
            _executedSoql.Single());
        Assert.Equal("Big", opportunities[0].Account?.Name);
        Assert.Null(opportunities[1].Account);
        Assert.Null(opportunities[2].Account);
        Assert.Equal("001B", opportunities[1].AccountId);
    }

    [Fact]
    public void Filters_on_a_parent_of_a_record_type_only_match_parents_of_that_type()
    {
        using var context = CreateContext();
        string? name = null;

        _ = context.Opportunities.Where(o => o.Account!.Name == "Big").Select(o => o.Id).ToList();
        _ = context.Opportunities.Where(o => o.Account!.Name != "Big").Select(o => o.Id).ToList();
        _ = context.Opportunities.Where(o => o.Account!.Name == name).Select(o => o.Id).ToList();
        _ = context.Opportunities.Where(o => o.Account!.Name!.StartsWith("B")).Select(o => o.Id).ToList();

        Assert.Equal(
        [
            "SELECT Id FROM Opportunity WHERE ((Account.RecordType.DeveloperName = 'Enterprise') AND (Account.Name = 'Big'))",
            "SELECT Id FROM Opportunity WHERE ((Account.RecordType.DeveloperName != 'Enterprise') OR (Account.Name != 'Big'))",
            "SELECT Id FROM Opportunity WHERE ((Account.RecordType.DeveloperName != 'Enterprise') OR (Account.Name = null))",
            "SELECT Id FROM Opportunity WHERE ((Account.RecordType.DeveloperName = 'Enterprise') AND Account.Name LIKE 'B%')"
        ], _executedSoql);
    }

    [Fact]
    public async Task Upserts_set_the_record_type_and_explicit_ids_need_no_lookup()
    {
        await using (var context = CreateContext())
        {
            context.Add(new EnterpriseAccount { Name = "Explicit", RecordTypeId = "012SMB" });
            await context.SaveChangesAsync();
        }

        Assert.Empty(_executedSoql);

        await using (var context = CreateContext())
        {
            context.KeyedAccounts.Upsert(new KeyedEnterpriseAccount { Number = "A-1", Name = "Upserted" });
            await context.SaveChangesAsync();
        }

        var upsert = _saves.Last().Single();
        Assert.Equal("PATCH", upsert.Method);
        Assert.Equal("012ENT", Assert.IsType<Dictionary<string, object?>>(upsert.Body)["RecordTypeId"]);
    }

    [Fact]
    public void A_record_type_entity_can_not_be_a_polymorphic_parent()
    {
        using var context = new PolymorphicContext(new DbContextOptionsBuilder<PolymorphicContext>().UseSalesforce(_client).Options);

        var exception = Assert.Throws<InvalidOperationException>(() => context.Tasks.Include(t => t.What).ToList());

        Assert.Contains("can't be the parent of the polymorphic relationship", exception.Message);
    }

    [Fact]
    public async Task Inserts_set_the_record_type_looked_up_once_per_context()
    {
        await using var context = CreateContext();

        context.AddRange(new EnterpriseAccount { Name = "A" }, new EnterpriseAccount { Name = "B" }, new Account { Name = "Plain" });
        await context.SaveChangesAsync();
        context.Add(new EnterpriseAccount { Name = "C" });
        context.Add(new EnterpriseAccount { Name = "D", RecordTypeId = "012SMB" });
        await context.SaveChangesAsync();

        Assert.Equal(["SELECT Id, DeveloperName FROM RecordType WHERE SobjectType = 'Account' AND IsActive = TRUE"], _executedSoql);
        var bodies = _saves.SelectMany(s => s).Select(r => Assert.IsType<Dictionary<string, object?>>(r.Body)).ToList();
        Assert.Equal([null, "012ENT", "012ENT", "012ENT", "012SMB"], bodies.Select(b => b.GetValueOrDefault("RecordTypeId") as string).Order());
    }

    [Fact]
    public async Task An_unknown_record_type_fails_clearly()
    {
        await using var context = CreateContext();
        context.Add(new Lead { Name = "X" });

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => context.SaveChangesAsync());

        Assert.Contains("has no active record type with that developer name", exception.Message);
        Assert.Empty(_saves);
    }

    [Fact]
    public async Task Org_validation_checks_the_record_type()
    {
        _client.DescribeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call => call.Arg<string>() switch
        {
            "Account" => new SalesforceObjectDescription
            {
                Name = "Account",
                Fields = [new() { Name = "Id", Type = "id" }, new() { Name = "Name", Type = "string" }, new() { Name = "RecordTypeId", Type = "reference" }, new() { Name = "Number__c", Type = "string", ExternalId = true }],
                ChildRelationships = [new("Contacts", "Contact", "AccountId"), new("Opportunities", "Opportunity", "AccountId")],
                RecordTypeInfos = [new() { DeveloperName = "Enterprise", RecordTypeId = "012ENT" }, new() { DeveloperName = "Master", RecordTypeId = "012000000000000AAA", Master = true }]
            },
            "Contact" => new SalesforceObjectDescription
            {
                Name = "Contact",
                Fields = [new() { Name = "Id", Type = "id" }, new() { Name = "Name", Type = "string" }, new() { Name = "AccountId", Type = "reference", RelationshipName = "Account", ReferenceTo = ["Account"] }],
                RecordTypeInfos = [new() { DeveloperName = "Partner", RecordTypeId = "012PAR", Available = false }]
            },
            "Opportunity" => new SalesforceObjectDescription
            {
                Name = "Opportunity",
                Fields = [new() { Name = "Id", Type = "id" }, new() { Name = "AccountId", Type = "reference", RelationshipName = "Account", ReferenceTo = ["Account"] }]
            },
            _ => new SalesforceObjectDescription
            {
                Name = call.Arg<string>(),
                Fields = [new() { Name = "Id", Type = "id" }, new() { Name = "Name", Type = "string" }]
            }
        });
        await using var context = CreateContext();

        var result = await context.Database.ValidateSalesforceModelAsync();

        Assert.Equal(
        [
            "Lead: 'Lead' has no record type 'Vendor' available to the API user.",
            "PartnerContact: The record type 'Partner' of 'Contact' is not available to the API user, so inserts fail."
        ], result.Issues.Select(i => $"{i.EntityType}: {i.Message}").Order());
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
        public DbSet<EnterpriseAccount> EnterpriseAccounts => Set<EnterpriseAccount>();
        public DbSet<Opportunity> Opportunities => Set<Opportunity>();
        public DbSet<KeyedEnterpriseAccount> KeyedAccounts => Set<KeyedEnterpriseAccount>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<EnterpriseAccount>().ToSalesforceObject("Account").HasSalesforceRecordType("Enterprise");
            // A lookup to RecordType, which isn't mapped: marked, as ValidateSalesforceModelAsync asks.
            modelBuilder.Entity<EnterpriseAccount>().Property(a => a.RecordTypeId).IsSalesforceReference();
            modelBuilder.Entity<Account>().HasMany(a => a.Partners).WithOne().HasForeignKey(c => c.AccountId);
            modelBuilder.Entity<Account>().Navigation(a => a.Partners).HasSalesforceRelationshipName("Contacts");
            modelBuilder.Entity<PartnerContact>().ToSalesforceObject("Contact").HasSalesforceRecordType("Partner");
            modelBuilder.Entity<Opportunity>().HasOne(o => o.Account).WithMany().HasForeignKey(o => o.AccountId);
            modelBuilder.Entity<Lead>().HasSalesforceRecordType("Vendor");
            modelBuilder.Entity<KeyedEnterpriseAccount>(b =>
            {
                b.ToSalesforceObject("Account").HasSalesforceRecordType("Enterprise");
                b.Property(a => a.Number).HasSalesforceFieldName("Number__c").IsSalesforceExternalId();
            });
        }
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public List<PartnerContact> Partners { get; set; } = [];
    }

    private class EnterpriseAccount
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? RecordTypeId { get; set; }
    }

    private class PartnerContact
    {
        public string Id { get; set; } = null!;
        public string? AccountId { get; set; }
        public string? Name { get; set; }
    }

    private class Opportunity
    {
        public string Id { get; set; } = null!;
        public string? AccountId { get; set; }
        public EnterpriseAccount? Account { get; set; }
    }

    private class KeyedEnterpriseAccount
    {
        public string Id { get; set; } = null!;
        public string? Number { get; set; }
        public string? Name { get; set; }
    }

    private class PolymorphicContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<PolyTask> Tasks => Set<PolyTask>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<PolyAccount>().ToSalesforceObject("Account").HasSalesforceRecordType("Enterprise");
    }

    [SalesforcePolymorphic(typeof(PolyAccount))]
    public readonly struct PolyWhat
    {
        public object? Value { get; }
        public PolyWhat(PolyAccount value) => Value = value;
    }

    public class PolyAccount
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
    }

    public class PolyTask
    {
        public string Id { get; set; } = null!;
        public string? WhatId { get; set; }
        public PolyWhat What { get; set; }
    }

    private class Lead
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
    }
}
