using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

public class SalesforceRelationshipTests
{
    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();
    private readonly List<string> _executedSoql = [];

    public SalesforceRelationshipTests()
    {
        _client.When(c => c.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call => _executedSoql.Add(call.Arg<string>()));
        Returns();
    }

    private void Returns(params string[] records)
        => _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => Result(records));

    private static SalesforceQueryResult Result(string[] records, string? nextRecordsUrl = null)
        => JsonSerializer.Deserialize<SalesforceQueryResult>(
            $$"""{"totalSize":{{records.Length}},"done":{{(nextRecordsUrl == null ? "true" : "false")}},"nextRecordsUrl":{{(nextRecordsUrl == null ? "null" : $"\"{nextRecordsUrl}\"")}},"records":[{{string.Join(",", records)}}]}""")!;

    private CrmContext CreateContext(bool noTracking = false)
    {
        var builder = new DbContextOptionsBuilder<CrmContext>().UseSalesforce(_client);
        if (noTracking)
        {
            builder.UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking);
        }

        return new CrmContext(builder.Options);
    }

    private const string Acme = """{"Id":"001","Name":"Acme","OwnerId":"005"}""";

    #region Parent relationships

    [Fact]
    public async Task Include_reference_selects_parent_fields_and_fixes_up_both_sides()
    {
        Returns(
            """{"Id":"003A","LastName":"Doe","AccountId":"001","Account":""" + Acme + "}",
            """{"Id":"003B","LastName":"Roe","AccountId":"001","Account":""" + Acme + "}");

        await using var context = CreateContext();
        var contacts = await context.Contacts.Include(c => c.Account).ToListAsync();

        Assert.Equal(
            "SELECT Id, AccountId, LastName, Account.Id, Account.Name, Account.OwnerId FROM Contact",
            _executedSoql.Single());

        // Both contacts share one tracked Account instance, which lists both contacts.
        Assert.Same(contacts[0].Account, contacts[1].Account);
        Assert.Equal("Acme", contacts[0].Account!.Name);
        Assert.Equal(2, contacts[0].Account!.Contacts.Count);
        Assert.Equal(EntityState.Unchanged, context.Entry(contacts[0].Account!).State);
    }

    [Fact]
    public async Task Include_reference_without_parent_gives_null()
    {
        Returns("""{"Id":"003","LastName":"Doe","AccountId":null,"Account":null}""");

        await using var context = CreateContext();
        var contact = await context.Contacts.Include(c => c.Account).SingleAsync();

        Assert.Null(contact.Account);
        Assert.Single(context.ChangeTracker.Entries());
    }

    [Fact]
    public async Task Include_reference_fixes_up_without_tracking()
    {
        Returns("""{"Id":"003","LastName":"Doe","AccountId":"001","Account":""" + Acme + "}");

        await using var context = CreateContext(noTracking: true);
        var contact = await context.Contacts.Include(c => c.Account).SingleAsync();

        Assert.Empty(context.ChangeTracker.Entries());
        Assert.Equal("Acme", contact.Account!.Name);
        Assert.Same(contact, contact.Account.Contacts.Single());
    }

    [Fact]
    public async Task ThenInclude_selects_grandparent_fields()
    {
        Returns("""{"Id":"003","LastName":"Doe","AccountId":"001","Account":{"Id":"001","Name":"Acme","OwnerId":"005","Owner":{"Id":"005","Name":"Ada"}}}""");

        await using var context = CreateContext();
        var contact = await context.Contacts.Include(c => c.Account).ThenInclude(a => a!.Owner).SingleAsync();

        Assert.Equal(
            "SELECT Id, AccountId, LastName, Account.Id, Account.Name, Account.OwnerId, Account.Owner.Id, Account.Owner.Name FROM Contact LIMIT 2",
            _executedSoql.Single());
        Assert.Equal("Ada", contact.Account!.Owner!.Name);
    }

    [Fact]
    public void WithUserMode_adds_WITH_USER_MODE_to_the_top_level_query_only()
    {
        using var context = CreateContext();

        _ = context.Accounts.WithUserMode().Where(a => a.Name == "Acme").OrderBy(a => a.Name).Include(a => a.Contacts).ToList();
        _ = context.Contacts.WithUserMode().Count(c => c.Account!.Contacts.Any(x => x.LastName == "Doe"));
        _ = context.Accounts.FromSoql($"SELECT Id, Name, OwnerId FROM Account WHERE Name != null").WithUserMode().ToList();

        Assert.Equal(
            "SELECT Id, Name, OwnerId, (SELECT Id, AccountId, LastName FROM Contacts) FROM Account WHERE (Name = 'Acme') WITH USER_MODE ORDER BY Name ASC",
            _executedSoql[0]);
        // Not inside the semi-join's subquery.
        Assert.StartsWith("SELECT COUNT() FROM Contact WHERE ", _executedSoql[1]);
        Assert.EndsWith(")) WITH USER_MODE", _executedSoql[1]);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(_executedSoql[1], "WITH"));
        Assert.Equal("SELECT Id, Name, OwnerId FROM Account WHERE Name != null WITH USER_MODE", _executedSoql[2]);
    }

    [Fact]
    public void Include_with_Take_and_Skip()
    {
        // EF Core puts Take/Skip before the join; a parent's fields don't change which rows are returned.
        using var context = CreateContext();

        _ = context.Contacts.Include(c => c.Account).Take(5).ToList();
        _ = context.Contacts.OrderBy(c => c.LastName).Include(c => c.Account).Skip(10).Take(5).ToList();

        Assert.Equal(
        [
            "SELECT Id, AccountId, LastName, Account.Id, Account.Name, Account.OwnerId FROM Contact LIMIT 5",
            "SELECT Id, AccountId, LastName, Account.Id, Account.Name, Account.OwnerId FROM Contact ORDER BY LastName ASC LIMIT 5 OFFSET 10"
        ], _executedSoql);
    }

    [Fact]
    public void A_filter_through_a_parent_after_Take_is_rejected()
    {
        // Filtering after LIMIT would filter only the first rows; SOQL applies WHERE before LIMIT.
        using var context = CreateContext();

        Assert.Throws<InvalidOperationException>(() => context.Contacts.Take(5).Where(c => c.Account!.Name == "Acme").ToList());
    }

    [Fact]
    public void Filtering_and_projecting_through_parents_uses_relationship_paths()
    {
        using var context = CreateContext();

        Assert.Equal(
            "SELECT Id, AccountId, LastName FROM Contact WHERE (Account.Name = 'Acme')",
            context.Contacts.Where(c => c.Account!.Name == "Acme").ToQueryString());

        Assert.Equal(
            "SELECT LastName, Account.Owner.Name FROM Contact ORDER BY Account.Name ASC",
            context.Contacts.OrderBy(c => c.Account!.Name).Select(c => new { c.LastName, Owner = c.Account!.Owner!.Name }).ToQueryString());
    }

    [Fact]
    public async Task Projected_parent_fields_are_null_without_a_parent()
    {
        Returns("""{"LastName":"Doe","Account":null}""");

        await using var context = CreateContext();
        var row = await context.Contacts.Select(c => new { c.LastName, AccountName = c.Account!.Name }).SingleAsync();

        Assert.Equal("Doe", row.LastName);
        Assert.Null(row.AccountName);
    }

    [Fact]
    public void Custom_lookup_fields_use_their_relationship_name()
    {
        using var context = CreateContext();

        // Parent__c => Parent__r
        Assert.Equal(
            "SELECT Id, Name, Parent__c FROM Project__c WHERE (Parent__r.Name = 'Big')",
            context.Projects.Where(p => p.Parent!.Name == "Big").ToQueryString());
    }

    #endregion

    #region Child relationships

    [Fact]
    public async Task Include_collection_uses_a_child_subquery()
    {
        Returns("""
            {"Id":"001","Name":"Acme","OwnerId":"005","Contacts":{"totalSize":2,"done":true,"records":[
              {"Id":"003A","LastName":"Doe","AccountId":"001"},{"Id":"003B","LastName":"Roe","AccountId":"001"}]}}
            """);

        await using var context = CreateContext();
        var account = await context.Accounts.Include(a => a.Contacts).SingleAsync();

        Assert.Equal(
            "SELECT Id, Name, OwnerId, (SELECT Id, AccountId, LastName FROM Contacts) FROM Account LIMIT 2",
            _executedSoql.Single());
        Assert.Equal(["Doe", "Roe"], account.Contacts.Select(c => c.LastName).Order());
        Assert.All(account.Contacts, c => Assert.Same(account, c.Account));
        Assert.Equal(3, context.ChangeTracker.Entries().Count());
    }

    [Fact]
    public async Task Include_collection_without_children_gives_an_empty_collection()
    {
        Returns("""{"Id":"001","Name":"Acme","OwnerId":null,"Contacts":null}""");

        await using var context = CreateContext(noTracking: true);
        var account = await context.Accounts.Include(a => a.Contacts).SingleAsync();

        Assert.Empty(account.Contacts);
    }

    [Fact]
    public async Task Include_collection_fetches_further_pages_of_children()
    {
        Returns("""
            {"Id":"001","Name":"Acme","OwnerId":null,"Contacts":{"totalSize":2,"done":false,"nextRecordsUrl":"/next-contacts","records":[
              {"Id":"003A","LastName":"Doe","AccountId":"001"}]}}
            """);
        _client.GetNextRecordsAsync("/next-contacts", Arg.Any<CancellationToken>())
            .Returns(Result(["""{"Id":"003B","LastName":"Roe","AccountId":"001"}"""]));

        await using var context = CreateContext(noTracking: true);
        var account = await context.Accounts.Include(a => a.Contacts).SingleAsync();

        Assert.Equal(2, account.Contacts.Count);
        Assert.All(account.Contacts, c => Assert.Same(account, c.Account));
    }

    [Fact]
    public void Filtered_include_filters_the_child_subquery()
    {
        using var context = CreateContext();

        Assert.Equal(
            "SELECT Id, Name, OwnerId, (SELECT Id, AccountId, LastName FROM Contacts WHERE LastName LIKE 'D%' ORDER BY LastName ASC LIMIT 5) FROM Account",
            context.Accounts.Include(a => a.Contacts.Where(c => c.LastName!.StartsWith("D")).OrderBy(c => c.LastName).Take(5)).ToQueryString());
    }

    [Fact]
    public void Child_relationship_names_can_be_configured()
    {
        using var context = CreateContext();

        Assert.Equal(
            "SELECT Id, Name, Parent__c, (SELECT Id, Name, Parent__c FROM Subprojects__r) FROM Project__c",
            context.Projects.Include(p => p.Children).ToQueryString());
    }

    [Fact]
    public async Task Projected_collections_are_materialized()
    {
        Returns("""{"Name":"Acme","Contacts":{"totalSize":1,"done":true,"records":[{"Id":"003","LastName":"Doe","AccountId":"001"}]}}""");

        await using var context = CreateContext();
        var row = await context.Accounts.Select(a => new { a.Name, a.Contacts }).SingleAsync();

        Assert.Equal("Doe", row.Contacts.Single().LastName);
    }

    [Fact]
    public void Any_on_a_collection_becomes_a_semi_join()
    {
        using var context = CreateContext();

        Assert.Equal(
            "SELECT Id, Name, OwnerId FROM Account WHERE Id IN (SELECT AccountId FROM Contact WHERE (LastName = 'Doe'))",
            context.Accounts.Where(a => a.Contacts.Any(c => c.LastName == "Doe")).ToQueryString());

        Assert.Equal(
            "SELECT Id, Name, OwnerId FROM Account WHERE Id NOT IN (SELECT AccountId FROM Contact)",
            context.Accounts.Where(a => !a.Contacts.Any()).ToQueryString());
    }

    [Fact]
    public void A_correlation_inside_OR_is_rejected_rather_than_dropping_the_other_branch()
    {
        using var context = CreateContext();

        Assert.Throws<InvalidOperationException>(() => context.Accounts
            .Where(a => context.Contacts.Any(c => c.AccountId == a.Id || c.LastName == "Doe"))
            .ToQueryString());

        // The same correlation combined with && still translates.
        Assert.Equal(
            "SELECT Id, Name, OwnerId FROM Account WHERE Id IN (SELECT AccountId FROM Contact WHERE (LastName = 'Doe'))",
            context.Accounts.Where(a => context.Contacts.Any(c => c.AccountId == a.Id && c.LastName == "Doe")).ToQueryString());
    }

    #endregion

    #region Saving related records

    [Fact]
    public async Task Parent_and_children_are_inserted_in_one_request_with_references()
    {
        var calls = new List<IReadOnlyList<SalesforceCompositeSubrequest>>();
        var created = 0;
        _client.ExecuteCompositeAsync(Arg.Any<IReadOnlyList<SalesforceCompositeSubrequest>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var subrequests = call.Arg<IReadOnlyList<SalesforceCompositeSubrequest>>();
                calls.Add(subrequests);
                return subrequests
                    .Select(r => new SalesforceCompositeSubresponse(r.ReferenceId, 201,
                        JsonDocument.Parse($$"""{"id":"NEW{{created++}}","success":true}""").RootElement.Clone()))
                    .ToList();
            });

        await using var context = CreateContext();
        var account = new Account { Name = "Acme" };
        // Children added before the parent: the parent must still be inserted first.
        context.Contacts.Add(new Contact { LastName = "Doe", Account = account });
        context.Contacts.Add(new Contact { LastName = "Roe", Account = account });

        Assert.Equal(3, await context.SaveChangesAsync());

        var request = Assert.Single(calls);
        Assert.Equal("sobjects/Account", request[0].Url);
        Assert.All(request.Skip(1), r =>
        {
            Assert.Equal("sobjects/Contact", r.Url);
            Assert.Equal("@{op0.id}", ((Dictionary<string, object?>)r.Body!)["AccountId"]);
        });

        Assert.Equal("NEW0", account.Id);
        Assert.All(account.Contacts, c => Assert.Equal("NEW0", c.AccountId));
    }

    [Fact]
    public async Task Children_are_deleted_before_parents()
    {
        var calls = new List<IReadOnlyList<SalesforceCompositeSubrequest>>();
        _client.ExecuteCompositeAsync(Arg.Any<IReadOnlyList<SalesforceCompositeSubrequest>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var subrequests = call.Arg<IReadOnlyList<SalesforceCompositeSubrequest>>();
                calls.Add(subrequests);
                return subrequests.Select(r => new SalesforceCompositeSubresponse(r.ReferenceId, 204, default)).ToList();
            });

        await using var context = CreateContext();
        var account = new Account { Id = "001", Name = "Acme" };
        var contact = new Contact { Id = "003", LastName = "Doe", AccountId = "001" };
        context.AttachRange(account, contact);
        context.Remove(account);
        context.Remove(contact);

        await context.SaveChangesAsync();

        // Separate requests: Salesforce cascades an account's delete to its contacts and then fails the contact's own
        // delete in the same transaction. (With OnDelete(DeleteBehavior.Cascade), only the account's delete is sent.)
        Assert.Equal([["sobjects/Contact/003"], ["sobjects/Account/001"]], calls.Select(c => c.Select(r => r.Url).ToArray()));
    }

    #endregion

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
        public DbSet<Contact> Contacts => Set<Contact>();
        public DbSet<User> Users => Set<User>();
        public DbSet<Project> Projects => Set<Project>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Project>(b =>
            {
                b.ToSalesforceObject("Project__c");
                b.Property(p => p.ParentId).HasSalesforceFieldName("Parent__c");
                b.HasOne(p => p.Parent).WithMany(p => p.Children).HasForeignKey(p => p.ParentId);
                b.Navigation(p => p.Children).HasSalesforceRelationshipName("Subprojects__r");
            });
        }
    }

    private class User
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? OwnerId { get; set; }
        public User? Owner { get; set; }
        public List<Contact> Contacts { get; set; } = [];
    }

    private class Contact
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public string? AccountId { get; set; }
        public Account? Account { get; set; }
    }

    private class Project
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? ParentId { get; set; }
        public Project? Parent { get; set; }
        public List<Project> Children { get; set; } = [];
    }
}
