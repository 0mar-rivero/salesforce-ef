using Microsoft.EntityFrameworkCore;
using Sussman.EntityFrameworkCore.Salesforce.Testing;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>ElementAt, Last, SelectMany over a child relationship, and clear errors for what SOQL can't express.</summary>
public class SalesforceLinqGapsTests
{
    private readonly InMemorySalesforceOrg _org = new();

    private CrmContext CreateContext() => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforceInMemory(_org).Options);

    private void Seed()
    {
        var acme = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Acme" });
        var other = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Other" });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Doe", ["AccountId"] = acme });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Roe", ["AccountId"] = acme });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Zed", ["AccountId"] = other });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = null });
    }

    [Fact]
    public async Task ElementAt_and_Last_are_an_offset_and_the_reversed_order()
    {
        Seed();
        await using var context = CreateContext();

        Assert.Equal("Roe", (await context.Contacts.OrderBy(c => c.LastName).ElementAtAsync(2)).LastName);   // null first
        Assert.Null(await context.Contacts.OrderBy(c => c.LastName).ElementAtOrDefaultAsync(10));

        // Reversed: ascending puts nulls first, descending last, so the last row is the same as LINQ's.
        Assert.Equal("Zed", (await context.Contacts.OrderBy(c => c.LastName).LastAsync()).LastName);
        Assert.Null((await context.Contacts.OrderByDescending(c => c.LastName).LastAsync()).LastName);
        Assert.Equal("Roe", (await context.Contacts.OrderBy(c => c.LastName).LastAsync(c => c.AccountId != null && c.LastName != "Zed")).LastName);
        Assert.Null(await context.Contacts.OrderBy(c => c.LastName).LastOrDefaultAsync(c => c.LastName == "Nobody"));
    }

    [Fact]
    public async Task SelectMany_over_a_child_relationship_is_a_semi_join()
    {
        Seed();
        await using var context = CreateContext();

        var query = context.Accounts.Where(a => a.Name == "Acme").SelectMany(a => a.Contacts).OrderBy(c => c.LastName);

        Assert.Equal("SELECT Id, AccountId, LastName FROM Contact WHERE AccountId IN (SELECT Id FROM Account WHERE (Name = 'Acme')) ORDER BY LastName ASC",
            query.ToQueryString());
        Assert.Equal(["Doe", "Roe"], (await query.ToListAsync()).Select(c => c.LastName));
        Assert.Equal(["Doe", "Roe", "Zed"], (await context.Accounts.SelectMany(a => a.Contacts).Select(c => c.LastName).OrderBy(n => n).ToListAsync()));
    }

    [Fact]
    public async Task What_SOQL_can_t_express_fails_saying_why()
    {
        Seed();
        await using var context = CreateContext();

        Assert.Contains("returns only the children", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            context.Accounts.SelectMany(a => a.Contacts, (a, c) => new { a.Name, c.LastName }).ToListAsync())).Message);
        Assert.Contains("the children's projection can't use the parent's fields", Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.SelectMany(a => a.Contacts.Select(c => new { c.LastName, a.Name })).ToList()).Message);
        Assert.Contains("SOQL has no UNION", Assert.Throws<InvalidOperationException>(() =>
            context.Contacts.Where(c => c.LastName == "Doe").Concat(context.Contacts.Where(c => c.LastName == "Roe")).ToList()).Message);
        Assert.Contains("SOQL has no UNION", Assert.Throws<InvalidOperationException>(() =>
            context.Contacts.Select(c => c.LastName).Union(context.Accounts.Select(a => a.Name)).ToList()).Message);
        Assert.Contains("case-insensitively already", Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.Count(a => a.Name!.ToLower() == "acme")).Message);
        Assert.Contains("Last needs an order", Assert.Throws<InvalidOperationException>(() => context.Contacts.Last()).Message);
        Assert.Contains("Last after Skip or Take", Assert.Throws<InvalidOperationException>(() => context.Contacts.OrderBy(c => c.LastName).Take(2).Last()).Message);
    }

    [Fact]
    public async Task SelectMany_keeps_user_mode_and_refuses_what_Salesforce_would()
    {
        Seed();
        await using var context = CreateContext();

        Assert.EndsWith("WHERE AccountId IN (SELECT Id FROM Account WHERE (Name = 'Acme')) WITH USER_MODE",
            context.Accounts.WithUserMode().Where(a => a.Name == "Acme").SelectMany(a => a.Contacts).ToQueryString());

        Assert.Contains("order after the SelectMany", Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.OrderBy(a => a.Name).SelectMany(a => a.Contacts).ToList()).Message);
        Assert.Contains("doesn't nest them", Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.Where(a => a.Contacts.Any(c => c.LastName == "Doe")).SelectMany(a => a.Contacts).ToList()).Message);
        Assert.Contains("ElementAt needs an order", Assert.Throws<InvalidOperationException>(() => context.Contacts.ElementAt(1)).Message);
        Assert.Contains("ElementAt after Skip or Take", Assert.Throws<InvalidOperationException>(() =>
            context.Contacts.OrderBy(c => c.LastName).Take(3).ElementAt(1)).Message);

        // A conversion evaluated on the client in the projection is fine; only filters with it are refused.
        Assert.Equal(["DOE", "ROE"], (await context.Contacts.Where(c => c.AccountId != null && c.LastName != "Zed").OrderBy(c => c.LastName)
            .Select(c => c.LastName!.ToUpper()).ToListAsync()));
        Assert.Contains("case-insensitively already", Assert.Throws<InvalidOperationException>(() =>
            context.Contacts.Where(c => c.LastName!.ToLower().StartsWith("d")).ToList()).Message);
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
