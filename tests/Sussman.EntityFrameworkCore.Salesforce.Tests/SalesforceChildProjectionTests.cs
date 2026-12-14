using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>Children projected into the result (<c>a.Contacts.Select(c =&gt; new { c.LastName }).ToList()</c>): a child relationship subquery.</summary>
public class SalesforceChildProjectionTests
{
    private const string AcmeWithContacts = """
        {"Id":"001","Name":"Acme","Contacts":{"totalSize":2,"done":true,"records":[
          {"Id":"003A","LastName":"Doe","Account":{"Name":"Acme"}},{"Id":"003B","LastName":"Roe","Account":{"Name":"Acme"}}]}}
        """;

    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();
    private readonly List<string> _soql = [];

    public SalesforceChildProjectionTests()
    {
        _client.When(c => c.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())).Do(call => _soql.Add(call.Arg<string>()));
        Returns(AcmeWithContacts);
    }

    private void Returns(params string[] records)
        => _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ => JsonSerializer.Deserialize<SalesforceQueryResult>(
            $$"""{"totalSize":{{records.Length}},"done":true,"records":[{{string.Join(",", records)}}]}""")!);

    private CrmContext CreateContext() => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(_client).Options);

    [Fact]
    public async Task Children_are_shaped_into_records_from_one_query()
    {
        await using var context = CreateContext();

        var account = await context.Accounts
            .Where(a => a.Id == "001")
            .Select(a => new AccountDetails(a.Id, a.Name, a.Contacts.Select(c => new ContactSummary(c.Id, c.LastName)).ToList()))
            .SingleOrDefaultAsync();

        Assert.Equal("SELECT Id, Name, (SELECT Id, LastName FROM Contacts) FROM Account WHERE (Id = '001') LIMIT 2", _soql.Single());
        Assert.Equal([new ContactSummary("003A", "Doe"), new ContactSummary("003B", "Roe")], account!.Contacts);
    }

    [Fact]
    public async Task Children_can_be_filtered_ordered_limited_and_read_their_parents()
    {
        await using var context = CreateContext();

        var rows = await context.Accounts
            .Select(a => new
            {
                a.Id,
                Contacts = a.Contacts.Where(c => c.LastName != "X").OrderBy(c => c.LastName).Take(5)
                    .Select(c => new { c.LastName, AccountName = c.Account!.Name }).ToList()
            })
            .ToListAsync();

        Assert.Equal(
            "SELECT Id, (SELECT LastName, Account.Name FROM Contacts WHERE (LastName != 'X') ORDER BY LastName ASC LIMIT 5) FROM Account",
            _soql.Single());
        Assert.Equal([("Doe", "Acme"), ("Roe", "Acme")], rows.Single().Contacts.Select(c => (c.LastName, c.AccountName)));
    }

    [Fact]
    public void The_README_s_example_translates_as_documented()
    {
        using var context = CreateContext();

        var soql = context.Accounts.Select(a => new
        {
            a.Name,
            Contacts = a.Contacts.Where(c => c.Email != null).OrderBy(c => c.LastName).Take(5).Select(c => new { c.LastName, c.Email }).ToList()
        }).ToQueryString();

        Assert.Equal("SELECT Name, (SELECT Email, LastName FROM Contacts WHERE (Email != null) ORDER BY LastName ASC LIMIT 5) FROM Account", soql);
    }

    [Fact]
    public async Task Children_as_arrays_and_values()
    {
        await using var context = CreateContext();

        var names = (await context.Accounts.Select(a => new { Names = a.Contacts.Select(c => c.LastName).ToArray() }).ToListAsync()).Single().Names;

        Assert.Equal(new[] { "Doe", "Roe" }, names.Select(n => n!));
        Assert.Equal("SELECT (SELECT LastName FROM Contacts) FROM Account", _soql.Single());
    }

    [Fact]
    public async Task A_parent_without_children_has_an_empty_list()
    {
        Returns("""{"Id":"001","Name":"Acme","Contacts":null}""");
        await using var context = CreateContext();

        var account = (await context.Accounts.Select(a => new AccountDetails(a.Id, a.Name, a.Contacts.Select(c => new ContactSummary(c.Id, c.LastName)).ToList()))
            .ToListAsync()).Single();

        Assert.Empty(account.Contacts);
    }

    public record AccountDetails(string Id, string? Name, List<ContactSummary> Contacts);

    public record ContactSummary(string Id, string? LastName);

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
    }

    public class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public List<Contact> Contacts { get; set; } = [];
    }

    public class Contact
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public string? Email { get; set; }
        public string? AccountId { get; set; }
        public Account? Account { get; set; }
    }
}
