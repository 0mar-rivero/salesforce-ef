using Microsoft.EntityFrameworkCore;
using Sussman.EntityFrameworkCore.Salesforce.Testing;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>
/// Conditions combined the ways C# allows but SOQL doesn't spell directly: conditions compared with each other or with
/// true/false, conditionals (?:), GetType(), entity equality and a field compared with itself.
/// </summary>
public class SalesforceConditionTests
{
    private readonly InMemorySalesforceOrg _org = new();

    private CrmContext CreateContext() => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforceInMemory(_org).Options);

    private void Seed()
    {
        _org.Add("Account", new Dictionary<string, object?> { ["Id"] = "001A", ["Name"] = "Acme", ["IsPartner"] = true });
        _org.Add("Account", new Dictionary<string, object?> { ["Id"] = "001B", ["Name"] = "Beta", ["IsPartner"] = false });
        _org.Add("Contact", new Dictionary<string, object?>
        {
            ["Id"] = "003A", ["LastName"] = "Ann", ["DoNotCall"] = true, ["HasOptedOutOfEmail"] = true, ["Department"] = null, ["NumberOfReports"] = 10,
            ["AccountId"] = "001A"
        });
        _org.Add("Contact", new Dictionary<string, object?>
        {
            ["Id"] = "003B", ["LastName"] = "Bob", ["DoNotCall"] = false, ["HasOptedOutOfEmail"] = true, ["Department"] = "Sales", ["NumberOfReports"] = 20,
            ["AccountId"] = "001B"
        });
        _org.Add("Contact", new Dictionary<string, object?>
        {
            ["Id"] = "003C", ["LastName"] = "Cid", ["DoNotCall"] = false, ["HasOptedOutOfEmail"] = false, ["Department"] = "Support", ["NumberOfReports"] = null
        });
    }

    private static async Task<List<string>> Names(IQueryable<Contact> query) => await query.OrderBy(c => c.LastName).Select(c => c.LastName).ToListAsync();

    [Fact]
    public async Task Conditions_compared_with_true_or_false_are_the_condition_or_its_negation()
    {
        Seed();
        await using var context = CreateContext();

        var isTrue = context.Contacts.Where(c => (bool?)c.LastName.EndsWith("b") == (bool?)true);
        Assert.EndsWith("WHERE LastName LIKE '%b'", isTrue.ToQueryString());
        Assert.Equal(["Bob"], await Names(isTrue));

        var isFalse = context.Contacts.Where(c => (c.NumberOfReports > 5) == false);
        Assert.EndsWith("WHERE ((NumberOfReports <= 5) OR (NumberOfReports = null))", isFalse.ToQueryString());
        // A null NumberOfReports isn't > 5, as in LINQ (Salesforce's NOT (NumberOfReports > 5) would leave it out).
        Assert.Equal(["Cid"], await Names(isFalse));
    }

    [Fact]
    public async Task Conditions_compared_with_each_other_match_when_both_hold_or_neither_does()
    {
        Seed();
        await using var context = CreateContext();

        var same = context.Contacts.Where(c => c.DoNotCall == (c.NumberOfReports > 5));
        Assert.EndsWith("WHERE (((DoNotCall = TRUE) AND (NumberOfReports > 5)) OR ((DoNotCall = FALSE) AND ((NumberOfReports <= 5) OR (NumberOfReports = null))))", same.ToQueryString());
        Assert.Equal(["Ann", "Cid"], await Names(same));

        var different = context.Contacts.Where(c => !c.DoNotCall != (c.NumberOfReports > 5));
        Assert.EndsWith("WHERE (((DoNotCall = FALSE) AND ((NumberOfReports <= 5) OR (NumberOfReports = null))) OR ((DoNotCall = TRUE) AND (NumberOfReports > 5)))", different.ToQueryString());
        Assert.Equal(["Ann", "Cid"], await Names(different));

        // Two checkboxes: SOQL can't compare fields, but can say "both true or both false".
        var checkboxes = context.Contacts.Where(c => c.DoNotCall == c.HasOptedOutOfEmail);
        Assert.EndsWith(
            "WHERE (((DoNotCall = TRUE) AND (HasOptedOutOfEmail = TRUE)) OR ((DoNotCall = FALSE) AND (HasOptedOutOfEmail = FALSE)))",
            checkboxes.ToQueryString());
        Assert.Equal(["Ann", "Cid"], await Names(checkboxes));
        Assert.Equal(["Ann", "Bob", "Cid"], await Names(context.Contacts.Where(c => !(c.NumberOfReports > 50) == !(c.NumberOfReports > 20))));

        // With a variable: true or false only when the query runs.
        foreach (var flag in new[] { true, false })
        {
            Assert.Equal(flag ? ["Ann", "Bob"] : ["Cid"], await Names(context.Contacts.Where(c => (c.NumberOfReports > 5) == flag)));
            Assert.Equal(flag ? ["Bob"] : ["Ann", "Cid"], await Names(context.Contacts.Where(c => c.DoNotCall == (c.NumberOfReports > 5) != flag)));
        }
    }

    [Fact]
    public async Task Conditionals_are_both_branches_under_their_condition()
    {
        Seed();
        await using var context = CreateContext();

        var conditional = context.Contacts.Where(c => c.NumberOfReports >= 5 ? c.DoNotCall : c.HasOptedOutOfEmail);
        Assert.EndsWith(
            "WHERE (((NumberOfReports >= 5) AND (DoNotCall = TRUE)) OR (((NumberOfReports < 5) OR (NumberOfReports = null)) AND (HasOptedOutOfEmail = TRUE)))",
            conditional.ToQueryString());
        Assert.Equal(["Ann"], await Names(conditional));

        // Constant branches fold away; !(...) of the negation is the condition itself.
        Assert.EndsWith("WHERE ((NumberOfReports < 5) OR (NumberOfReports = null))", context.Contacts.Where(c => c.NumberOfReports >= 5 ? false : true).ToQueryString());
        Assert.EndsWith("WHERE (NumberOfReports >= 5)", context.Contacts.Where(c => !(c.NumberOfReports >= 5 ? false : true)).ToQueryString());
        Assert.EndsWith("WHERE (Id = null)", context.Contacts.Where(c => c is Contact ? false : true).ToQueryString());

        // Compared with a value: the comparison in each branch.
        var compared = context.Contacts.Where(c => (c.Department == null ? "Sales" : c.Department) == "Sales");
        Assert.EndsWith("WHERE ((Department = null) OR ((NOT (Department = null)) AND (Department = 'Sales')))", compared.ToQueryString());
        Assert.Equal(["Ann", "Bob"], await Names(compared));
        Assert.Equal(["Bob", "Cid"], await Names(context.Contacts.Where(c => (c.Department != null ? c.Department : c.LastName).StartsWith("S"))));
        Assert.EndsWith("WHERE ((NumberOfReports > 3) AND (NumberOfReports > 10))",
            context.Contacts.Where(c => (c.NumberOfReports > 3 ? c.NumberOfReports : 0) > 10).ToQueryString());

        // A branch SOQL can't filter by fails as it would alone.
        var error = Assert.Throws<InvalidOperationException>(() => context.Contacts.Where(c => (c.Department == null ? c.LastName.Trim() : c.Department) == "x").ToList());
        Assert.Contains("string.Trim()", error.Message);
    }

    [Fact]
    public async Task Conditionals_with_value_branches_and_in_method_arguments_translate()
    {
        Seed();
        await using var context = CreateContext();

        // A branch compared with a variable: true or false when the query runs.
        var (fallback, department) = ("Sales", "Sales");
        var withVariables = context.Contacts.Where(c => (c.Department == null ? fallback : c.Department) == department);
        Assert.Equal(["Ann", "Bob"], await Names(withVariables));
        department = "Support";
        Assert.Equal(["Cid"], await Names(context.Contacts.Where(c => (c.Department == null ? fallback : c.Department) == department)));
        fallback = "Support";
        Assert.Equal(["Ann", "Cid"], await Names(context.Contacts.Where(c => (c.Department == null ? fallback : c.Department) == department)));

        // A method of a constant branch is evaluated: "".Contains("a") is false.
        var constantBranch = context.Contacts.Where(c => (c.Department == null ? "" : c.Department).Contains("a"));
        Assert.EndsWith("WHERE ((NOT (Department = null)) AND Department LIKE '%a%')", constantBranch.ToQueryString());
        Assert.Equal(["Bob"], await Names(constantBranch));

        // A conditional passed to a method: the call in each branch.
        Assert.Equal(["Ann"], await Names(context.Contacts.Where(c => string.IsNullOrEmpty(c.NumberOfReports > 5 ? c.Department : "x"))));
        Assert.Equal(["Ann"], await Names(context.Contacts.Where(c => string.Equals(c.Department == null ? c.LastName : c.Department, "ANN", StringComparison.OrdinalIgnoreCase))));
        Assert.Equal(["Ann"], await Names(context.Contacts.Where(c => string.Compare(c.Department == null ? c.LastName : c.Department, "B") < 0)));
    }

    [Fact]
    public async Task Expansions_keep_subqueries_out_of_OR()
    {
        Seed();
        await using var context = CreateContext();

        string Error(System.Linq.Expressions.Expression<Func<Account, bool>> filter)
            => Assert.Throws<InvalidOperationException>(() => context.Accounts.Where(filter).ToList()).Message;

        // Salesforce rejects a semi-join inside OR, which these would need.
        Assert.Contains("inside OR", Error(a => a.Contacts.Any() ? a.IsPartner : a.Name == "Beta"));
        Assert.Contains("inside OR", Error(a => a.Contacts.Any(c => c.DoNotCall) == a.IsPartner));

        // Folded to AND, it's fine.
        var folded = context.Accounts.Where(a => a.Contacts.Any() ? a.IsPartner : false);
        Assert.EndsWith("WHERE Id IN (SELECT AccountId FROM Contact) AND (IsPartner = TRUE)", folded.ToQueryString());
        Assert.Equal(["Acme"], await folded.Select(a => a.Name).ToListAsync());
    }

    [Fact]
    public async Task GetType_identity_entity_equality_and_EF_Property_checkboxes_translate()
    {
        Seed();
        await using var context = CreateContext();

        // A type without derived types: the comparison is known.
        Assert.EndsWith("FROM Contact", context.Contacts.Where(c => c.GetType() == typeof(Contact)).ToQueryString());
        Assert.EndsWith("WHERE (Id = null)", context.Contacts.Where(c => c.GetType() != typeof(Contact)).ToQueryString());
        Assert.Empty(await context.Contacts.Where(c => typeof(Account) == c.GetType()).ToListAsync());

        // null equals null in LINQ, so a field always equals itself; a binary field still can't be filtered by.
        Assert.Equal(3, await context.Contacts.CountAsync(c => c.Department == c.Department));
        Assert.Equal(0, await context.Contacts.CountAsync(c => c.Department != c.Department));
        Assert.Equal(3, await context.Contacts.CountAsync(c => c.Account!.Name == c.Account.Name));
        Assert.Contains("binary field", Assert.Throws<InvalidOperationException>(() => context.Contacts.Where(c => c.Photo == c.Photo).ToList()).Message);

        // Entities are compared by key.
        var contact = new Contact { Id = "003B", LastName = "Bob" };
        var equal = context.Contacts.Where(c => c.Equals(contact));
        Assert.Matches(@"WHERE \(Id = :\w+\)$", equal.ToQueryString());
        Assert.Equal(["Bob"], await Names(equal));
        Assert.Equal(["Ann", "Cid"], await Names(context.Contacts.Where(c => c != contact)));
        contact = null;
        Assert.Empty(await Names(context.Contacts.Where(c => c.Equals(contact))));

        Assert.EndsWith("WHERE (DoNotCall = TRUE)", context.Contacts.Where(c => EF.Property<bool>(c, nameof(Contact.DoNotCall))).ToQueryString());
        Assert.Equal(["Ann"], await Names(context.Contacts.Where(c => EF.Property<bool>(c, nameof(Contact.DoNotCall)))));
    }

    [Fact]
    public void Comparing_conditions_over_a_parent_checkbox_fails_saying_why()
    {
        using var context = CreateContext();

        var error = Assert.Throws<InvalidOperationException>(() => context.Contacts.Where(c => c.Account!.IsPartner == (c.NumberOfReports > 5)).ToList()).Message;

        Assert.Contains("reads the checkbox 'Account.IsPartner'", error);
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Contact> Contacts => Set<Contact>();
        public DbSet<Account> Accounts => Set<Account>();
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public bool IsPartner { get; set; }
        public List<Contact> Contacts { get; set; } = [];
    }

    private class Contact
    {
        public string Id { get; set; } = null!;
        public string LastName { get; set; } = null!;
        public bool DoNotCall { get; set; }
        public bool HasOptedOutOfEmail { get; set; }
        public string? Department { get; set; }
        public int? NumberOfReports { get; set; }
        public string? AccountId { get; set; }
        public Account? Account { get; set; }
        public byte[]? Photo { get; set; }
    }
}
