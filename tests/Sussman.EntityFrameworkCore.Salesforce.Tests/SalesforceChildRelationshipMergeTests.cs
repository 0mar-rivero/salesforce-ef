using Microsoft.EntityFrameworkCore;
using Sussman.EntityFrameworkCore.Salesforce.Testing;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>
/// What the EF Core specification suites found once they used Northwind's Customer/Orders relationship: a child
/// relationship read twice in one query (Salesforce rejects "Cannot follow the same aggregate relationship twice"), and a
/// GroupBy result selector EF Core passes with a parameter it doesn't declare, and nullable aggregates of no children.
/// </summary>
public class SalesforceChildRelationshipMergeTests
{
    private readonly InMemorySalesforceOrg _org = new();

    public SalesforceChildRelationshipMergeTests()
    {
        _org.Add("Account", new Dictionary<string, object?> { ["Id"] = "001A", ["Name"] = "Acme" });
        _org.Add("Account", new Dictionary<string, object?> { ["Id"] = "001B", ["Name"] = "Beta" });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Doe", ["AccountId"] = "001A" });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Roe", ["AccountId"] = "001A" });
    }

    private CrmContext CreateContext() => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforceInMemory(_org).Options);

    [Fact]
    public async Task Children_projected_and_counted_are_one_subquery()
    {
        await using var context = CreateContext();

        var query = context.Accounts.OrderBy(a => a.Name)
            .Select(a => new { a.Name, Names = a.Contacts.Select(c => c.LastName).ToList(), Count = a.Contacts.Count() });

        Assert.Equal("SELECT Name, (SELECT LastName FROM Contacts) FROM Account ORDER BY Name ASC", query.ToQueryString());
        Assert.Equal(
            [("Acme", "Doe,Roe", 2), ("Beta", "", 0)],
            (await query.ToListAsync()).Select(r => (r.Name, string.Join(",", r.Names.Order()), r.Count)));
    }

    [Fact]
    public async Task Included_children_also_projected_are_one_subquery()
    {
        await using var context = CreateContext();

        var query = context.Accounts.Include(a => a.Contacts).OrderBy(a => a.Name)
            .Select(a => new { Account = a, Names = a.Contacts.Select(c => c.LastName).ToList() });

        Assert.Equal("SELECT Id, Name, (SELECT Id, AccountId, LastName FROM Contacts) FROM Account ORDER BY Name ASC", query.ToQueryString());
        var rows = await query.ToListAsync();
        Assert.Equal([2, 0], rows.Select(r => r.Account.Contacts.Count));
        Assert.Equal(["Doe,Roe", ""], rows.Select(r => string.Join(",", r.Names.Order())));
    }

    [Fact]
    public void Children_read_twice_with_different_filters_are_refused()
    {
        using var context = CreateContext();

        var error = Assert.Throws<InvalidOperationException>(() => context.Accounts
            .Select(a => new { Does = a.Contacts.Count(c => c.LastName == "Doe"), All = a.Contacts.Count() })
            .ToQueryString());

        Assert.Contains("can follow the child relationship 'Contacts' of Account only once in a query", error.Message);
    }

    [Fact]
    public async Task A_nullable_aggregate_of_no_children_is_null()
    {
        await using var context = CreateContext();

        var query = context.Accounts.OrderBy(a => a.Name)
            .Select(a => new { Max = (int?)a.Contacts.Max(c => c.LastName!.Length), Average = (double?)a.Contacts.Average(c => c.LastName!.Length) });

        // Acme's contacts are Doe and Roe; Beta has none, which failed with "Sequence contains no elements".
        Assert.Equal([(3, 3.0), (null, null)], (await query.ToListAsync()).Select(r => (r.Max, r.Average)));
    }

    [Fact]
    public async Task A_non_nullable_aggregate_of_no_children_throws_as_LINQ_does()
    {
        await using var context = CreateContext();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => context.Accounts.Select(a => a.Contacts.Max(c => c.LastName!.Length)).ToListAsync());
    }

    [Fact]
    public async Task Children_projected_as_a_sequence_without_ToList_are_a_subquery()
    {
        await using var context = CreateContext();

        // Failed translation without ToList().
        var query = context.Accounts.OrderBy(a => a.Name)
            .Select(a => new { a.Name, Does = a.Contacts.Where(c => c.LastName == "Doe").Select(c => c.LastName) });

        Assert.Equal("SELECT Name, (SELECT LastName FROM Contacts WHERE (LastName = 'Doe')) FROM Account ORDER BY Name ASC", query.ToQueryString());
        Assert.Equal([("Acme", "Doe"), ("Beta", "")], (await query.ToListAsync()).Select(r => (r.Name, string.Join(",", r.Does))));
    }

    [Fact]
    public void Children_projecting_their_parent_fail_translation()
    {
        using var context = CreateContext();

        // Was SELECT (SELECT Id, AccountId, LastName FROM Contacts) FROM Account, the accounts materialized from the
        // contacts' fields.
        var error = Assert.Throws<InvalidOperationException>(() => context.Accounts
            .Select(a => new { Accounts = a.Contacts.Select(c => a).ToList() })
            .ToQueryString());

        Assert.Contains("selects only the children's fields, so its rows can't project the parent", error.Message);
    }

    [Fact]
    public void Children_projecting_a_parent_field_fail_translation()
    {
        using var context = CreateContext();

        // Read the contacts' Ids as the account's Name ("001A") before.
        var error = Assert.Throws<InvalidOperationException>(() => context.Accounts
            .Select(a => new { Contacts = a.Contacts.Select(c => new { c.LastName, a.Name }).ToList() })
            .ToQueryString());

        Assert.Contains("selects only the children's fields, so its rows can't project the parent", error.Message);
    }

    [Fact]
    public void A_GroupBy_result_selector_projecting_the_group_fails_translation()
    {
        using var context = CreateContext();

        // EF Core passes (k, g) => new { k, es } here: es isn't the selector's parameter. It failed compiling the shaper
        // ("variable 'es' ... referenced from scope '', but it is not defined").
        var error = Assert.Throws<InvalidOperationException>(() => context.Contacts
            .GroupBy(c => c.AccountId, (k, es) => new { k, es })
            .Select(g => g.es.Count())
            .ToQueryString());

        Assert.Contains("could not be translated", error.Message);
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
        public DbSet<Contact> Contacts => Set<Contact>();
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public List<Contact> Contacts { get; set; } = [];
    }

    private class Contact
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public string? AccountId { get; set; }
        public Account? Account { get; set; }
    }
}
