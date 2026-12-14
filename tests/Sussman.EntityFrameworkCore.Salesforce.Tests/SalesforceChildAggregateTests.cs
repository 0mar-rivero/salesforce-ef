using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>Aggregates over child relationships in projections, computed from a child subquery's rows.</summary>
public class SalesforceChildAggregateTests
{
    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();
    private readonly List<string> _executedSoql = [];

    public SalesforceChildAggregateTests()
    {
        _client.When(c => c.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call => _executedSoql.Add(call.Arg<string>()));
        _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(JsonSerializer.Deserialize<SalesforceQueryResult>("""
                {"totalSize":2,"done":true,"records":[
                  {"Name":"Acme",
                   "Contacts":{"totalSize":2,"done":true,"records":[{"Id":"003A"},{"Id":"003B"}]},
                   "Opportunities":{"totalSize":2,"done":true,"records":[{"Amount":100},{"Amount":50}]}},
                  {"Name":"Globex","Contacts":null,"Opportunities":null}]}
                """)!);
    }

    private CrmContext CreateContext() => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(_client).Options);

    [Fact]
    public async Task Count_and_Sum_of_children_are_computed_from_a_subquery()
    {
        await using var context = CreateContext();

        var rows = await context.Accounts
            .Select(a => new
            {
                a.Name,
                Contacts = a.Contacts.Count(),
                Won = a.Opportunities.Where(o => o.IsWon).Sum(o => o.Amount)
            })
            .ToListAsync();

        Assert.Equal(
            "SELECT Name, (SELECT Id FROM Contacts), (SELECT Amount FROM Opportunities WHERE (IsWon = TRUE)) FROM Account",
            _executedSoql.Single());
        Assert.Equal([("Acme", 2, 150m), ("Globex", 0, 0m)], rows.Select(r => (r.Name, r.Contacts, r.Won ?? 0m)));
    }

    [Fact]
    public void Any_Max_and_counting_with_a_predicate()
    {
        using var context = CreateContext();

        var rows = context.Accounts
            .Select(a => new
            {
                HasContacts = a.Contacts.Any(),
                Named = a.Contacts.Count(c => c.LastName == "Smith"),
                Largest = a.Opportunities.Max(o => o.Amount)
            })
            .ToList();

        Assert.Equal(
            "SELECT (SELECT Id FROM Contacts), (SELECT Id FROM Contacts WHERE (LastName = 'Smith')), (SELECT Amount FROM Opportunities) FROM Account",
            _executedSoql.Single());
        Assert.True(rows[0].HasContacts);
        Assert.Equal(100m, rows[0].Largest);
        Assert.False(rows[1].HasContacts);
        Assert.Null(rows[1].Largest);
    }

    [Fact]
    public void Nothing_is_tracked()
    {
        using var context = CreateContext();

        _ = context.Accounts.Select(a => new { a.Name, Count = a.Contacts.Count() }).ToList();

        Assert.Empty(context.ChangeTracker.Entries());
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public List<Contact> Contacts { get; set; } = [];
        public List<Opportunity> Opportunities { get; set; } = [];
    }

    private class Contact
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public string? AccountId { get; set; }
    }

    private class Opportunity
    {
        public string Id { get; set; } = null!;
        public decimal? Amount { get; set; }
        public bool IsWon { get; set; }
        public string? AccountId { get; set; }
    }
}
