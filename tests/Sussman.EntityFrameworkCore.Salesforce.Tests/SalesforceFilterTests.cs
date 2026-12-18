using Microsoft.EntityFrameworkCore;
using Sussman.EntityFrameworkCore.Salesforce.Testing;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>
/// Filters people write that map to SOQL (the current time, LIKE, case-insensitive comparisons, string.Compare, ??),
/// and clear errors for those that don't (arithmetic, string functions, field-to-field comparisons).
/// </summary>
public class SalesforceFilterTests
{
    private readonly InMemorySalesforceOrg _org = new();

    private CrmContext CreateContext() => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforceInMemory(_org).Options);

    private void Seed()
    {
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Acme", ["AnnualRevenue"] = 10, ["NumberOfEmployees"] = 5 });
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Beta_Co", ["Industry"] = "Energy" });
    }

    [Fact]
    public async Task The_current_time_is_a_value_evaluated_when_the_query_runs()
    {
        Seed();
        await using var context = CreateContext();

        var query = context.Accounts.Where(a => a.CreatedDate < DateTime.UtcNow.AddDays(1) && a.CreatedDate > DateTimeOffset.Now.AddYears(-1).UtcDateTime);

        Assert.Matches(@"WHERE \(\(CreatedDate < :\w+\) AND \(CreatedDate > :\w+\)\)$", query.ToQueryString());
        Assert.Equal(2, await query.CountAsync());
        // Local midnight two days ahead: later than now in UTC (the records' CreatedDate) in any time zone, at any hour.
        Assert.Equal(0, await context.Accounts.CountAsync(a => a.CreatedDate > DateTime.Today.AddDays(2)));
    }

    [Fact]
    public async Task Like_case_insensitive_comparisons_Compare_and_coalesce_translate()
    {
        Seed();
        await using var context = CreateContext();

        Assert.EndsWith("WHERE Name LIKE 'Ac%'", context.Accounts.Where(a => EF.Functions.Like(a.Name!, "Ac%")).ToQueryString());
        Assert.Equal(["Beta_Co"], await context.Accounts.Where(a => EF.Functions.Like(a.Name!, @"b%\_co")).Select(a => a.Name).ToListAsync());
        Assert.Equal(1, await context.Accounts.CountAsync(a => EF.Functions.Like(a.Name!, "_cme")));
        // Its \_ and \% escapes are kept, quotes escaped.
        Assert.EndsWith("WHERE Name LIKE 'b%\\_co\\'s'", context.Accounts.Where(a => EF.Functions.Like(a.Name!, @"b%\_co's")).ToQueryString());

        Assert.EndsWith("WHERE Name LIKE '%CM%'", context.Accounts.Where(a => a.Name!.Contains("CM", StringComparison.OrdinalIgnoreCase)).ToQueryString());
        Assert.Equal(1, await context.Accounts.CountAsync(a => a.Name!.StartsWith("ac", StringComparison.CurrentCultureIgnoreCase)));
        Assert.Equal(1, await context.Accounts.CountAsync(a => a.Name!.Equals("ACME", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(1, await context.Accounts.CountAsync(a => string.Equals(a.Name, "acme", StringComparison.InvariantCultureIgnoreCase)));

        // Salesforce sorts a null first, as string.Compare does (checked in an org): Name < 'B' has the records without a name.
        Assert.EndsWith("WHERE (Name < 'B')", context.Accounts.Where(a => string.Compare(a.Name, "B") < 0).ToQueryString());
        Assert.Equal(["Beta_Co"], await context.Accounts.Where(a => a.Name!.CompareTo("B") >= 0).Select(a => a.Name).ToListAsync());

        Assert.EndsWith("WHERE ((Industry = 'None') OR (Industry = null))", context.Accounts.Where(a => (a.Industry ?? "None") == "None").ToQueryString());
        Assert.Equal(["Acme"], await context.Accounts.Where(a => (a.Industry ?? "None") == "None").Select(a => a.Name).ToListAsync());
        Assert.Equal(["Beta_Co"], await context.Accounts.Where(a => (a.Industry ?? "None") != "None").Select(a => a.Name).ToListAsync());
        Assert.Equal(["Beta_Co"], await context.Accounts.Where(a => (a.Industry ?? "None") == "Energy").Select(a => a.Name).ToListAsync());
    }

    [Fact]
    public async Task Coalesce_Compare_and_Like_keep_LINQ_s_meaning()
    {
        Seed();
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = null, ["Industry"] = "Media" });
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = @"C:\files", ["Industry"] = "Media" });
        await using var context = CreateContext();

        // Industry null reads as "None", which differs from "Energy": != keeps it (SOQL's != includes nulls).
        Assert.EndsWith("WHERE (Industry != 'Energy')", context.Accounts.Where(a => (a.Industry ?? "None") != "Energy").ToQueryString());
        Assert.Equal(["Acme"], await context.Accounts.Where(a => (a.Industry ?? "None") != "Energy" && (a.Industry ?? "None") != "Media").Select(a => a.Name).ToListAsync());
        Assert.Equal(0, await context.Accounts.CountAsync(a => (a.Industry ?? "None") == null));
        Assert.Equal(4, await context.Accounts.CountAsync(a => (a.Industry ?? "None") != null));
        Assert.Equal(["Acme"], await context.Accounts.Where(a => "None" == (a.Industry ?? "None")).Select(a => a.Name).ToListAsync());

        // A null Name compares less than "B", as in LINQ; the constant may be on either side.
        Assert.Equal(["Acme", null], (await context.Accounts.Where(a => string.Compare(a.Name, "B") < 0).Select(a => a.Name).ToListAsync()).OrderBy(n => n is null).ThenBy(n => n));
        Assert.Equal(["Beta_Co", @"C:\files"], await context.Accounts.Where(a => 0 < string.Compare(a.Name, "B")).OrderBy(a => a.Name).Select(a => a.Name).ToListAsync());

        // \\ is a backslash, then % a wildcard; a lone backslash is a backslash; \% is a percent sign.
        Assert.EndsWith(@"WHERE Name LIKE 'C:\\%'", context.Accounts.Where(a => EF.Functions.Like(a.Name!, @"C:\\%")).ToQueryString());
        Assert.Equal([@"C:\files"], await context.Accounts.Where(a => EF.Functions.Like(a.Name!, @"C:\\%")).Select(a => a.Name).ToListAsync());
        Assert.Empty(await context.Accounts.Where(a => EF.Functions.Like(a.Name!, @"C:\%")).ToListAsync());
        Assert.Equal([@"C:\files"], await context.Accounts.Where(a => EF.Functions.Like(a.Name!, @"C:\f%")).Select(a => a.Name).ToListAsync());
    }

    [Fact]
    public void What_SOQL_can_t_filter_by_fails_saying_why()
    {
        using var context = CreateContext();

        string Error(System.Linq.Expressions.Expression<Func<Account, bool>> filter)
            => Assert.Throws<InvalidOperationException>(() => context.Accounts.Where(filter).ToList()).Message;

        Assert.Contains("not with another field (AnnualRevenue > NumberOfEmployees)", Error(a => a.AnnualRevenue > a.NumberOfEmployees));
        Assert.Contains("can't compute with fields (arithmetic)", Error(a => a.AnnualRevenue * 2 > 10));
        Assert.Contains("no string length", Error(a => a.Name!.Length > 3));
        Assert.Contains("string.Trim()", Error(a => a.Name!.Trim() == "Acme"));
        Assert.Contains("string.Substring()", Error(a => a.Name!.Substring(0, 2) == "Ac"));
        Assert.Contains("no math functions", Error(a => Math.Abs(a.AnnualRevenue!.Value) > 1));
        Assert.Contains("case-sensitive string.Contains()", Error(a => a.Name!.Contains("cm", StringComparison.Ordinal)));
        Assert.Contains("can't be translated in a range", Error(a => string.Compare(a.Name!.ToLower(), "b") < 0));
        Assert.Contains("can't compute with fields", Error(a => 10 < a.AnnualRevenue * 2));
        var comparison = StringComparison.OrdinalIgnoreCase;
        Assert.Contains("must be written in the query", Error(a => a.Name!.StartsWith("ac", comparison)));
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? Industry { get; set; }
        public decimal? AnnualRevenue { get; set; }
        public int? NumberOfEmployees { get; set; }
        public DateTime CreatedDate { get; set; }
    }
}
