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
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Lonely" });
        _org.Add("Opportunity", new Dictionary<string, object?> { ["Name"] = "Big", ["AccountId"] = other });
        _org.Add("Opportunity", new Dictionary<string, object?> { ["Name"] = "Orphan" });
    }

    [Fact]
    public async Task Contains_over_a_query_of_another_object_is_a_semi_join()
    {
        Seed();
        await using var context = CreateContext();

        var with = context.Accounts.Where(a => context.Contacts.Select(c => c.AccountId).Contains(a.Id)).OrderBy(a => a.Name);
        Assert.Equal("SELECT Id, Name FROM Account WHERE Id IN (SELECT AccountId FROM Contact) ORDER BY Name ASC", with.ToQueryString());
        Assert.Equal(["Acme", "Other"], (await with.ToListAsync()).Select(a => a.Name));

        var without = context.Accounts.Where(a => !context.Contacts.Where(c => c.LastName != "Zed").Select(c => c.AccountId).Contains(a.Id)).OrderBy(a => a.Name);
        Assert.Equal("SELECT Id, Name FROM Account WHERE Id NOT IN (SELECT AccountId FROM Contact WHERE (LastName != 'Zed')) ORDER BY Name ASC",
            without.ToQueryString());
        Assert.Equal(["Lonely", "Other"], (await without.ToListAsync()).Select(a => a.Name));

        // A lookup tested against another object's Ids; the order and Distinct of the inner query don't matter.
        var contacts = context.Contacts
            .Where(c => context.Accounts.Where(a => a.Name == "Acme").Select(a => a.Id).Distinct().Contains(c.AccountId!))
            .OrderBy(c => c.LastName);
        Assert.Equal("SELECT Id, AccountId, LastName FROM Contact WHERE AccountId IN (SELECT Id FROM Account WHERE (Name = 'Acme')) ORDER BY LastName ASC",
            contacts.ToQueryString());
        Assert.Equal(["Doe", "Roe"], (await contacts.ToListAsync()).Select(c => c.LastName));
        Assert.EndsWith("WHERE AccountId IN (SELECT Id FROM Account)",
            context.Contacts.Where(c => context.Accounts.OrderBy(a => a.Name).Select(a => a.Id).Contains(c.AccountId!)).ToQueryString());

        // Two lookups that may both be null: as in LINQ, Salesforce matches a null to a null among the inner query's values
        // (verified against an org), so the contact with no account is IN the opportunities' accounts (one has none).
        var nullable = context.Contacts.Where(c => context.Opportunities.Select(o => o.AccountId).Contains(c.AccountId));
        Assert.EndsWith("WHERE AccountId IN (SELECT AccountId FROM Opportunity)", nullable.ToQueryString());
        Assert.Equal([null, "Zed"], (await nullable.ToListAsync()).Select(c => c.LastName).OrderBy(n => n));
        Assert.Equal(["Doe", "Roe"],
            (await context.Contacts.Where(c => !context.Opportunities.Select(o => o.AccountId).Contains(c.AccountId)).ToListAsync()).Select(c => c.LastName).OrderBy(n => n));

        // A null lookup is NOT IN a query of Ids, and the inner query's nulls don't empty a NOT IN as they would in SQL
        // (both verified against an org).
        var noAccount = context.Contacts.Where(c => !context.Accounts.Any(a => a.Id == c.AccountId));
        Assert.EndsWith("WHERE AccountId NOT IN (SELECT Id FROM Account)", noAccount.ToQueryString());
        Assert.Null(Assert.Single(await noAccount.ToListAsync()).LastName);
        Assert.Equal(["Doe", "Roe", "Zed"],
            (await context.Contacts.Where(c => context.Accounts.Select(a => a.Id).Contains(c.AccountId!)).ToListAsync()).Select(c => c.LastName).OrderBy(n => n));
        var allNamed = context.Accounts.Where(a => a.Contacts.All(c => c.LastName != null)).OrderBy(a => a.Name);
        Assert.EndsWith("WHERE Id NOT IN (SELECT AccountId FROM Contact WHERE (NOT (LastName != null))) ORDER BY Name ASC", allNamed.ToQueryString());
        Assert.Equal(["Acme", "Lonely", "Other"], (await allNamed.ToListAsync()).Select(a => a.Name));

        // With the inner query's nulls excluded, the contact with no account isn't IN them.
        var sameAccount = context.Contacts.Where(c => context.Opportunities.Where(o => o.AccountId != null).Select(o => o.AccountId).Contains(c.AccountId));
        Assert.EndsWith("WHERE AccountId IN (SELECT AccountId FROM Opportunity WHERE (AccountId != null))", sameAccount.ToQueryString());
        Assert.Equal(["Zed"], (await sameAccount.ToListAsync()).Select(c => c.LastName));
        Assert.Equal([null, "Doe", "Roe"],
            (await context.Contacts.Where(c => !context.Opportunities.Where(o => o.AccountId != null).Select(o => o.AccountId).Contains(c.AccountId))
                .ToListAsync()).Select(c => c.LastName).OrderBy(n => n));

        // Combined with other conditions and with Any (two semi-joins): Salesforce takes semi-joins only at the WHERE's top
        // level, not in a group of conditions in parentheses.
        var combined = context.Accounts
            .Where(a => a.Name != "Acme" && context.Contacts.Select(c => c.AccountId).Contains(a.Id) && a.Contacts.Any(c => c.LastName == "Zed"))
            .Where(a => a.Name != "Lonely")
            .Select(a => a.Name);
        Assert.Equal("SELECT Name FROM Account WHERE (Name != 'Acme') AND Id IN (SELECT AccountId FROM Contact) "
                     + "AND Id IN (SELECT AccountId FROM Contact WHERE (LastName = 'Zed')) AND (Name != 'Lonely')", combined.ToQueryString());
        Assert.Equal(["Other"], await combined.ToListAsync());
    }

    [Fact]
    public void Contains_over_a_query_refuses_what_Salesforce_would()
    {
        Seed();
        using var context = CreateContext();

        string Error(Func<object> query) => Assert.Throws<InvalidOperationException>(query).Message;

        Assert.Contains("can't query the same object", Error(() => context.Accounts.Where(a => context.Accounts.Select(p => p.Id).Contains(a.Id)).ToList()));
        Assert.Contains("SOQL doesn't allow LIMIT or OFFSET in it", Error(() => context.Accounts.Where(a => context.Contacts.Select(c => c.AccountId).Take(5).Contains(a.Id)).ToList()));
        Assert.Contains("isn't the key or a foreign key", Error(() => context.Accounts.Where(a => context.Contacts.Select(c => c.LastName).Contains(a.Name)).ToList()));
        Assert.Contains("don't point to the same object", Error(() => context.Accounts.Where(a => context.Contacts.Select(c => c.Id).Contains(a.Id)).ToList()));
        Assert.Contains("must select one field of Opportunity itself", Error(() => context.Contacts.Where(c => context.Opportunities.Select(o => o.Account!.Name).Contains(c.AccountId)).ToList()));
        Assert.Contains("doesn't nest semi-joins", Error(() => context.Accounts
            .Where(a => context.Contacts.Where(c => context.Opportunities.Where(o => o.AccountId != null).Select(o => o.AccountId).Contains(c.AccountId)).Select(c => c.AccountId).Contains(a.Id))
            .ToList()));

        // Not nested in another semi-join (Any or All over a query), nor paged inside one.
        Assert.Contains("SOQL doesn't nest semi-joins", Error(() => context.Accounts
            .Where(a => a.Contacts.Any(c => context.Opportunities.Where(o => o.AccountId != null).Select(o => o.AccountId).Contains(c.AccountId)))
            .ToList()));
        Assert.Contains("SOQL doesn't nest semi-joins", Error(() => context.Accounts
            .Where(a => a.Contacts.All(c => !context.Opportunities.Where(o => o.AccountId != null).Select(o => o.AccountId).Contains(c.AccountId)))
            .ToList()));
        Assert.Contains("SOQL doesn't nest semi-joins", Error(() => context.Contacts
            .Where(c => context.Accounts.Any(a => a.Id == c.AccountId && a.Contacts.Any(o => o.LastName == "Doe")))
            .ToList()));
        Assert.Contains("can't page", Error(() => context.Accounts.Where(a => a.Contacts.Take(2).Any()).ToList()));

        // Salesforce's rules for any subquery in a filter: not under OR or NOT, at most two.
        Assert.Contains("inside OR or a negated condition", Error(() => context.Accounts.Where(a => a.Name == "x" || context.Contacts.Select(c => c.AccountId).Contains(a.Id)).ToList()));
        Assert.Contains("inside OR or a negated condition", Error(() => context.Accounts.Where(a => !(a.Name == "x" && a.Contacts.Any())).ToList()));
        Assert.Contains("at most two semi-joins", Error(() => context.Accounts
            .Where(a => a.Contacts.Any(c => c.LastName == "Doe") && a.Contacts.Any(c => c.LastName == "Roe"))
            .Where(a => context.Contacts.Select(c => c.AccountId).Contains(a.Id))
            .ToList()));
    }

    [Fact]
    public async Task All_is_the_negation_of_Any()
    {
        Seed();
        await using var context = CreateContext();

        Assert.True(await context.Contacts.AllAsync(c => c.LastName != "Nobody"));
        Assert.False(await context.Contacts.AllAsync(c => c.LastName != "Doe"));
        // As in C#: a null LastName isn't "D...", so it fails the condition.
        Assert.False(await context.Contacts.Where(c => c.LastName != "Zed" && c.LastName != "Roe").AllAsync(c => c.LastName!.StartsWith("D")));
        Assert.True(await context.Contacts.Where(c => c.LastName != null && c.LastName != "Zed").AllAsync(c => c.LastName!.EndsWith("oe")));
        // A null LastName is != "Doe".
        Assert.True(context.Contacts.Where(c => c.LastName == null).All(c => c.LastName != "Doe"));
        Assert.True(await context.Contacts.Where(c => c.LastName == "Nobody").AllAsync(c => c.LastName == "Doe"));

        // In a filter: Id NOT IN (SELECT AccountId FROM Contact WHERE NOT ...).
        var allDoes = context.Accounts.Where(a => a.Contacts.All(c => c.LastName == "Doe" || c.LastName == "Roe")).OrderBy(a => a.Name);
        Assert.Equal("SELECT Id, Name FROM Account WHERE Id NOT IN (SELECT AccountId FROM Contact WHERE (NOT ((LastName = 'Doe') OR (LastName = 'Roe')))) ORDER BY Name ASC",
            allDoes.ToQueryString());
        Assert.Equal(["Acme", "Lonely"], (await allDoes.ToListAsync()).Select(a => a.Name));

        // Of a page: its rows, then a count of those that fail the condition (see SalesforceClientOperationTests).
        Assert.False(context.Contacts.OrderBy(c => c.LastName).Take(2).All(c => c.LastName != null));
        Assert.True(context.Contacts.OrderBy(c => c.LastName).Skip(1).Take(2).All(c => c.LastName != null));
    }

    [Fact]
    public async Task OrderBy_a_constant_or_a_variable_doesn_t_order()
    {
        Seed();
        await using var context = CreateContext();
        var key = 3;

        Assert.Equal("SELECT Id, AccountId, LastName FROM Contact", context.Contacts.OrderBy(c => 3).ToQueryString());
        Assert.Equal("SELECT Id, AccountId, LastName FROM Contact", context.Contacts.OrderBy(c => c.LastName).OrderByDescending(c => key).ToQueryString());
        Assert.Equal("SELECT Id, AccountId, LastName FROM Contact ORDER BY LastName ASC", context.Contacts.OrderBy(c => key).ThenBy(c => c.LastName).ToQueryString());
        Assert.Equal("SELECT Id, AccountId, LastName FROM Contact ORDER BY LastName DESC NULLS LAST", context.Contacts.OrderByDescending(c => c.LastName).ThenBy(c => 1).ToQueryString());
        Assert.Equal(4, (await context.Contacts.OrderBy(c => 3).ToListAsync()).Count);
        Assert.Equal(["Zed", "Roe", "Doe", null], (await context.Contacts.OrderBy(c => key).ThenByDescending(c => c.LastName).ToListAsync()).Select(c => c.LastName));

        // The rows still have no order for Last and ElementAt.
        Assert.Contains("Last needs an order", Assert.Throws<InvalidOperationException>(() => context.Contacts.OrderBy(c => 3).Last()).Message);
        Assert.Contains("ElementAt needs an order", Assert.Throws<InvalidOperationException>(() => context.Contacts.OrderBy(c => key).ThenBy(c => 1).ElementAt(1)).Message);
        Assert.Equal("Zed", (await context.Contacts.OrderBy(c => 3).ThenBy(c => c.LastName).LastAsync()).LastName);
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
        Assert.Contains("Salesforce matches Ids with their case", Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.Count(a => a.Id.ToLower() == "001")).Message);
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

        // A conversion evaluated on the client in the projection is fine, and in a filter compared with a value (SOQL's
        // LIKE, which ignores case), not with another field.
        Assert.Equal(["DOE", "ROE"], (await context.Contacts.Where(c => c.AccountId != null && c.LastName != "Zed").OrderBy(c => c.LastName)
            .Select(c => c.LastName!.ToUpper()).ToListAsync()));
        Assert.Equal(["Doe"], await context.Contacts.Where(c => c.LastName!.ToLower().StartsWith("d")).Select(c => c.LastName).ToListAsync());
        Assert.Contains("not with another field", Assert.Throws<InvalidOperationException>(() =>
            context.Contacts.Where(c => c.LastName!.ToLower() == c.Account!.Name!.ToLower()).ToList()).Message);
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
        public DbSet<Contact> Contacts => Set<Contact>();
        public DbSet<Opportunity> Opportunities => Set<Opportunity>();
    }

    private class Opportunity
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? AccountId { get; set; }
        public Account? Account { get; set; }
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
