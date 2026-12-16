using Microsoft.EntityFrameworkCore;
using Sussman.EntityFrameworkCore.Salesforce.Testing;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>
/// One child of a relationship in a projection (<c>a.Contacts.OrderBy(c =&gt; c.LastName).FirstOrDefault()</c>, also
/// <c>First</c>, <c>Single</c>, <c>Last</c> and <c>ElementAt</c>): a child subquery with a LIMIT, the element chosen on
/// the client, and merged with other reads of the relationship.
/// </summary>
public class SalesforceSingleChildTests
{
    private readonly InMemorySalesforceOrg _org = new();

    public SalesforceSingleChildTests()
    {
        _org.Add("Account", new Dictionary<string, object?> { ["Id"] = "001A", ["Name"] = "Acme" });
        _org.Add("Account", new Dictionary<string, object?> { ["Id"] = "001B", ["Name"] = "Beta" });
        _org.Add("Account", new Dictionary<string, object?> { ["Id"] = "001C", ["Name"] = "Gamma" });
        var doe = _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Doe", ["AccountId"] = "001A", ["Birthdate"] = "1980-01-02" });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Roe", ["AccountId"] = "001A", ["Birthdate"] = "1990-03-04" });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Moe", ["AccountId"] = "001A" });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Solo", ["AccountId"] = "001C", ["Birthdate"] = "1970-05-06" });
        _org.Add("Case", new Dictionary<string, object?> { ["Subject"] = "Late", ["ContactId"] = doe });
        _org.Add("Case", new Dictionary<string, object?> { ["Subject"] = "Broken", ["ContactId"] = doe });
    }

    private CrmContext CreateContext() => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforceInMemory(_org).Options);

    [Fact]
    public async Task The_first_child_is_a_subquery_with_LIMIT_1()
    {
        await using var context = CreateContext();

        var query = context.Accounts.OrderBy(a => a.Name)
            .Select(a => new { a.Name, First = a.Contacts.OrderBy(c => c.LastName).FirstOrDefault() });

        Assert.Equal(
            "SELECT Name, (SELECT Id, AccountId, Birthdate, LastName FROM Contacts ORDER BY LastName ASC LIMIT 1) FROM Account ORDER BY Name ASC",
            query.ToQueryString());
        Assert.Equal([("Acme", "Doe"), ("Beta", null), ("Gamma", "Solo")], (await query.ToListAsync()).Select(r => (r.Name, r.First?.LastName)));
    }

    [Fact]
    public async Task A_member_of_a_missing_child_is_null()
    {
        await using var context = CreateContext();

        var query = context.Accounts.OrderBy(a => a.Name)
            .Select(a => new
            {
                Name = a.Contacts.OrderBy(c => c.LastName).FirstOrDefault()!.LastName,
                Born = a.Contacts.OrderBy(c => c.LastName).FirstOrDefault()!.Birthdate
            });

        Assert.Equal("SELECT (SELECT LastName, Birthdate FROM Contacts ORDER BY LastName ASC LIMIT 1) FROM Account ORDER BY Name ASC", query.ToQueryString());
        Assert.Equal(
            [("Doe", new DateTime(1980, 1, 2)), (null, null), ("Solo", new DateTime(1970, 5, 6))],
            (await query.ToListAsync()).Select(r => (r.Name, r.Born)));
    }

    [Fact]
    public async Task First_of_no_children_is_null_as_relational_providers_return_it()
    {
        await using var context = CreateContext();

        var rows = await context.Accounts.OrderBy(a => a.Name)
            .Select(a => a.Contacts.OrderBy(c => c.LastName).First())
            .ToListAsync();

        Assert.Equal(["Doe", null, "Solo"], rows.Select(c => c?.LastName));
    }

    [Fact]
    public async Task First_of_no_values_of_a_non_nullable_type_throws()
    {
        await using var context = CreateContext();

        // No null to return: as LINQ's First.
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Accounts
            .Select(a => a.Contacts.Select(c => c.LastName!.Length).First())
            .ToListAsync());
        Assert.Contains("no elements", error.Message);

        Assert.Equal(
            [3, 0, 4],
            await context.Accounts.OrderBy(a => a.Name).Select(a => a.Contacts.OrderBy(c => c.LastName).Select(c => c.LastName!.Length).FirstOrDefault()).ToListAsync());
    }

    [Fact]
    public async Task First_with_a_predicate_filters_the_children()
    {
        await using var context = CreateContext();

        var query = context.Accounts.OrderBy(a => a.Name)
            .Select(a => a.Contacts.OrderBy(c => c.LastName).FirstOrDefault(c => c.LastName != "Doe")!.LastName);

        Assert.Equal(
            "SELECT (SELECT LastName FROM Contacts WHERE (LastName != 'Doe') ORDER BY LastName ASC LIMIT 1) FROM Account ORDER BY Name ASC",
            query.ToQueryString());
        Assert.Equal(["Moe", null, "Solo"], await query.ToListAsync());
    }

    [Fact]
    public async Task Single_reads_two_children_to_tell_more_than_one()
    {
        await using var context = CreateContext();

        var query = context.Accounts.OrderBy(a => a.Name)
            .Select(a => a.Contacts.SingleOrDefault(c => c.LastName != "Doe" && c.LastName != "Moe")!.LastName);

        Assert.Equal(
            "SELECT (SELECT LastName FROM Contacts WHERE ((LastName != 'Doe') AND (LastName != 'Moe')) LIMIT 2) FROM Account ORDER BY Name ASC",
            query.ToQueryString());
        Assert.Equal(["Roe", null, "Solo"], await query.ToListAsync());

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Accounts.Select(a => a.Contacts.Single()).ToListAsync());
        Assert.Contains("more than one element", error.Message);
    }

    [Fact]
    public async Task Last_reverses_the_order()
    {
        await using var context = CreateContext();

        var query = context.Accounts.OrderBy(a => a.Name)
            .Select(a => a.Contacts.OrderBy(c => c.LastName).LastOrDefault()!.LastName);

        Assert.Equal("SELECT (SELECT LastName FROM Contacts ORDER BY LastName DESC NULLS LAST LIMIT 1) FROM Account ORDER BY Name ASC", query.ToQueryString());
        Assert.Equal(["Roe", null, "Solo"], await query.ToListAsync());
    }

    [Fact]
    public async Task ElementAt_reads_the_children_up_to_it_without_OFFSET()
    {
        await using var context = CreateContext();
        var position = 2;

        // Salesforce allows OFFSET in a child subquery only when the query returns one record.
        var query = context.Accounts.OrderBy(a => a.Name)
            .Select(a => new
            {
                Second = a.Contacts.OrderBy(c => c.LastName).ElementAt(1).LastName,
                Third = a.Contacts.OrderBy(c => c.LastName).ElementAtOrDefault(position)!.LastName
            });

        Assert.Equal("SELECT (SELECT LastName FROM Contacts ORDER BY LastName ASC LIMIT :position) FROM Account ORDER BY Name ASC", query.ToQueryString());
        Assert.Equal([("Moe", "Roe"), (null, null), (null, null)], (await query.ToListAsync()).Select(r => (r.Second, r.Third)));
    }

    [Fact]
    public async Task Skip_and_Take_of_the_children_are_applied_on_the_client()
    {
        await using var context = CreateContext();

        var query = context.Accounts.OrderBy(a => a.Name)
            .Select(a => new
            {
                Page = a.Contacts.OrderBy(c => c.LastName).Skip(1).Take(1).Select(c => c.LastName).ToList(),
                AfterFirst = a.Contacts.OrderBy(c => c.LastName).Skip(1).FirstOrDefault()!.LastName
            });

        Assert.Equal("SELECT (SELECT LastName FROM Contacts ORDER BY LastName ASC LIMIT 2) FROM Account ORDER BY Name ASC", query.ToQueryString());
        Assert.Equal(
            [("Moe", "Moe"), ("", null), ("", null)],
            (await query.ToListAsync()).Select(r => (string.Join(",", r.Page), r.AfterFirst)));
    }

    [Fact]
    public async Task A_filtered_Include_skips_children_on_the_client()
    {
        await using var context = CreateContext();

        var query = context.Accounts.AsNoTracking().Include(a => a.Contacts.OrderBy(c => c.LastName).Skip(1)).OrderBy(a => a.Name);

        Assert.Equal(
            "SELECT Id, Name, ParentId, (SELECT Id, AccountId, Birthdate, LastName FROM Contacts ORDER BY LastName ASC) FROM Account ORDER BY Name ASC",
            query.ToQueryString());
        Assert.Equal(["Moe,Roe", "", ""], (await query.ToListAsync()).Select(a => string.Join(",", a.Contacts.Select(c => c.LastName))));
    }

    [Fact]
    public async Task A_child_and_the_children_counted_are_one_subquery()
    {
        await using var context = CreateContext();

        var query = context.Accounts.OrderBy(a => a.Name)
            .Select(a => new { First = a.Contacts.OrderBy(c => c.LastName).FirstOrDefault()!.LastName, Count = a.Contacts.Count() });

        // The count reads every child, so the subquery isn't limited; the first one is chosen on the client.
        Assert.Equal("SELECT (SELECT LastName FROM Contacts ORDER BY LastName ASC) FROM Account ORDER BY Name ASC", query.ToQueryString());
        Assert.Equal([("Doe", 3), (null, 0), ("Solo", 1)], (await query.ToListAsync()).Select(r => (r.First, r.Count)));
    }

    [Fact]
    public async Task Reads_of_different_limits_read_the_most_rows()
    {
        await using var context = CreateContext();
        var count = 2;

        var query = context.Accounts.OrderBy(a => a.Name)
            .Select(a => new
            {
                First = a.Contacts.OrderBy(c => c.LastName).FirstOrDefault()!.LastName,
                Page = a.Contacts.OrderBy(c => c.LastName).Take(count).Select(c => c.LastName).ToList()
            });

        Assert.Equal(
            "SELECT (SELECT LastName FROM Contacts ORDER BY LastName ASC LIMIT :count) FROM Account ORDER BY Name ASC",
            query.ToQueryString());
        Assert.Equal(
            [("Doe", "Doe,Moe"), (null, ""), ("Solo", "Solo")],
            (await query.ToListAsync()).Select(r => (r.First, string.Join(",", r.Page))));
    }

    [Fact]
    public async Task Included_children_and_one_of_them_are_one_subquery()
    {
        await using var context = CreateContext();

        var query = context.Accounts.Include(a => a.Contacts).OrderBy(a => a.Name)
            .Select(a => new { Account = a, Single = a.Contacts.SingleOrDefault(c => c.LastName == "Solo") });

        // The filter differs from the Include's (none), and Salesforce follows a relationship once per query.
        Assert.Contains("only once in a query", Assert.Throws<InvalidOperationException>(() => query.ToQueryString()).Message);

        // The Include reads every child, in the order Last reverses.

        var rows = await context.Accounts.Include(a => a.Contacts).OrderBy(a => a.Name)
            .Select(a => new { Account = a, Last = a.Contacts.OrderBy(c => c.LastName).LastOrDefault() })
            .ToListAsync();
        Assert.Equal([3, 0, 1], rows.Select(r => r.Account.Contacts.Count));
        Assert.Equal(["Roe", null, "Solo"], rows.Select(r => r.Last?.LastName));
    }

    [Fact]
    public async Task A_negative_position_is_the_default_or_throws_as_in_LINQ()
    {
        await using var context = CreateContext();
        var position = -2;

        // Sent LIMIT -1, which Salesforce rejects.
        Assert.Equal(
            [null, null, null],
            await context.Accounts.OrderBy(a => a.Name)
                .Select(a => a.Contacts.OrderBy(c => c.LastName).ElementAtOrDefault(position)!.LastName).ToListAsync());
        Assert.Equal(
            [null, null, null],
            await context.Accounts.OrderBy(a => a.Name).Select(a => a.Contacts.OrderBy(c => c.LastName).ElementAtOrDefault(-1)).ToListAsync());

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => context.Accounts
            .Select(a => a.Contacts.OrderBy(c => c.LastName).ElementAt(position)).ToListAsync());
    }

    [Fact]
    public async Task A_negative_Skip_skips_nothing_as_in_LINQ()
    {
        await using var context = CreateContext();
        var skip = -3;

        // Read LIMIT 0 (skip + 3) and returned no children.
        var rows = await context.Accounts.OrderBy(a => a.Name)
            .Select(a => a.Contacts.OrderBy(c => c.LastName).Skip(skip).Take(3).Select(c => c.LastName).ToList())
            .ToListAsync();

        Assert.Equal(["Doe,Moe,Roe", "", "Solo"], rows.Select(names => string.Join(",", names)));
    }

    [Fact]
    public async Task A_window_past_int_MaxValue_reads_at_most_int_MaxValue_rows()
    {
        await using var context = CreateContext();

        // Skip + Take overflowed to a negative LIMIT.
        var query = context.Accounts.OrderBy(a => a.Name)
            .Select(a => a.Contacts.OrderBy(c => c.LastName).Skip(int.MaxValue).Take(5).Select(c => c.LastName).ToList());

        Assert.Contains("ORDER BY LastName ASC LIMIT 2147483647)", query.ToQueryString());
        Assert.All(await query.ToListAsync(), Assert.Empty);
    }

    [Fact]
    public void ElementAt_with_an_Index_fails_translation()
    {
        using var context = CreateContext();
        var index = new Index(1, true);

        // EF Core's navigation expansion (10 and 11) rejects the Index overloads before the provider sees them. Where
        // one reaches it, it no longer converts the Index to an int: ^n is ElementAt(n - 1) in the reversed order, and a
        // variable Index is refused.
        Assert.Contains("could not be translated", Assert.Throws<InvalidOperationException>(() => context.Accounts
            .Select(a => context.Contacts.Where(c => c.AccountId == a.Id).OrderBy(c => c.LastName).ElementAtOrDefault(new Index(1, true)))
            .ToQueryString()).Message);
        Assert.Contains("could not be translated", Assert.Throws<InvalidOperationException>(() => context.Accounts
            .Select(a => context.Contacts.Where(c => c.AccountId == a.Id).OrderBy(c => c.LastName).ElementAt(index))
            .ToQueryString()).Message);
    }

    [Fact]
    public void Last_with_children_taken_in_no_order_is_refused()
    {
        using var context = CreateContext();

        // The unordered Take(2) would take its children in the order Last reverses.
        var error = Assert.Throws<InvalidOperationException>(() => context.Accounts
            .Select(a => new { Last = a.Contacts.OrderBy(c => c.LastName).LastOrDefault(), Two = a.Contacts.Take(2).ToList() })
            .ToQueryString());

        Assert.Contains("reads the last children of an order (Last) and some children in no order", error.Message);
    }

    [Fact]
    public void A_query_of_the_child_object_matched_to_another_field_is_refused()
    {
        using var context = CreateContext();

        // Was read as the account's own contacts (the Contacts subquery).
        var error = Assert.Throws<InvalidOperationException>(() => context.Accounts
            .Select(a => context.Contacts.Where(c => c.AccountId == a.ParentId).FirstOrDefault())
            .ToQueryString());

        Assert.Contains("matches AccountId to Account's ParentId, not to the Id the lookup holds, so it isn't the child relationship Contacts", error.Message);
    }

    [Fact]
    public async Task The_first_and_the_last_child_are_one_subquery_read_from_both_ends()
    {
        await using var context = CreateContext();

        // Refused before: the orders differ (Last reverses it), and Salesforce follows a relationship once per query. Now
        // all the children, in one order, Last's read taking them from the last.
        var query = context.Accounts.OrderBy(a => a.Name)
            .Select(a => new { First = a.Contacts.OrderBy(c => c.LastName).FirstOrDefault(), Last = a.Contacts.OrderBy(c => c.LastName).LastOrDefault() });

        Assert.Equal(
            "SELECT (SELECT Id, AccountId, Birthdate, LastName FROM Contacts ORDER BY LastName ASC) FROM Account ORDER BY Name ASC",
            query.ToQueryString());
        Assert.Equal(
            [("Doe", "Roe"), (null, null), ("Solo", "Solo")],
            (await query.ToListAsync()).Select(r => (r.First?.LastName, r.Last?.LastName)));
    }

    [Fact]
    public void ElementAt_and_Last_need_an_order()
    {
        using var context = CreateContext();

        var elementAt = Assert.Throws<InvalidOperationException>(() => context.Accounts.Select(a => a.Contacts.ElementAt(1)).ToQueryString());
        Assert.Contains("ElementAt of the children (Contacts) needs an order", elementAt.Message);

        var last = Assert.Throws<InvalidOperationException>(() => context.Accounts.Select(a => a.Contacts.LastOrDefault()).ToQueryString());
        Assert.Contains("LastOrDefault of the children (Contacts) needs an order", last.Message);
    }

    [Fact]
    public async Task One_grandchild_of_each_child()
    {
        await using var context = CreateContext();

        var query = context.Accounts.Where(a => a.Name == "Acme")
            .Select(a => a.Contacts.OrderBy(c => c.LastName).Select(c => c.Cases.OrderBy(x => x.Subject).FirstOrDefault()!.Subject).ToList());

        Assert.Equal(
            "SELECT (SELECT (SELECT Subject FROM Cases ORDER BY Subject ASC LIMIT 1) FROM Contacts ORDER BY LastName ASC) FROM Account WHERE (Name = 'Acme')",
            query.ToQueryString());
        Assert.Equal(["Broken", null, null], (await query.SingleAsync()));
    }

    [Fact]
    public async Task Children_cast_to_a_sequence_are_a_subquery()
    {
        await using var context = CreateContext();

        // Failed saying SOQL can't take a record of a query matched to each row.
        var query = context.Accounts.OrderBy(a => a.Name).Select(a => (IEnumerable<string?>)a.Contacts.Select(c => c.LastName));

        Assert.Equal("SELECT (SELECT LastName FROM Contacts) FROM Account ORDER BY Name ASC", query.ToQueryString());
        Assert.Equal(["Doe,Moe,Roe", "", "Solo"], (await query.ToListAsync()).Select(names => string.Join(",", names.Order())));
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
        public string? ParentId { get; set; }
        public List<Contact> Contacts { get; set; } = [];
    }

    private class Contact
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public DateTime? Birthdate { get; set; }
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
