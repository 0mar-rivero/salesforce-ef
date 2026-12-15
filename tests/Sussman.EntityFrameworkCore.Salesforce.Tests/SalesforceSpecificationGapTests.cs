using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Sussman.EntityFrameworkCore.Salesforce.Testing;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>
/// Behaviors the EF Core specification suites (Select, aggregate operators, GroupBy, miscellaneous) found missing or
/// wrong: values captured in projections, groups filtered and ordered before their Select, a top-level Contains, clear
/// errors for subqueries SOQL can't nest, and cancellation and concurrent use of a context.
/// </summary>
public class SalesforceSpecificationGapTests
{
    private readonly InMemorySalesforceOrg _org = new();
    private readonly List<string> _logs = [];

    private CrmContext CreateContext()
        => new(new DbContextOptionsBuilder<CrmContext>()
            .UseSalesforceInMemory(_org)
            .LogTo(_logs.Add, [CoreEventId.QueryCanceled])
            .Options);

    private void Seed()
    {
        _org.Add("Account", new Dictionary<string, object?> { ["Id"] = "001A", ["Name"] = "Acme" });
        _org.Add("Account", new Dictionary<string, object?> { ["Id"] = "001B", ["Name"] = "Beta" });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Doe", ["AccountId"] = "001A" });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Roe", ["AccountId"] = "001A" });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Zed", ["AccountId"] = "001B" });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Lee", ["AccountId"] = null });
    }

    [Fact]
    public async Task A_captured_value_in_a_projection_is_read_from_the_query_parameters()
    {
        Seed();
        await using var context = CreateContext();

        foreach (var flag in new[] { true, false })
        {
            var query = context.Accounts.OrderBy(a => a.Name).Select(a => new { a.Name, Flag = flag });

            Assert.Equal("SELECT Name FROM Account ORDER BY Name ASC", query.ToQueryString());
            Assert.Equal([("Acme", flag), ("Beta", flag)], (await query.ToListAsync()).Select(r => (r.Name, r.Flag)));
        }
    }

    [Fact]
    public async Task Groups_filtered_and_ordered_before_the_Select_are_HAVING_and_ORDER_BY()
    {
        Seed();
        await using var context = CreateContext();

        var filtered = context.Contacts.GroupBy(c => c.AccountId).Where(g => g.Count() > 1).Select(g => new { g.Key, Count = g.Count() });
        Assert.Equal("SELECT AccountId g0, COUNT(Id) a1 FROM Contact GROUP BY AccountId HAVING (COUNT(Id) > 1)", filtered.ToQueryString());
        Assert.Equal([("001A", 2)], (await filtered.ToListAsync()).Select(g => (g.Key, g.Count)));

        var byKey = context.Contacts.GroupBy(c => c.AccountId).Where(g => g.Key == "001B").Select(g => g.Count());
        Assert.Equal("SELECT COUNT(Id) a0, AccountId g1 FROM Contact GROUP BY AccountId HAVING (AccountId = '001B')", byKey.ToQueryString());
        Assert.Equal([1], await byKey.ToListAsync());

        var ordered = context.Contacts.GroupBy(c => c.AccountId).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).Select(g => g.Key);
        Assert.Equal(
            "SELECT AccountId g0, COUNT(Id) a1 FROM Contact GROUP BY AccountId ORDER BY COUNT(Id) DESC, AccountId ASC",
            ordered.ToQueryString());
        Assert.Equal(["001A", null, "001B"], await ordered.ToListAsync());

        // Counting the filtered groups.
        Assert.Equal(1, await context.Contacts.GroupBy(c => c.AccountId).Where(g => g.Count() > 1).CountAsync());
        Assert.Equal(2, await context.Contacts.GroupBy(c => c.AccountId).CountAsync(g => g.Count() == 1));
    }

    [Fact]
    public async Task Contains_over_a_query_s_values_is_a_count()
    {
        Seed();
        await using var context = CreateContext();

        Assert.True(await context.Contacts.Select(c => c.LastName).ContainsAsync("roe"));   // SOQL compares text case-insensitively
        Assert.False(await context.Contacts.Select(c => c.LastName).ContainsAsync("Nobody"));
        string? none = null;
        Assert.True(context.Contacts.Select(c => c.AccountId).Contains(none));
    }

    [Fact]
    public async Task What_SOQL_can_t_nest_fails_saying_why()
    {
        Seed();
        await using var context = CreateContext();

        // A query of another object in a projection: was an ArgumentException ("must be reducible node").
        Assert.Contains("SOQL nests only child relationship subqueries in a SELECT, not a query of Contact", Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.Select(a => context.Contacts.Where(c => c.LastName == "Doe").Select(c => c.LastName).FirstOrDefault()).ToList()).Message);
        Assert.Contains("not a query of Contact", Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.GroupBy(a => a.Name).Select(g => new { g.Key, First = context.Contacts.Select(c => c.LastName).FirstOrDefault() }).ToList()).Message);

        // The children's projection reading the parent's fields: was the children's fields read as the parent's.
        Assert.Contains("the children's projection can't use the parent's fields", Assert.Throws<InvalidOperationException>(() =>
            (from a in context.Accounts
             from c in context.Contacts.Where(c => c.AccountId == a.Id).Select(c => new { c.LastName, a.Name })
             select c).ToList()).Message);

        // The same through a parent projected by an earlier Select, and through the navigation.
        Assert.Contains("the children's projection can't use the parent's fields", Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.Select(a => new { a.Id, a.Name })
                .SelectMany(x => context.Contacts.Where(c => c.AccountId == x.Id).Select(c => new { c.LastName, x.Name })).ToList()).Message);
        Assert.Contains("the children's projection can't use the parent's fields", Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.Select(a => new { a.Name, a.Contacts })
                .SelectMany(x => x.Contacts.Select(c => new { c.LastName, x.Name })).ToList()).Message);

        // One record of a query matched to each row other than through a child relationship (one child of it is a
        // child subquery with LIMIT 1, see SalesforceSingleChildTests).
        Assert.Contains("SOQL can't nest this query of Contact matched to each row in a SELECT: it nests only a child relationship's records", Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.Select(a => context.Contacts.Where(c => c.LastName == a.Name).FirstOrDefault()).ToList()).Message);

        // Contains over values without ==.
        Assert.Contains("compared with ==", Assert.Throws<InvalidOperationException>(() =>
            context.Contacts.Select(c => c.Code).Contains(new Code("x"))).Message);

        // An unmapped member in an aggregate says which.
        Assert.Contains("Translation of member 'Unmapped' on entity type 'Account' failed", Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.Sum(a => a.Unmapped)).Message);

        // And in a child relationship's All in a projection (which translates as !Any(!pred) otherwise).
        Assert.Contains("Translation of member 'Unmapped' on entity type 'Contact' failed", Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.Select(a => a.Contacts.All(c => c.Unmapped == "x")).ToList()).Message);

        // GroupBy of a child relationship in a projection: was an ArgumentException ("must be reducible node"). The provider
        // recognizes EF Core's private node by its type name, so these fail on a framework where it changes.
        const string Grouped = "SOQL can't group records in a SELECT: a child relationship subquery has no GROUP BY";
        Assert.Contains(Grouped, Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.Select(a => a.Contacts.GroupBy(c => c.LastName).ToList()).ToList()).Message);
        Assert.Contains(Grouped, Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.Select(a => new { a.Name, Groups = a.Contacts.GroupBy(c => c.LastName) }).ToList()).Message);
        Assert.Contains(Grouped, Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.Select(a => a.Contacts.GroupBy(c => c.LastName).Select(g => g.Key).ToList()).ToList()).Message);
        Assert.Contains(Grouped, Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.Select(a => a.Contacts.GroupBy(c => c.LastName).Count()).ToList()).Message);

        // A grouped query of another object in a projection isn't called the children's.
        Assert.Contains("SOQL nests only child relationship subqueries in a SELECT, and can't return groups of records", Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.Select(a => context.Contacts.GroupBy(c => c.LastName).ToList()).ToList()).Message);

        // A string method of a computed value says why (was no reason given).
        Assert.Contains("SOQL filters can't concatenate text with fields", Assert.Throws<InvalidOperationException>(() =>
            context.Contacts.Where(c => (c.LastName + "x").StartsWith("D")).ToList()).Message);
        Assert.Contains("SOQL filters can't concatenate text with fields", Assert.Throws<InvalidOperationException>(() =>
            context.Contacts.Where(c => (c == null ? null : c.LastName + "x").StartsWith("D")).ToList()).Message);
    }

    [Fact]
    public async Task A_string_method_of_a_conditional_s_null_branch_is_false()
    {
        Seed();
        await using var context = CreateContext();

        // (test ? null : field).StartsWith(...) is the condition over each branch: null.StartsWith(...) is false, as a null
        // field's LIKE is (was "'null.StartsWith("D")' couldn't be evaluated: Object reference not set ...").
        var startsWith = context.Contacts.Where(c => (c.AccountId == "001B" ? null : c.LastName).StartsWith("Z"));
        Assert.EndsWith("WHERE ((NOT (AccountId = '001B')) AND LastName LIKE 'Z%')", startsWith.ToQueryString());
        Assert.Empty(await startsWith.ToListAsync());

        var contains = context.Contacts.Where(c => (c.AccountId != null ? c.LastName : null).Contains("e"));
        Assert.Equal(["Doe", "Roe", "Zed"], (await contains.Select(c => c.LastName).ToListAsync()).Order());

        // A variable's value as the branch: false when it's null as the query runs, compared when it isn't.
        foreach (var (name, expected) in new[] { ((string?)null, new[] { "Zed" }), ("Zoe", ["Doe", "Roe", "Zed"]) })
        {
            var variable = context.Contacts.Where(c => (c.AccountId == "001A" ? name : c.LastName).StartsWith("Z"));
            Assert.Equal(expected, (await variable.Select(c => c.LastName).ToListAsync()).Order());
        }

        // Methods of a variable chained (each value read once), null or not when the query runs.
        foreach (var (name, expected) in new[] { ((string?)null, new[] { "Zed" }), (" zoe ", ["Doe", "Roe", "Zed"]) })
        {
            var other = "zed";
            var chained = context.Contacts.Where(c => (c.AccountId == "001A" ? name : c.AccountId == "001B" ? other : "lee").Trim().ToUpper().StartsWith("Z"));
            Assert.Equal(expected, (await chained.Select(c => c.LastName).ToListAsync()).Order());
        }

        // Equals of a null is whether the argument is null, as LastName = null is for the field's branch.
        foreach (var (name, expected) in new[] { ((string?)null, new[] { "Zed" }), ("Doe", ["Doe"]) })
        {
            var equals = context.Contacts.Where(c => (c.AccountId == "001B" ? null : c.LastName).Equals(name));
            Assert.Equal(expected, (await equals.Select(c => c.LastName).ToListAsync()).Order());
        }

        // A member of a null of a non-nullable type (null.Length) compares as a null, lifted: > false, negated true.
        Assert.Equal(["Doe", "Roe", "Zed"], (await context.Contacts.Where(c => (c.AccountId == null ? null : "abc").Length > 2)
            .Select(c => c.LastName).ToListAsync()).Order());
        Assert.Equal(["Lee"], await context.Contacts.Where(c => !((c.AccountId == null ? null : "abc").Length > 2))
            .Select(c => c.LastName).ToListAsync());

        // A Nullable<T>'s methods work on a null, as in .NET: they aren't propagated.
        Assert.Equal(["Doe", "Roe"], (await context.Contacts.Where(c => (c.AccountId == "001A" ? (int?)null : 5).Equals(null))
            .Select(c => c.LastName).ToListAsync()).Order());
        Assert.Equal(["Doe", "Roe"], (await context.Contacts.Where(c => (c.AccountId == "001A" ? (int?)null : 5).ToString() == "")
            .Select(c => c.LastName).ToListAsync()).Order());

        // Negated, the null branch is true, as NOT of a null text field's LIKE is in Salesforce.
        var negated = context.Contacts.Where(c => !(c.AccountId == "001A" ? null : c.LastName).EndsWith("e"));
        Assert.Equal(["Doe", "Roe", "Zed"], (await negated.Select(c => c.LastName).ToListAsync()).Order());
    }

    [Fact]
    public async Task A_canceled_query_throws_and_is_logged_as_canceled()
    {
        Seed();
        await using var context = CreateContext();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => context.Accounts.ToListAsync(new CancellationToken(true)));
        Assert.Contains(_logs, l => l.Contains(nameof(CoreEventId.QueryCanceled), StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_second_query_on_a_context_while_one_runs_fails()
    {
        Seed();
        await using var context = CreateContext();
        using var reading = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();

        var first = Task.Run(() => context.Accounts.Select(a => Block(a.Name, reading, release)).ToList());
        try
        {
            Assert.True(reading.Wait(TimeSpan.FromSeconds(10)));
            Assert.Contains("A second operation was started on this context instance", Assert.Throws<InvalidOperationException>(() => context.Accounts.ToList()).Message);
        }
        finally
        {
            release.Set();
        }

        Assert.Equal(2, (await first).Count);
    }

    private static string? Block(string? name, ManualResetEventSlim reading, ManualResetEventSlim release)
    {
        reading.Set();
        release.Wait(TimeSpan.FromSeconds(10));
        return name;
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
        public DbSet<Contact> Contacts => Set<Contact>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Contact>().Property(c => c.Code).HasConversion(c => c.Value, v => new Code(v));
    }

    /// <summary>A value without ==, stored through a converter.</summary>
    private readonly struct Code(string value)
    {
        public string Value { get; } = value;
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        [NotMapped] public int Unmapped { get; set; }
        public List<Contact> Contacts { get; set; } = [];
    }

    private class Contact
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public string? AccountId { get; set; }
        public Account? Account { get; set; }
        public Code Code { get; set; }
        [NotMapped] public string? Unmapped { get; set; }
    }
}
