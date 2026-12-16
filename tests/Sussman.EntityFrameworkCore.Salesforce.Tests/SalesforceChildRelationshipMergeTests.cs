using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Sussman.EntityFrameworkCore.Salesforce.Query.Internal;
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
        var doe = _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Doe", ["AccountId"] = "001A" });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Roe", ["AccountId"] = "001A" });
        _org.Add("Case", new Dictionary<string, object?> { ["Subject"] = "Broken", ["ContactId"] = doe });
        _org.Add("Case", new Dictionary<string, object?> { ["Subject"] = "Late", ["ContactId"] = doe });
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
    public async Task Children_projecting_their_parent_read_it_from_the_parent_row()
    {
        await using var context = CreateContext();

        // Was SELECT (SELECT Id, AccountId, LastName FROM Contacts) FROM Account, the accounts materialized from the
        // contacts' fields; refused after that. Now the projection is applied to the children on the client, the account
        // read from its own row (see SalesforceChildOuterFieldTests).
        var query = context.Accounts.OrderBy(a => a.Name).Select(a => new { Accounts = a.Contacts.Select(c => a).ToList() });

        var rows = await query.ToListAsync();
        Assert.Equal(["001A", "001A"], rows[0].Accounts.Select(x => x.Id));
        Assert.Empty(rows[1].Accounts);
    }

    [Fact]
    public async Task Children_projecting_a_parent_field_read_it_from_the_parent_row()
    {
        await using var context = CreateContext();

        // Read the contacts' Ids as the account's Name ("001A") before; refused after that.
        var query = context.Accounts.OrderBy(a => a.Name)
            .Select(a => new { Contacts = a.Contacts.Select(c => new { c.LastName, a.Name }).ToList() });

        Assert.Equal("SELECT Name, (SELECT LastName FROM Contacts) FROM Account ORDER BY Name ASC", query.ToQueryString());
        var rows = await query.ToListAsync();
        Assert.Equal(["Doe Acme", "Roe Acme"], rows[0].Contacts.Select(c => $"{c.LastName} {c.Name}").Order());
        Assert.Empty(rows[1].Contacts);
    }

    [Fact]
    public async Task Grandchildren_read_twice_through_merged_children_are_one_subquery()
    {
        await using var context = CreateContext();

        // Both reads of Contacts select Cases: merged, the contacts' subquery had (SELECT ... FROM Cases) twice.
        var query = context.Accounts.Include(a => a.Contacts).ThenInclude(c => c.Cases).OrderBy(a => a.Name)
            .Select(a => new { Account = a, CaseCounts = a.Contacts.Select(c => c.Cases.Count()).ToList() });

        Assert.Equal(
            "SELECT Id, Name, (SELECT Id, AccountId, LastName, (SELECT Id, ContactId, Subject FROM Cases) FROM Contacts) FROM Account ORDER BY Name ASC",
            query.ToQueryString());
        var rows = await query.ToListAsync();
        Assert.Equal([2, 0], rows[0].Account.Contacts.OrderBy(c => c.LastName).Select(c => c.Cases.Count));
        Assert.Equal([0, 2], rows[0].CaseCounts.Order());
        Assert.Empty(rows[1].CaseCounts);
    }

    [Fact]
    public void Grandchildren_projecting_a_grandparent_field_fail_translation()
    {
        using var context = CreateContext();

        // a.Name was read from the case row.
        var error = Assert.Throws<InvalidOperationException>(() => context.Accounts
            .Select(a => a.Contacts.Select(c => c.Cases.Select(x => new { x.Subject, a.Name }).ToList()).ToList())
            .ToQueryString());

        Assert.Contains("can't project an enclosing query's records or fields", error.Message);
    }

    [Fact]
    public void Children_read_twice_with_one_variable_are_one_subquery()
    {
        using var context = CreateContext();
        var name = "Doe";

        var soql = context.Accounts
            .Select(a => new { Count = a.Contacts.Count(c => c.LastName == name), Names = a.Contacts.Where(c => c.LastName == name).Select(c => c.LastName).ToList() })
            .ToQueryString();

        Assert.Equal(1, soql.Split("FROM Contacts").Length - 1);
    }

    [Fact]
    public void Children_read_twice_with_two_variables_say_to_use_one()
    {
        using var context = CreateContext();
        var first = "Doe";
        var second = "Doe";

        // The values are only known when the query runs, so the filters are compared with the variables' names.
        var error = Assert.Throws<InvalidOperationException>(() => context.Accounts
            .Select(a => new { One = a.Contacts.Count(c => c.LastName == first), Two = a.Contacts.Count(c => c.LastName == second) })
            .ToQueryString());

        Assert.Contains("differ only in the variables they use, which are compared by name, not value: use one variable for both", error.Message);
    }

    [Fact]
    public void A_parameter_is_unbound_outside_the_lambda_that_declares_it()
    {
        var x = Expression.Parameter(typeof(int), "x");
        var inner = Expression.Lambda<Func<int, int>>(x, x);

        // (k, g) => new { f = (x => x), y = x }: the second x is outside its lambda.
        var k = Expression.Parameter(typeof(int), "k");
        var g = Expression.Parameter(typeof(int), "g");
        var body = Expression.New(
            typeof(Tuple<Func<int, int>, int>).GetConstructors()[0], inner, x);

        Assert.True(SalesforceQueryableMethodTranslatingExpressionVisitor.UnboundParameterFinder.HasUnbound(Expression.Lambda(body, k, g)));
        Assert.False(SalesforceQueryableMethodTranslatingExpressionVisitor.UnboundParameterFinder.HasUnbound(
            Expression.Lambda(Expression.New(typeof(Tuple<Func<int, int>, int>).GetConstructors()[0], inner, k), k, g)));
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
        public DbSet<Case> Cases => Set<Case>();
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
        public List<Case> Cases { get; set; } = [];
    }

    private class Case
    {
        public string Id { get; set; } = null!;
        public string? Subject { get; set; }
        public string? ContactId { get; set; }
        public Contact? Contact { get; set; }
    }
}
