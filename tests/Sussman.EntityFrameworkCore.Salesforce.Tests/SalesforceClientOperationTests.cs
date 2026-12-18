using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sussman.EntityFrameworkCore.Salesforce.Query.Expressions;
using Sussman.EntityFrameworkCore.Salesforce.Query.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Testing;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>
/// What SOQL can't compute and the provider does from the rows: counts of a page (after Skip/Take), a final GroupBy,
/// and a top-level DefaultIfEmpty.
/// </summary>
public class SalesforceClientOperationTests
{
    private readonly InMemorySalesforceOrg _org = new();
    private readonly List<string> _log = [];

    private CrmContext CreateContext(bool tracking = true)
    {
        var builder = new DbContextOptionsBuilder<CrmContext>().UseSalesforceInMemory(_org).LogTo(_log.Add, LogLevel.Information);
        if (!tracking)
        {
            builder.UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking);
        }

        return new CrmContext(builder.Options);
    }

    private IReadOnlyList<string> Queries() => _log.Where(l => l.Contains("SELECT", StringComparison.Ordinal)).Select(Soql).ToList();

    // The SOQL logged, with its parameters (Take's and Skip's counts) as '?'.
    private static string Soql(string line)
        => System.Text.RegularExpressions.Regex.Replace(
            line[line.IndexOf("SELECT", StringComparison.Ordinal)..].ReplaceLineEndings("\n").Split('\n')[0].Trim(), @":\w+", "?");

    private void Seed()
    {
        var acme = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Acme", ["Industry"] = "Tech" });
        var beta = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Beta", ["Industry"] = "Tech" });
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Gamma", ["Industry"] = "Retail" });
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Delta", ["Industry"] = null });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Doe", ["AccountId"] = acme });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Roe", ["AccountId"] = acme });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Zed", ["AccountId"] = beta });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = null });
    }

    [Fact]
    public async Task Count_of_a_page_counts_its_rows_on_the_client()
    {
        Seed();
        await using var context = CreateContext();

        Assert.Equal(2, await context.Accounts.OrderBy(a => a.Name).Take(2).CountAsync());
        Assert.Equal("SELECT Id FROM Account ORDER BY Name ASC LIMIT ?", Queries()[^1]);
        Assert.Equal(1, context.Accounts.OrderBy(a => a.Name).Skip(3).Take(5).Count());
        Assert.Equal("SELECT Id FROM Account ORDER BY Name ASC LIMIT ? OFFSET ?", Queries()[^1]);
        Assert.Equal(0L, await context.Accounts.OrderBy(a => a.Name).Skip(10).LongCountAsync());
        Assert.Equal(4, context.Accounts.Take(10).Count());

        // An ordering after the page doesn't change the count; Distinct of entities neither.
        Assert.Equal(3, context.Accounts.Take(3).OrderBy(a => a.Name).Count());
        Assert.Equal("SELECT Id FROM Account LIMIT ?", Queries()[^1]);
        Assert.Equal(3, await context.Accounts.Take(3).Distinct().CountAsync());
        Assert.Equal(2, context.Accounts.Distinct().Take(2).Count());

        // A parent of each row repeats: SOQL can't make it distinct, paged or not.
        Assert.Contains("Distinct of a parent of each row",
            Assert.Throws<InvalidOperationException>(() => context.Contacts.Select(c => c.Account).Take(5).Distinct().ToList()).Message);
        Assert.Throws<InvalidOperationException>(() => context.Contacts.Select(c => c.Account).Take(5).Distinct().Count());
        Assert.Throws<InvalidOperationException>(() => context.Contacts.Select(c => c.Account).Distinct().ToList());

        // A projection selects only the Id.
        Assert.Equal(2, context.Accounts.Select(a => new { a.Name, Contacts = a.Contacts.Count }).Take(2).Count());
        Assert.Equal("SELECT Id FROM Account LIMIT ?", Queries()[^1]);

        // A page of distinct values (GROUP BY) is counted by its rows.
        Assert.Equal(2, context.Accounts.Select(a => a.Industry).Distinct().Take(2).Count());
        Assert.Equal("SELECT Industry g0 FROM Account GROUP BY Industry LIMIT ?", Queries()[^1]);
    }

    [Fact]
    public async Task Any_of_a_page_reads_one_row()
    {
        Seed();
        await using var context = CreateContext();

        // LIMIT 1, or LIMIT 0 for Take(0) (a variable's value, clamped when the query runs).
        Assert.True(await context.Accounts.OrderBy(a => a.Name).Skip(3).AnyAsync());
        Assert.Equal("SELECT Id FROM Account ORDER BY Name ASC LIMIT 1 OFFSET ?", Queries()[^1]);
        Assert.False(context.Accounts.OrderBy(a => a.Name).Skip(4).Take(2).Any());
        Assert.Equal("SELECT Id FROM Account ORDER BY Name ASC LIMIT ? OFFSET ?", Queries()[^1]);
        var none = 0;
        Assert.False(context.Accounts.Take(none).Any());
        Assert.True(context.Accounts.Take(5).Any());
    }

    [Fact]
    public async Task A_condition_over_a_page_is_counted_for_the_page_s_Ids()
    {
        Seed();
        await using var context = CreateContext();
        var page = context.Accounts.OrderBy(a => a.Name).Take(2);

        // Acme and Beta.
        Assert.True(await page.AnyAsync(a => a.Name == "Beta"));
        var queries = Queries();
        Assert.Equal("SELECT Id FROM Account ORDER BY Name ASC LIMIT ?", queries[^2]);
        Assert.Equal("SELECT COUNT() FROM Account WHERE ((Name = 'Beta') AND Id IN ('001000000000001AAA', '001000000000002AAA'))", queries[^1]);
        Assert.False(page.Any(a => a.Name == "Gamma"));
        Assert.Equal(1, await page.CountAsync(a => a.Name!.StartsWith("B")));
        Assert.Equal(2L, page.LongCount(a => a.Industry == "Tech"));

        // All: none of the page's rows fails the condition, with C#'s null semantics (as in filters).
        Assert.True(await page.AllAsync(a => a.Industry == "Tech"));
        Assert.Equal("SELECT COUNT() FROM Account WHERE ((NOT (Industry = 'Tech')) AND Id IN ('001000000000001AAA', '001000000000002AAA'))", Queries()[^1]);
        Assert.False(context.Accounts.OrderBy(a => a.Name).Skip(1).Take(2).All(a => a.Industry == "Tech"));
        Assert.False(context.Accounts.OrderBy(a => a.Name).Skip(1).Take(3).All(a => a.Industry != null));

        // An empty page: no second query.
        var before = Queries().Count;
        Assert.True(context.Accounts.OrderBy(a => a.Name).Skip(10).All(a => a.Name == "x"));
        Assert.False(context.Accounts.OrderBy(a => a.Name).Skip(10).Any(a => a.Name != "x"));
        Assert.Equal(before + 2, Queries().Count);

        // Contains of a value of the page.
        Assert.True(context.Accounts.OrderBy(a => a.Name).Take(2).Select(a => a.Name).Contains("Acme"));
        Assert.False(context.Accounts.OrderBy(a => a.Name).Skip(1).Select(a => a.Name).Contains("Acme"));

        // A page of distinct values has no Ids: a condition on text isn't evaluated on the client.
        Assert.Contains("Not text",
            Assert.Throws<InvalidOperationException>(() => context.Accounts.Select(a => a.Industry).Distinct().Take(2).Any(i => i == "Tech")).Message);
    }

    [Fact]
    public void The_query_text_of_a_condition_over_a_page_has_both_queries()
    {
        using var context = CreateContext();
        var account = context.Model.FindEntityType(typeof(Account))!;
        var id = SoqlExpression.CreateField(account.FindProperty(nameof(Account.Id))!);
        var name = SoqlExpression.CreateField(account.FindProperty(nameof(Account.Name))!);
        var page = new SoqlExpression(account).WithLimit(Expression.Constant(2));
        var count = new SoqlExpression(account).WithPredicate(new SoqlBinary("=", name, new SoqlValue(Expression.Constant("Beta"), null))).AsCount();
        var rows = new SalesforceQueryingEnumerable<string>(null!, page.WithProjection([id], []), (_, _) => "", false, false);
        var any = new SalesforcePageCountEnumerable<string, bool>(
            null!, rows, new SoqlClientOperation(SoqlClientOperationKind.Any) { CountQuery = count, IdField = id }, false);

        Assert.Equal(
            "SELECT Id FROM Account LIMIT 2" + Environment.NewLine + "SELECT COUNT() FROM Account WHERE ((Name = 'Beta') AND Id IN (:pageIds))",
            any.ToQueryString());
    }

    [Fact]
    public async Task A_final_GroupBy_groups_the_rows_on_the_client()
    {
        Seed();
        await using var context = CreateContext();

        var byIndustry = await context.Accounts.GroupBy(a => a.Industry).ToListAsync();
        Assert.Equal("SELECT Id, Industry, Name FROM Account", Queries()[^1]);
        Assert.Equal(["Retail", "Tech", null], byIndustry.Select(g => g.Key).OrderBy(k => k == null).ThenBy(k => k));
        Assert.Equal(["Acme", "Beta"], byIndustry.Single(g => g.Key == "Tech").Select(a => a.Name).OrderBy(n => n));
        Assert.Equal(["Delta"], byIndustry.Single(g => g.Key == null).Select(a => a.Name));

        // In the order of the rows, within and between groups, as in LINQ.
        var ordered = context.Accounts.OrderBy(a => a.Name).GroupBy(a => a.Industry, a => a.Name).ToList();
        Assert.Equal("SELECT Industry, Name FROM Account ORDER BY Name ASC", Queries()[^1]);
        Assert.Equal(["Tech", null, "Retail"], ordered.Select(g => g.Key));
        Assert.Equal(["Acme", "Beta"], ordered[0]);

        // An anonymous key, and a class without equality: grouped by their values.
        var anonymous = context.Accounts.Where(a => a.Industry != null).GroupBy(a => new { a.Industry, Two = 2 }).ToList();
        Assert.Equal([2, 1], anonymous.OrderBy(g => g.Key.Industry).Select(g => g.Count()).Reverse());
        var nominal = context.Accounts.GroupBy(a => new IndustryKey { Industry = a.Industry }).ToList();
        Assert.Equal(3, nominal.Count);
        Assert.Equal(2, nominal.Single(g => g.Key.Industry == "Tech").Count());

        // By a parent: by its Id, the contacts without one together.
        foreach (var tracking in new[] { true, false })
        {
            await using var other = CreateContext(tracking);
            var byAccount = other.Contacts.GroupBy(c => c.Account).ToList();
            Assert.Equal(3, byAccount.Count);
            Assert.Equal(["Doe", "Roe"], byAccount.Single(g => g.Key?.Name == "Acme").Select(c => c.LastName).OrderBy(n => n));
            Assert.Equal([null], byAccount.Single(g => g.Key == null).Select(c => c.LastName));
        }

        // With TagWith and a projection of the children.
        var tagged = context.Accounts.TagWith("groups").Where(a => a.Industry == "Tech")
            .Select(a => new { a.Industry, a.Name, Contacts = a.Contacts.Select(c => c.LastName).ToList() })
            .GroupBy(a => a.Industry).ToList();
        Assert.Equal(3, tagged.Single().SelectMany(a => a.Contacts).Count());

        // Text ignoring case, as Salesforce's GROUP BY groups it (checked in an org).
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Epsilon", ["Industry"] = "TECH" });
        var cased = context.Accounts.OrderBy(a => a.Name).GroupBy(a => a.Industry, a => a.Name).ToList();
        Assert.Equal(["Acme", "Beta", "Epsilon"], cased.Single(g => g.Key == "Tech"));
        Assert.Equal(3, cased.Count);
        Assert.Equal(3, context.Accounts.GroupBy(a => a.Industry).Select(g => new { g.Key, Count = g.Count() }).ToList().Single(g => g.Key == "Tech" || g.Key == "TECH").Count);

        // ASCII letters only (checked in an org: 'Åb' and 'åb', 'Straße' and 'STRASSE' are two groups each), though = matches
        // them with full case mapping: a filter of the groups by the key does.
        foreach (var industry in new[] { "Énergie", "éNERGIE", "Straße", "STRASSE" })
        {
            _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Zeta " + industry, ["Industry"] = industry });
        }

        var accented = context.Accounts.GroupBy(a => a.Industry, a => a.Name).ToList();
        Assert.Equal(7, accented.Count);
        Assert.Equal(["Straße", "STRASSE"], context.Accounts.GroupBy(a => a.Industry).Where(g => g.Key == "strasse").AsEnumerable().Select(g => g.Key));
        Assert.Equal(["Straße", "STRASSE"], context.Accounts.GroupBy(a => a.Industry).Take(10).Where(g => g.Key!.StartsWith("STRASS")).AsEnumerable().Select(g => g.Key));
        // Also written with a comparison ignoring case, as SOQL translates it; a case-sensitive one is .NET's.
        Assert.Equal(["Straße", "STRASSE"], context.Accounts.GroupBy(a => a.Industry).Take(10)
            .Where(g => g.Key!.Equals("strasse", StringComparison.OrdinalIgnoreCase)).AsEnumerable().Select(g => g.Key));
        Assert.Equal(["Straße", "STRASSE"], context.Accounts.GroupBy(a => a.Industry).Take(10)
            .Where(g => string.Equals(g.Key, "strasse", StringComparison.InvariantCultureIgnoreCase)).AsEnumerable().Select(g => g.Key));
        Assert.Equal(["Straße", "STRASSE"], context.Accounts.GroupBy(a => a.Industry).Take(10)
            .Where(g => g.Key!.StartsWith("strass", StringComparison.CurrentCultureIgnoreCase)).AsEnumerable().Select(g => g.Key));
        Assert.Equal(["STRASSE"], context.Accounts.GroupBy(a => a.Industry).Take(10)
            .Where(g => g.Key != null && g.Key.StartsWith("STRASS", StringComparison.Ordinal)).AsEnumerable().Select(g => g.Key));

        // A Select of the groups of a parent (which SOQL can't group by) still fails.
        Assert.Throws<InvalidOperationException>(() => context.Contacts.GroupBy(c => c.Account).Select(g => g.Count()).ToList());
    }

    [Fact]
    public async Task DefaultIfEmpty_yields_the_default_when_there_are_no_rows()
    {
        Seed();
        await using var context = CreateContext();

        Assert.Equal([null], await context.Accounts.Where(a => a.Name == "None").DefaultIfEmpty().ToListAsync());
        Assert.Equal("SELECT Id, Industry, Name FROM Account WHERE (Name = 'None')", Queries()[^1]);
        Assert.Equal(["Acme", "Beta"], context.Accounts.Where(a => a.Industry == "Tech").DefaultIfEmpty().AsEnumerable().Select(a => a!.Name).OrderBy(n => n));
        Assert.Equal([0], context.Contacts.Where(c => c.LastName == "None").Select(c => c.LastName!.Length).DefaultIfEmpty().ToList());
        Assert.Equal([null], context.Accounts.Where(a => a.Name == "None").Select(a => "Foo").DefaultIfEmpty().ToList());

        // A value that doesn't depend on the row is the default row's too.
        Assert.Equal(["Foo"], await context.Accounts.Where(a => a.Name == "None").DefaultIfEmpty().Select(a => "Foo").ToListAsync());
        Assert.Equal("SELECT Id FROM Account WHERE (Name = 'None')", Queries()[^1]);
        Assert.Equal(["Foo", "Foo"], context.Accounts.Where(a => a.Industry == "Tech").DefaultIfEmpty().Select(a => "Foo").ToList());

        Assert.Throws<InvalidOperationException>(() => context.Accounts.DefaultIfEmpty(new Account()).ToList());
    }

    [Fact]
    public async Task A_Where_after_DefaultIfEmpty_filters_the_rows_in_SOQL_and_the_default_row_as_a_row_of_nulls()
    {
        Seed();
        await using var context = CreateContext();

        // Rows: filtered in SOQL; none match, but there are rows before the condition: no default row (as in LINQ).
        Assert.Equal(["Acme", "Beta"], (await context.Accounts.DefaultIfEmpty().Where(a => a!.Industry == "Tech").ToListAsync()).Select(a => a!.Name).Order());
        Assert.Equal("SELECT Id, Industry, Name FROM Account WHERE (Industry = 'Tech')", Queries()[^1]);
        Assert.Empty(context.Accounts.Where(a => a.Industry == "Tech").DefaultIfEmpty().Where(a => a!.Name == null).ToList());
        Assert.Equal("SELECT Id FROM Account WHERE (Industry = 'Tech') LIMIT 1", Queries()[^1]);
        Assert.Empty(await context.Accounts.Where(a => a.Industry == "Tech").DefaultIfEmpty().Where(a => a!.Name == null).ToListAsync());

        // No rows: the default row, when the condition holds for a row of nulls (as relational providers filter their row of nulls).
        Assert.Equal([null], context.Accounts.Where(a => a.Name == "None").DefaultIfEmpty().Where(a => a!.Industry == null).ToList());
        Assert.Equal([null], await context.Accounts.Where(a => a.Name == "None").DefaultIfEmpty().Where(a => a!.Industry != "Tech").ToListAsync());
        Assert.Equal(
            ["SELECT Id, Industry, Name FROM Account WHERE ((Name = 'None') AND (Industry != 'Tech'))", "SELECT Id FROM Account WHERE (Name = 'None') LIMIT 1"],
            Queries().TakeLast(2));
        Assert.Empty(context.Accounts.Where(a => a.Name == "None").DefaultIfEmpty().Where(a => a!.Industry != null).ToList());
        Assert.Empty(context.Accounts.Where(a => a.Name == "None").DefaultIfEmpty().Where(a => a!.Name.StartsWith("A")).ToList());
        Assert.Equal([null], context.Accounts.Where(a => a.Name == "None").DefaultIfEmpty().Where(a => !a!.Name.StartsWith("A")).ToList());
        // A range of a null number doesn't hold, and its negation does, as in LINQ (sent as (Amount <= 5) OR (Amount = null));
        // with a variable, decided when the query runs.
        Assert.Empty(context.Opportunities.Where(o => o.Name == "None").DefaultIfEmpty().Where(o => o!.Amount > 5).ToList());
        Assert.Equal([null], context.Opportunities.Where(o => o.Name == "None").DefaultIfEmpty().Where(o => !(o!.Amount > 5)).ToList());
        string? industry = null;
        Assert.Equal([null], context.Accounts.Where(a => a.Name == "None").DefaultIfEmpty().Where(a => a!.Industry == industry).ToList());
        industry = "Tech";
        Assert.Empty(context.Accounts.Where(a => a.Name == "None").DefaultIfEmpty().Where(a => a!.Industry == industry).ToList());
        // Several Wheres combine; a navigation (a join of the default row) is refused.
        Assert.Equal([null], context.Contacts.Where(c => c.LastName == "None").DefaultIfEmpty().Where(c => c!.AccountId == null).Where(c => c!.LastName == null).ToList());
        Assert.Throws<InvalidOperationException>(() => context.Contacts.DefaultIfEmpty().Where(c => c!.Account!.Name == null).ToList());

        // A condition that doesn't depend on the row holds for the default row; one of the row that folds to a constant (a type
        // check, false for the null default row) is refused.
        Assert.Equal([null], context.Accounts.Where(a => a.Name == "None").DefaultIfEmpty().Where(a => true).ToList());
        var flag = false;
        Assert.Empty(context.Accounts.Where(a => a.Name == "None").DefaultIfEmpty().Where(a => flag).ToList());
        Assert.Contains("always true or always false", Assert.Throws<InvalidOperationException>(
            () => context.Contacts.Where(c => c.LastName == "None").DefaultIfEmpty().Where(c => c is Contact).ToList()).Message);
        Assert.Throws<InvalidOperationException>(
            () => context.Contacts.Where(c => c.LastName == "None").DefaultIfEmpty().Where(c => c!.GetType() == typeof(Contact)).ToList());

        // A Select can follow it.
        Assert.Equal([null], context.Accounts.Where(a => a.Name == "None").DefaultIfEmpty().Where(a => a!.Industry == null).Select(a => a!.Name).ToList());
        Assert.Equal(["Delta"], context.Accounts.DefaultIfEmpty().Where(a => a!.Industry == null).Select(a => a!.Name).ToList());

        // Text ranges: a null text sorts first in Salesforce (checked in an org), whatever the collation, so < and <= hold
        // for the default row, > and >= don't, and compared with null <= and >= do (as the provider sends them).
        Assert.Empty(context.Accounts.Where(a => a.Name == "None").DefaultIfEmpty().Where(a => string.Compare(a!.Name, "M") > 0).ToList());
        Assert.Empty(context.Accounts.Where(a => a.Name == "None").DefaultIfEmpty().Where(a => a!.Name.CompareTo("M") >= 0).ToList());
        Assert.Equal([null], context.Accounts.Where(a => a.Name == "None").DefaultIfEmpty().Where(a => string.Compare(a!.Name, "M") < 0).ToList());
        Assert.Equal([null], context.Accounts.Where(a => a.Name == "None").DefaultIfEmpty().Where(a => !(string.Compare(a!.Name, "M") > 0)).ToList());
        string? none = null;
        Assert.Equal([null], context.Accounts.Where(a => a.Name == "None").DefaultIfEmpty().Where(a => string.Compare(a!.Name, none) >= 0).ToList());
        Assert.Empty(context.Accounts.Where(a => a.Name == "None").DefaultIfEmpty().Where(a => string.Compare(a!.Name, none) > 0).ToList());
        // With rows, filtered in SOQL.
        Assert.Equal(["Acme", "Beta"], context.Accounts.DefaultIfEmpty().Where(a => string.Compare(a!.Name, "C") < 0).Select(a => a!.Name).AsEnumerable().Order());
        // After a Select or a page: refused.
        Assert.Throws<InvalidOperationException>(() => context.Accounts.Select(a => a.Name).DefaultIfEmpty().Where(n => n != null).ToList());
        Assert.Throws<InvalidOperationException>(() => context.Accounts.Take(2).DefaultIfEmpty().Where(a => a!.Name != null).ToList());
    }

    [Fact]
    public async Task Groups_ordered_by_a_sum_are_ordered_on_the_client_as_LINQ_orders_them_unless_paged()
    {
        await using (var seed = CreateContext())
        {
            seed.Opportunities.AddRange(
                new Opportunity { Name = "neg", Amount = -5 },
                new Opportunity { Name = "nulls" },
                new Opportunity { Name = "nulls" },
                new Opportunity { Name = "zero", Amount = 2 },
                new Opportunity { Name = "zero", Amount = -2 },
                new Opportunity { Name = "pos", Amount = 3 },
                new Opportunity { Name = "a-nulls" },
                new Opportunity { Name = "z-zero", Amount = 0 });
            await seed.SaveChangesAsync();
        }

        await using var context = CreateContext();
        var rows = await context.Opportunities.AsNoTracking().ToListAsync();
        var groups = rows.GroupBy(o => o.Name);

        // The groups whose amounts are all null (a null SUM in Salesforce) are 0, between the negative and positive sums, and
        // ordered by a following ThenBy among the sums of 0.
        Assert.Equal(
            groups.OrderBy(g => g.Sum(o => o.Amount)).ThenBy(g => g.Key).Select(g => g.Key),
            await context.Opportunities.GroupBy(o => o.Name).OrderBy(g => g.Sum(o => o.Amount)).ThenBy(g => g.Key).Select(g => g.Key).ToListAsync());
        Assert.Equal("SELECT Name g0, SUM(Amount) a1 FROM Opportunity GROUP BY Name ORDER BY Name ASC", Queries()[^1]);
        Assert.Equal(
            groups.OrderByDescending(g => g.Sum(o => o.Amount)).ThenByDescending(g => g.Key).Select(g => new { g.Key, Sum = g.Sum(o => o.Amount) }),
            context.Opportunities.GroupBy(o => o.Name).Select(g => new { g.Key, Sum = g.Sum(o => o.Amount) })
                .OrderByDescending(g => g.Sum).ThenByDescending(g => g.Key).ToList());
        Assert.Equal("SELECT Name g0, SUM(Amount) a1 FROM Opportunity GROUP BY Name ORDER BY Name DESC NULLS LAST", Queries()[^1]);
        // Two sums.
        Assert.Equal(
            groups.OrderBy(g => g.Sum(o => o.Amount)).ThenByDescending(g => g.Sum(o => o.Probability)).ThenBy(g => g.Key).Select(g => g.Key),
            context.Opportunities.GroupBy(o => o.Name).OrderBy(g => g.Sum(o => o.Amount)).ThenByDescending(g => g.Sum(o => o.Probability)).ThenBy(g => g.Key)
                .Select(g => g.Key).ToList());

        // Paged, or after another ordering: SOQL's ordering, as written (a page of groups is taken by Salesforce), so the
        // groups of nulls are first.
        Assert.Equal(["a-nulls", "nulls"],
            context.Opportunities.GroupBy(o => o.Name).OrderBy(g => g.Sum(o => o.Amount)).ThenBy(g => g.Key).Select(g => g.Key).Take(2).ToList());
        Assert.EndsWith("GROUP BY Name ORDER BY SUM(Amount) ASC, Name ASC LIMIT ?", Queries()[^1]);
        context.Opportunities.GroupBy(o => o.Name).OrderBy(g => g.Key).ThenBy(g => g.Sum(o => o.Amount)).Select(g => g.Key).ToList();
        Assert.EndsWith("GROUP BY Name ORDER BY Name ASC, SUM(Amount) ASC", Queries()[^1]);
    }

    [Fact]
    public async Task Groups_ordered_by_a_sum_on_the_client_then_by_text_order_the_text_as_Salesforce_does()
    {
        await using (var seed = CreateContext())
        {
            seed.Opportunities.AddRange(
                new Opportunity { Name = "éa", Amount = 1 },
                new Opportunity { Name = "fa", Amount = 1 },
                new Opportunity { Name = "_x", Amount = 1 },
                new Opportunity { Name = "9", Amount = 1 });
            await seed.SaveChangesAsync();
        }

        await using var context = CreateContext();

        // Equal sums, then the keys as Salesforce orders text (accented letters after the ASCII ones), not by the culture.
        Assert.Equal(["_x", "9", "fa", "éa"],
            await context.Opportunities.GroupBy(o => o.Name).OrderBy(g => g.Sum(o => o.Amount)).ThenBy(g => g.Key).Select(g => g.Key).ToListAsync());
        Assert.Equal(["éa", "fa", "9", "_x"],
            await context.Opportunities.GroupBy(o => o.Name).OrderBy(g => g.Sum(o => o.Amount)).ThenByDescending(g => g.Key).Select(g => g.Key).ToListAsync());
    }

    [Fact]
    public async Task An_aggregate_after_DefaultIfEmpty_that_SOQL_can_t_compute_is_computed_on_the_client()
    {
        Seed();
        await using (var seed = CreateContext())
        {
            seed.Opportunities.AddRange(
                new Opportunity { Name = "A", Probability = 10, Amount = 1.5m },
                new Opportunity { Name = "B", Probability = 50, Amount = -2.5m },
                new Opportunity { Name = "C", Probability = 20 });
            await seed.SaveChangesAsync();
        }

        await using var context = CreateContext();

        // Of a computed value: the values read, or the default row's.
        Assert.Equal(1.5m, context.Opportunities.Select(o => o.Amount ?? 0).DefaultIfEmpty().Max());
        Assert.Equal("SELECT Amount FROM Opportunity", Queries()[^1]);
        Assert.Equal(0m, await context.Opportunities.Where(o => o.Name == "None").Select(o => o.Amount ?? 0).DefaultIfEmpty().MinAsync());
        Assert.Equal(-1m, context.Opportunities.DefaultIfEmpty().Sum(o => o!.Amount ?? 0));
        Assert.Equal(0m, context.Opportunities.Where(o => o.Name == "None").DefaultIfEmpty().Max(o => o!.Amount ?? 0));
        Assert.Equal(5, context.Opportunities.DefaultIfEmpty().Select(o => 5).Max());

        // After Skip/Take: the page's values.
        Assert.Equal(1.5m, context.Opportunities.OrderBy(o => o.Name).Take(2).DefaultIfEmpty().Max(o => o!.Amount));
        Assert.Equal("SELECT Amount FROM Opportunity ORDER BY Name ASC LIMIT ?", Queries()[^1]);
        Assert.Equal(-2.5m, context.Opportunities.OrderBy(o => o.Name).Take(2).Select(o => o.Amount).DefaultIfEmpty().Min());
        Assert.Null(context.Opportunities.OrderBy(o => o.Name).Skip(5).Select(o => o.Amount).DefaultIfEmpty().Max());
        Assert.Equal(0, context.Opportunities.OrderBy(o => o.Name).Skip(5).Select(o => (int)o.Probability!).DefaultIfEmpty().Max());

        // Of distinct values.
        Assert.Equal(80, context.Opportunities.Select(o => (int)o.Probability!).Distinct().DefaultIfEmpty().Sum());

        // After a Where: the rows matching it, or the default row's value.
        Assert.Equal(1.5m, context.Opportunities.DefaultIfEmpty().Where(o => o!.Amount > 0).Max(o => o!.Amount));
        Assert.Equal(0, context.Opportunities.Where(o => o.Name == "None").DefaultIfEmpty().Where(o => o!.Amount == null).Max(o => o!.Probability ?? 0));
        // None match, but there are rows: LINQ's Max of no values (null for a nullable type, a failure otherwise).
        Assert.Null(context.Opportunities.DefaultIfEmpty().Where(o => o!.Amount > 100).Max(o => o!.Amount));
        Assert.Throws<InvalidOperationException>(() => context.Opportunities.DefaultIfEmpty().Where(o => o!.Amount > 100).Max(o => (int)o!.Probability!));
    }

    [Fact]
    public async Task A_projection_or_aggregate_after_DefaultIfEmpty_reads_the_default_row_as_nulls()
    {
        Seed();
        await using var context = CreateContext();

        // A member of the default row is null, as on relational providers (a value type's default).
        Assert.Equal([null], await context.Accounts.Where(a => a.Name == "None").DefaultIfEmpty().Select(a => a!.Name).ToListAsync());
        Assert.Equal("SELECT Name FROM Account WHERE (Name = 'None')", Queries()[^1]);
        Assert.Equal(["Acme", "Beta"], context.Accounts.Where(a => a.Industry == "Tech").DefaultIfEmpty().Select(a => a!.Name).ToList().Order());
        Assert.Equal(
            [new { Name = (string?)null, Industry = (string?)null }],
            context.Accounts.Where(a => a.Name == "None").DefaultIfEmpty().Select(a => new { a!.Name, a.Industry }).ToList());
        Assert.Equal([null], context.Accounts.Where(a => a.Name == "None").DefaultIfEmpty().Select(a => new { Account = a }).ToList().Select(r => r.Account));
        Assert.Equal([null], context.Accounts.Where(a => a.Name == "None").DefaultIfEmpty().Select(a => a!.Name).Select(n => n).ToList());

        // Aggregates: SOQL's, or the default row's value when there are no rows.
        await using (var seed = CreateContext())
        {
            seed.Opportunities.AddRange(
                new Opportunity { Name = "A", Probability = 10, Amount = 1.5m },
                new Opportunity { Name = "B", Probability = 50, Amount = 2.5m });
            await seed.SaveChangesAsync();
        }

        Assert.Equal(50, context.Opportunities.Select(o => (int)o.Probability!).DefaultIfEmpty().Max());
        Assert.Equal("SELECT MAX(Probability) a0 FROM Opportunity", Queries()[^1]);
        Assert.Equal(0, context.Opportunities.Where(o => o.Name == "None").Select(o => (int)o.Probability!).DefaultIfEmpty().Max());
        Assert.Equal(0, await context.Opportunities.Where(o => o.Name == "None").Select(o => (int)o.Probability!).DefaultIfEmpty().MinAsync());
        Assert.Equal(0.0, context.Opportunities.Where(o => o.Name == "None").Select(o => (int)o.Probability!).DefaultIfEmpty().Average());
        Assert.Null(context.Opportunities.Where(o => o.Name == "None").Select(o => o.Amount).DefaultIfEmpty().Max());
        Assert.Equal(4m, context.Opportunities.DefaultIfEmpty().Sum(o => o!.Amount));
        Assert.Null(context.Opportunities.Where(o => o.Name == "None").DefaultIfEmpty().Max(o => o!.Amount));
        Assert.Null(context.Opportunities.Where(o => o.Name == "None").DefaultIfEmpty().Select(o => o!.Amount).Max());
        Assert.Equal("SELECT MAX(Amount) a0 FROM Opportunity WHERE (Name = 'None')", Queries()[^1]);
        Assert.Equal(0m, context.Opportunities.Where(o => o.Name == "None").DefaultIfEmpty().Sum(o => o!.Amount));

        // DefaultIfEmpty() of values projected before it: the default is the value's default, and a Select is applied to it.
        Assert.Equal([1], context.Opportunities.Where(o => o.Name == "None").Select(o => (int)o.Probability!).DefaultIfEmpty().Select(x => x + 1).ToList());
        Assert.Equal([null], context.Opportunities.Where(o => o.Name == "None").Select(o => o.Probability).DefaultIfEmpty().Select(x => x * 2).ToList());
        Assert.Equal([20, 100], context.Opportunities.Select(o => o.Probability).DefaultIfEmpty().Select(x => x * 2).ToList().Order());
        // Of a reference type, null: refused (LINQ's selector would read a member of null).
        Assert.Contains("whose default is null", Assert.Throws<InvalidOperationException>(
            () => context.Opportunities.Where(o => o.Name == "None").Select(o => new { o.Name, One = 1 }).DefaultIfEmpty().Select(a => a!.One).ToList()).Message);

        // A child relationship: none for the default row (its count 0).
        Assert.Equal([0], context.Accounts.Where(a => a.Name == "None").DefaultIfEmpty().Select(a => a!.Contacts.Count).ToList());
        Assert.Equal([2], context.Accounts.Where(a => a.Name == "Acme").DefaultIfEmpty().Select(a => a!.Contacts.Count).ToList());
        var children = Assert.Single(context.Accounts.Where(a => a.Name == "None").DefaultIfEmpty().Select(a => a!.Contacts.Select(c => c.LastName).ToList()).ToList());
        Assert.Empty(children);
        Assert.Equal("SELECT (SELECT LastName FROM Contacts) FROM Account WHERE (Name = 'None')", Queries()[^1]);
    }

    [Fact]
    public async Task Operators_of_a_final_GroupBy_s_groups_run_on_the_client()
    {
        Seed();
        await using var context = CreateContext();

        // Where and OrderBy of the groups, without a Select of aggregates: the rows, grouped and filtered on the client.
        var large = await context.Accounts.GroupBy(a => a.Industry).Where(g => g.Count() > 1).ToListAsync();
        Assert.Equal("SELECT Id, Industry, Name FROM Account", Queries()[^1]);
        Assert.Equal("Tech", Assert.Single(large).Key);
        Assert.Equal(["Acme", "Beta"], large[0].Select(a => a.Name).OrderBy(n => n));

        // And a Select reading the elements after them, which GROUP BY can't compute (it failed translation; found by the
        // live differential tests).
        var named = Assert.Single(await context.Accounts.GroupBy(a => a.Industry).Where(g => g.Count() > 1).OrderBy(g => g.Key)
            .Select(g => new { g.Key, Count = g.Count(), Names = g.Select(a => a.Name).OrderBy(n => n).ToList() }).ToListAsync());
        Assert.Equal("SELECT Id, Industry, Name FROM Account", Queries()[^1]);
        Assert.Equal(("Tech", 2), (named.Key, named.Count));
        Assert.Equal(["Acme", "Beta"], named.Names);
        Assert.Equal(["Retail", "Tech"], context.Accounts.GroupBy(a => a.Industry).Where(g => g.Key != null).OrderBy(g => g.Key)
            .Select(g => g.First().Industry).ToList());
        // Only those: a Select of the key and aggregates is GROUP BY's after Where too, refused as without it when GROUP BY
        // can't compute it (rather than reading every row).
        Assert.Contains("could not be translated", Assert.Throws<InvalidOperationException>(() => context.Accounts.GroupBy(a => a.Industry)
            .Select(g => new { g.Key, Length = g.Sum(a => a.Name.Length) }).ToList()).Message);
        Assert.Contains("could not be translated", Assert.Throws<InvalidOperationException>(() => context.Accounts.GroupBy(a => a.Industry)
            .Where(g => g.Count() > 1).Select(g => new { g.Key, Length = g.Sum(a => a.Name.Length) }).ToList()).Message);

        // A page of groups, in LINQ's order (null first).
        Assert.Equal([null, "Retail"], context.Accounts.GroupBy(a => a.Industry).OrderBy(g => g.Key).Take(2).Select(g => g.Key).ToList());
        Assert.Equal(["Tech"], context.Accounts.GroupBy(a => a.Industry).OrderBy(g => g.Key).Skip(2).Take(5).AsEnumerable().Select(g => g.Key));
        // Descending, the null key is last, as in LINQ (and as the SOQL orderings send it, with NULLS LAST).
        Assert.Equal(["Tech", "Retail", null], context.Accounts.GroupBy(a => a.Industry).OrderByDescending(g => g.Key).AsEnumerable().Select(g => g.Key));
        Assert.Equal(["Tech", "Retail", null], context.Accounts.GroupBy(a => a.Industry).OrderByDescending(g => g.Key).Select(g => g.Key).ToList());
        var two = 2;
        Assert.Equal(["Tech", "Retail"], context.Accounts.GroupBy(a => a.Industry)
            .OrderByDescending(g => g.Count()).ThenByDescending(g => g.Key).Take(two).Select(g => g.Key).ToList());

        // Only the key is read when the result doesn't read the elements.
        Assert.Equal(2, context.Accounts.GroupBy(a => a.Industry).Take(two).Count());
        Assert.Equal("SELECT Industry FROM Account", Queries()[^1]);
        Assert.Equal(
            [new { Key = (string?)"Retail", Count = 1 }, new { Key = (string?)"Tech", Count = 2 }],
            await context.Accounts.GroupBy(a => a.Industry).Where(g => g.Key != null).OrderBy(g => g.Key).Skip(0)
                .Select(g => new { g.Key, Count = g.Count() }).ToListAsync());
        Assert.Equal("SELECT Id, Industry, Name FROM Account WHERE (Industry != null)", Queries()[^1]);

        // First, Single and their defaults.
        Assert.Equal("Tech", (await context.Accounts.GroupBy(a => a.Industry).OrderByDescending(g => g.Count()).FirstAsync()).Key);
        Assert.Equal("Retail", context.Accounts.GroupBy(a => a.Industry).Single(g => g.Key == "Retail").Key);
        Assert.Null(context.Accounts.GroupBy(a => a.Industry).FirstOrDefault(g => g.Key == "None"));
        Assert.Null(await context.Accounts.GroupBy(a => a.Industry, a => a.Name).Where(g => g.Count() > 5).SingleOrDefaultAsync());
        Assert.Throws<InvalidOperationException>(() => context.Accounts.GroupBy(a => a.Industry).Where(g => g.Count() > 5).First());
        Assert.Throws<InvalidOperationException>(() => context.Accounts.GroupBy(a => a.Industry).Single());

        // By a parent (which SOQL can't group by): every operator on the client.
        Assert.Equal(2, context.Contacts.GroupBy(c => c.Account).Count(g => g.Key != null));
        Assert.True(await context.Contacts.GroupBy(c => c.Account).AnyAsync(g => g.Key == null));
        Assert.True(context.Contacts.GroupBy(c => c.Account).All(g => g.Any()));
        Assert.Equal(2L, context.Contacts.GroupBy(c => c.Account).LongCount(g => g.Count() < 2));
        Assert.Equal(["Acme"], context.Contacts.GroupBy(c => c.Account).Where(g => g.Count() == 2).AsEnumerable().Select(g => g.Key!.Name));
        Assert.Equal(["Doe", "Roe"], context.Contacts.GroupBy(c => c.Account, c => c.LastName).OrderByDescending(g => g.Count()).First().OrderBy(n => n));

        // Count, Any and All that SOQL computes (the grouped query's rows, HAVING) still do.
        Assert.Equal(3, context.Accounts.GroupBy(a => a.Industry).Count());
        Assert.Equal("SELECT Industry g0 FROM Account GROUP BY Industry", Queries()[^1]);
        Assert.True(context.Accounts.GroupBy(a => a.Industry).Any(g => g.Count() > 1));
        Assert.Contains("HAVING", Queries()[^1]);
        Assert.Equal(
            "SELECT Industry g0, COUNT(Id) a1 FROM Account GROUP BY Industry HAVING (COUNT(Id) > 1) ORDER BY Industry ASC",
            Assert.Single(context.Accounts.GroupBy(a => a.Industry).Where(g => g.Count() > 1).OrderBy(g => g.Key)
                .Select(g => new { g.Key, Count = g.Count() }).ToQueryString().Split(Environment.NewLine)));

        // Text compared ignoring case, as Salesforce compares it and as the groups' keys are.
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Epsilon", ["Industry"] = "TECH" });
        var tech = context.Accounts.GroupBy(a => a.Industry, a => a.Name).Where(g => g.Key == "tech").ToList();
        Assert.Equal(["Acme", "Beta", "Epsilon"], Assert.Single(tech).OrderBy(n => n));
        Assert.Equal(1, context.Accounts.GroupBy(a => a.Industry).Count(g => g.Any(a => a.Name == "EPSILON")));

        // Query options after or among the operators (EF Core's navigation expansion rejected them there).
        await using (var options = CreateContext())
        {
            Assert.Equal("Tech", Assert.Single(await options.Accounts.GroupBy(a => a.Industry).Where(g => g.Count() > 1).AsNoTracking().ToListAsync()).Key);
            Assert.Empty(options.ChangeTracker.Entries());
            Assert.Equal(["Tech"], options.Accounts.GroupBy(a => a.Industry).TagWith("groups").Where(g => g.Count() > 1).AsTracking().IgnoreQueryFilters()
                .AsEnumerable().Select(g => g.Key));
            Assert.Equal("Retail", options.Accounts.GroupBy(a => a.Industry).AsNoTracking().OrderBy(g => g.Key).Skip(1).First().Key);
        }

        // StartsWith, EndsWith and Contains of text: ignoring case, and false for the null key's group (as LIKE).
        Assert.Equal(["Tech"], context.Accounts.GroupBy(a => a.Industry).Where(g => g.Key!.StartsWith("te")).AsEnumerable().Select(g => g.Key));
        Assert.Equal(1, context.Accounts.GroupBy(a => a.Industry).Take(10).Count(g => g.Key!.Contains("ETA")));
        Assert.Equal(2, context.Accounts.GroupBy(a => a.Industry).Take(10).Count(g => !g.Key!.EndsWith("H")));

        // The reason an operator of the groups can't be applied on the client, rather than that SOQL can't return groups.
        Assert.Contains("isn't loaded with the rows",
            Assert.Throws<InvalidOperationException>(() => context.Contacts.GroupBy(c => c.AccountId).Where(g => g.Any(c => c.Account!.Name == "Acme")).ToList()).Message);

        // The query text is the rows'.
        Assert.Equal("SELECT Industry FROM Account", context.Accounts.GroupBy(a => a.Industry).Take(1).Select(g => g.Key).ToQueryString());

        // Text keys ordered as Salesforce orders text (checked in an org): ASCII punctuation first, letters ignoring case,
        // the same on every machine (not by the current culture).
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Zeta", ["Industry"] = "_Other" });
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Eta", ["Industry"] = "agri" });
        Assert.Equal([null, "_Other", "agri", "Retail", "Tech"], context.Accounts.GroupBy(a => a.Industry).OrderBy(g => g.Key).Select(g => g.Key).ToList());
        Assert.Equal(["Tech", "Retail"], context.Accounts.GroupBy(a => a.Industry).OrderByDescending(g => g.Count() > 0).ThenByDescending(g => g.Key).Take(2).Select(g => g.Key).ToList());

        // What the client can't evaluate over the rows read.
        Assert.Contains("isn't loaded with the rows",
            Assert.Throws<InvalidOperationException>(() => context.Contacts.GroupBy(c => c.AccountId).Take(1).Where(g => g.Any(c => c.Account!.Name == "Acme")).ToList()).Message);
        Assert.Throws<InvalidOperationException>(() => context.Contacts.GroupBy(c => c.Account).Select(g => g.Count()).ToList());
    }

    [Fact]
    public async Task Distinct_Last_ElementAt_and_aggregates_of_a_final_GroupBy_s_groups_run_on_the_client()
    {
        Seed();
        await using var context = CreateContext();

        // Distinct of groups: each has its own key, so it changes nothing.
        Assert.Equal([null, "Retail", "Tech"], context.Accounts.GroupBy(a => a.Industry).Distinct().OrderBy(g => g.Key).Select(g => g.Key).ToList());
        Assert.Single(await context.Accounts.GroupBy(a => a.Industry).OrderBy(g => g.Key).Take(1).Distinct().ToListAsync());
        Assert.Equal(3, context.Accounts.GroupBy(a => a.Industry).Distinct().Count());

        // Last and ElementAt, in the groups' order (null first ascending).
        Assert.Equal("Tech", (await context.Accounts.GroupBy(a => a.Industry).OrderBy(g => g.Key).LastAsync()).Key);
        Assert.Equal("Retail", context.Accounts.GroupBy(a => a.Industry).OrderBy(g => g.Key).Take(2).Last().Key);
        Assert.Equal("Retail", context.Accounts.GroupBy(a => a.Industry).OrderBy(g => g.Key).Last(g => g.Count() == 1).Key);
        Assert.Null(context.Accounts.GroupBy(a => a.Industry).OrderBy(g => g.Key).LastOrDefault(g => g.Count() > 5));
        Assert.Equal("Retail", context.Accounts.GroupBy(a => a.Industry).OrderBy(g => g.Key).ElementAt(1).Key);
        var index = 2;
        Assert.Equal("Tech", (await context.Accounts.GroupBy(a => a.Industry).OrderBy(g => g.Key).ElementAtAsync(index)).Key);
        Assert.Null(context.Accounts.GroupBy(a => a.Industry).OrderBy(g => g.Key).ElementAtOrDefault(5));
        Assert.Throws<InvalidOperationException>(() => context.Accounts.GroupBy(a => a.Industry).OrderBy(g => g.Key).ElementAt(5));
        // The rows' order is the groups' (in which their keys first appear).
        Assert.Equal("Retail", context.Accounts.OrderBy(a => a.Name).GroupBy(a => a.Industry).Last().Key);
        // Without an order, as for rows: SOQL returns the rows in no particular order.
        Assert.Contains("needs an order", Assert.Throws<InvalidOperationException>(() => context.Accounts.GroupBy(a => a.Industry).Last()).Message);
        Assert.Contains("needs an order", Assert.Throws<InvalidOperationException>(() => context.Accounts.GroupBy(a => a.Industry).ElementAt(1)).Message);

        // A negative index throws for ElementAt and is no group for ElementAtOrDefault, as in LINQ (not the first group). EF Core
        // makes the index a parameter, so it's checked when the query runs (Queryable.ElementAt refuses a literal itself).
        Assert.Throws<ArgumentOutOfRangeException>(() => context.Accounts.GroupBy(a => a.Industry).OrderBy(g => g.Key).ElementAt(-1));
        Assert.Null(context.Accounts.GroupBy(a => a.Industry).OrderBy(g => g.Key).ElementAtOrDefault(-1));
        var negative = -1;
        Assert.Throws<ArgumentOutOfRangeException>(() => context.Accounts.GroupBy(a => a.Industry).OrderBy(g => g.Key).ElementAt(negative));
        Assert.Null(context.Accounts.GroupBy(a => a.Industry).OrderBy(g => g.Key).ElementAtOrDefault(negative));

        // Min or Max of the groups themselves, which can't be compared: refused, saying to pass a selector.
        Assert.Contains("pass a selector", Assert.Throws<InvalidOperationException>(() => context.Accounts.GroupBy(a => a.Industry).Take(5).Max()).Message);
        Assert.Contains("IGrouping<String, Account>", Assert.Throws<InvalidOperationException>(() => context.Accounts.GroupBy(a => a.Industry).Min()).Message);

        // Aggregates of the groups.
        Assert.Equal(2, context.Accounts.GroupBy(a => a.Industry).OrderBy(g => g.Key).Take(5).Max(g => g.Count()));
        Assert.Equal("SELECT Id, Industry, Name FROM Account", Queries()[^1]);
        Assert.Equal(1, await context.Accounts.GroupBy(a => a.Industry).Where(g => g.Key != null).Take(5).MinAsync(g => g.Count()));
        Assert.Equal(4, context.Accounts.GroupBy(a => a.Industry).Skip(0).Sum(g => g.Count()));
        Assert.Equal(4 / 3.0, context.Accounts.GroupBy(a => a.Industry).Take(5).Average(g => g.Count()), 10);
        Assert.Equal(2, context.Accounts.GroupBy(a => a.Industry).Take(5).Select(g => g.Count()).Max());
        Assert.Equal("Tech", context.Accounts.GroupBy(a => a.Industry).Take(5).Max(g => g.Key));
        Assert.Equal(3, context.Contacts.GroupBy(c => c.Account).Sum(g => g.Count(c => c.LastName != null)));
        Assert.Throws<InvalidOperationException>(() => context.Accounts.GroupBy(a => a.Industry).Where(g => g.Count() > 5).Take(5).Max(g => g.Count()));
        Assert.Null(context.Accounts.GroupBy(a => a.Industry).Where(g => g.Count() > 5).Take(5).Max(g => (int?)g.Count()));

        // Without paging: SOQL's GROUP BY, aggregated on the client (SOQL can't aggregate aggregates).
        Assert.Equal(2, context.Accounts.GroupBy(a => a.Industry).Select(g => g.Count()).Max());
        Assert.Equal("SELECT COUNT(Id) a0 FROM Account GROUP BY Industry", Queries()[^1]);
        Assert.Equal(1, await context.Accounts.GroupBy(a => a.Industry).MinAsync(g => g.Count()));
        Assert.Equal("SELECT COUNT(Id) a0 FROM Account GROUP BY Industry", Queries()[^1]);
        Assert.Equal(3, context.Accounts.GroupBy(a => a.Industry).Where(g => g.Key != null).Select(g => new { g.Key, Count = g.Count() }).Sum(g => g.Count));
        Assert.Contains("HAVING", Queries()[^1]);
    }

    [Fact]
    public async Task Aggregates_of_a_page_or_of_distinct_values_are_computed_on_the_client()
    {
        await using (var seed = CreateContext())
        {
            seed.Opportunities.AddRange(
                new Opportunity { Name = "A", Probability = 10, Amount = 1.5m },
                new Opportunity { Name = "B", Probability = 50, Amount = 2.5m },
                new Opportunity { Name = "C", Probability = 50, Amount = null },
                new Opportunity { Name = "D", Probability = null, Amount = 4m });
            await seed.SaveChangesAsync();
        }

        await using var context = CreateContext();

        // SOQL's SUM ignores the LIMIT: the page's values, summed on the client.
        Assert.Equal(4m, await context.Opportunities.OrderBy(o => o.Name).Take(3).SumAsync(o => o.Amount));
        Assert.Equal("SELECT Amount FROM Opportunity ORDER BY Name ASC LIMIT ?", Queries()[^1]);
        Assert.Equal(50, context.Opportunities.OrderBy(o => o.Name).Skip(1).Max(o => o.Probability));
        Assert.Equal(30.0, context.Opportunities.OrderBy(o => o.Name).Take(2).Select(o => o.Probability).Average());
        Assert.Null(context.Opportunities.OrderBy(o => o.Name).Skip(10).Min(o => o.Amount));
        Assert.Equal("A", context.Opportunities.OrderBy(o => o.Name).Take(2).Min(o => o.Name));

        // Of distinct values: each once.
        Assert.Equal(60, context.Opportunities.Select(o => o.Probability).Distinct().Sum());
        Assert.Equal("SELECT Probability g0 FROM Opportunity GROUP BY Probability", Queries()[^1]);

        // Of a page's rows, which can't be compared: refused, saying to pass a selector.
        Assert.Contains("pass a selector", Assert.Throws<InvalidOperationException>(() => context.Opportunities.Take(2).Max()).Message);

        // Not paged: SOQL's aggregate.
        Assert.Equal(8m, context.Opportunities.Sum(o => o.Amount));
        Assert.Equal("SELECT SUM(Amount) a0 FROM Opportunity", Queries()[^1]);
    }

    [Fact]
    public async Task Sum_of_a_nullable_value_or_zero_is_SOQL_s_SUM()
    {
        await using var context = CreateContext();

        // No rows: 0, as LINQ's.
        Assert.Equal(0m, await context.Opportunities.SumAsync(o => o.Amount ?? 0));

        context.Opportunities.AddRange(
            new Opportunity { Name = "A", IsWon = true, Amount = 1.5m },
            new Opportunity { Name = "B", IsWon = true, Amount = null },
            new Opportunity { Name = "C", Amount = 4m });
        await context.SaveChangesAsync();

        // SUM skips nulls, which is adding 0 for them (written in an app's dashboard, and refused before).
        Assert.Equal(5.5m, await context.Opportunities.SumAsync(o => o.Amount ?? 0));
        Assert.Equal("SELECT SUM(Amount) a0 FROM Opportunity", Queries()[^1]);
        Assert.Equal(1.5m, context.Opportunities.Where(o => o.IsWon).Sum(o => o.Amount ?? 0m));
        Assert.Equal(0, context.Opportunities.Sum(o => o.Probability ?? 0));
        Assert.Equal(5.5m, await context.Opportunities.SumAsync(o => o.Amount.GetValueOrDefault()));
        Assert.Equal("SELECT SUM(Amount) a0 FROM Opportunity", Queries()[^1]);
        Assert.Equal([1.5m, 4m], context.Opportunities.GroupBy(o => o.IsWon).Select(g => g.Sum(o => o.Amount.GetValueOrDefault())).AsEnumerable().Order());
        Assert.Equal([1.5m, 4m], context.Opportunities.GroupBy(o => o.IsWon).Select(g => g.Sum(o => o.Amount ?? 0)).AsEnumerable().Order());

        Assert.Equal("SELECT SUM(Amount) a0 FROM Opportunity GROUP BY IsWon", Queries()[^1]);

        // Another default is added for each null, which SOQL's SUM can't.
        Assert.Throws<InvalidOperationException>(() => context.Opportunities.Sum(o => o.Amount ?? 1));
    }

    [Fact]
    public async Task Ordering_by_a_count_of_children_is_refused_saying_what_to_write()
    {
        Seed();
        await using var context = CreateContext();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => context.Accounts.OrderByDescending(a => a.Contacts.Count).Select(a => a.Name).ToListAsync());

        Assert.Contains("SOQL can't order rows by an aggregate of their children", exception.Message);

        // What it suggests instead translates.
        var counts = await context.Contacts.Where(c => c.AccountId != null).GroupBy(c => c.AccountId)
            .Select(g => new { g.Key, Count = g.Count() }).OrderByDescending(x => x.Count).ToListAsync();
        Assert.Equal([2, 1], counts.Select(c => c.Count));
    }

    [Fact]
    public async Task Including_a_parent_s_children_is_refused_saying_what_to_write()
    {
        Seed();
        await using var context = CreateContext();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => context.Contacts.Include(c => c.Account).ThenInclude(a => a!.Contacts).ToListAsync());

        Assert.Contains("Including 'Account.Contacts' through a parent", exception.Message);
        Assert.Contains("Collection(p => p.Contacts).LoadAsync()", exception.Message);
        Assert.Contains("through a parent", (await Assert.ThrowsAsync<InvalidOperationException>(() => context.Contacts
            .AsNoTrackingWithIdentityResolution().Include(c => c.Account).ThenInclude(a => a!.Contacts).ToListAsync())).Message);

        // Also as a string, and filtered.
        Assert.Contains("through a parent", (await Assert.ThrowsAsync<InvalidOperationException>(
            () => context.Contacts.Include("Account.Contacts").ToListAsync())).Message);
        Assert.Contains("through a parent", (await Assert.ThrowsAsync<InvalidOperationException>(
            () => context.Contacts.Include(c => c.Account).ThenInclude(a => a!.Contacts.Where(c => c.LastName != null)).ToListAsync())).Message);

        // EF Core drops the includes of a count or a projection (a paged list's total), which then translates.
        var withIncludes = context.Contacts.Include(c => c.Account).ThenInclude(a => a!.Contacts);
        Assert.Equal(4, await withIncludes.CountAsync());
        Assert.Equal(4, (await withIncludes.Select(c => c.LastName).ToListAsync()).Count);

        // A no-tracking query's cycle is EF Core's error.
        Assert.Contains("results in a cycle", (await Assert.ThrowsAsync<InvalidOperationException>(() => context.Contacts
            .AsNoTracking().Include(c => c.Account).ThenInclude(a => a!.Contacts).ToListAsync())).Message);

        // A child's parent, and the queried object's children, still include.
        Assert.Equal(3, (await context.Contacts.Include(c => c.Account).Where(c => c.Account != null).ToListAsync()).Count);
        Assert.Equal(3, (await context.Accounts.Include(a => a.Contacts).ToListAsync()).Sum(a => a.Contacts.Count));
    }

    [Fact]
    public async Task A_group_s_Sum_of_a_value_or_zero_is_0_for_a_group_of_nulls_in_filters_and_orderings()
    {
        await using var context = CreateContext();
        context.Opportunities.AddRange(
            new Opportunity { Name = "Nulls", Amount = null },
            new Opportunity { Name = "Nulls", Amount = null },
            new Opportunity { Name = "Negative", Amount = -2m },
            new Opportunity { Name = "Positive", Amount = 3m });
        await context.SaveChangesAsync();
        var rows = context.Opportunities.AsNoTracking().AsEnumerable().ToList();

        // Salesforce's SUM of only nulls is null: compared and ordered as LINQ's 0.
        Assert.Equal(["Nulls"], await context.Opportunities.GroupBy(o => o.Name).Where(g => g.Sum(o => o.Amount ?? 0) == 0).Select(g => g.Key).ToListAsync());
        Assert.Equal("SELECT Name g0, SUM(Amount) a1 FROM Opportunity GROUP BY Name HAVING ((SUM(Amount) = 0) OR (SUM(Amount) = null))", Queries()[^1]);
        Assert.Equal(rows.GroupBy(o => o.Name).Where(g => g.Sum(o => o.Amount ?? 0) < 1).Select(g => g.Key).Order(),
            (await context.Opportunities.GroupBy(o => o.Name).Where(g => g.Sum(o => o.Amount ?? 0) < 1).Select(g => g.Key).ToListAsync()).Order());
        Assert.Equal(rows.GroupBy(o => o.Name).OrderBy(g => g.Sum(o => o.Amount ?? 0)).Select(g => g.Key),
            await context.Opportunities.GroupBy(o => o.Name).OrderBy(g => g.Sum(o => o.Amount ?? 0)).Select(g => g.Key).ToListAsync());
        Assert.Equal(rows.GroupBy(o => o.Name).Select(g => new { g.Key, Total = g.Sum(o => o.Amount ?? 0) }).OrderByDescending(g => g.Total).Select(g => g.Key),
            await context.Opportunities.GroupBy(o => o.Name).Select(g => new { g.Key, Total = g.Sum(o => o.Amount ?? 0) }).OrderByDescending(g => g.Total).Select(g => g.Key).ToListAsync());
        Assert.Equal(0m, (await context.Opportunities.GroupBy(o => o.Name).Select(g => new { g.Key, Total = g.Sum(o => o.Amount ?? 0) }).ToListAsync()).Single(g => g.Key == "Nulls").Total);
    }

    [Fact]
    public async Task Sum_of_a_value_or_a_constant_that_isn_t_a_number_fails_translation_without_overflowing()
    {
        await using var context = CreateContext();

        Assert.Throws<InvalidOperationException>(() => context.Opportunities.Sum(o => (double?)o.Probability ?? double.NaN));
        Assert.Throws<InvalidOperationException>(() => context.Opportunities.Sum(o => (double?)o.Probability ?? 1e300));
        Assert.Throws<InvalidOperationException>(() => context.Opportunities.GroupBy(o => o.Name).Select(g => g.Sum(o => (double?)o.Probability ?? double.PositiveInfinity)).ToList());
        Assert.Equal(0d, context.Opportunities.Sum(o => (double?)o.Probability ?? -0d));
    }

    [Fact]
    public async Task Keyset_paging_by_name_then_Id_reads_every_row_once()
    {
        // The paging the OFFSET limit's error suggests (Name repeats, so the Id breaks the ties).
        foreach (var name in new[] { "Beta", "Acme", "Beta", "Gamma", "Acme", "Beta", "Delta" })
        {
            _org.Add("Account", new Dictionary<string, object?> { ["Name"] = name });
        }

        await using var context = CreateContext();
        var read = new List<(string? Name, string Id)>();
        (string? Name, string Id)? last = null;
        while (true)
        {
            var query = context.Accounts.AsQueryable();
            if (last is var (lastName, lastId))
            {
                query = query.Where(a => a.Name!.CompareTo(lastName) > 0 || (a.Name == lastName && a.Id.CompareTo(lastId) > 0));
            }

            var page = await query.OrderBy(a => a.Name).ThenBy(a => a.Id).Take(3).Select(a => new { a.Name, a.Id }).ToListAsync();
            if (page.Count == 0)
            {
                break;
            }

            read.AddRange(page.Select(a => (a.Name, a.Id)));
            last = (page[^1].Name, page[^1].Id);
        }

        Assert.Equal(context.Accounts.AsNoTracking().AsEnumerable().OrderBy(a => a.Name).ThenBy(a => a.Id, StringComparer.Ordinal).Select(a => (a.Name, a.Id)), read);
        Assert.Contains(Queries(), q => q.Contains("WHERE ((Name > ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_group_s_conditional_count_is_refused_saying_what_to_write()
    {
        await using var context = CreateContext();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Opportunities
            .GroupBy(o => o.Name).Select(g => new { g.Key, Won = g.Count(o => o.IsWon), All = g.Count() }).ToListAsync());

        Assert.Contains("SOQL's COUNT takes no condition", exception.Message);
        Assert.Contains("GroupBy(o => new { o.AccountId, o.IsWon })", exception.Message);
    }

    [Fact]
    public async Task A_filter_of_a_final_GroupBy_s_groups_on_their_key_filters_the_rows_in_SOQL()
    {
        Seed();
        await using var context = CreateContext();

        var tech = await context.Accounts.GroupBy(a => a.Industry).Where(g => g.Key == "tech").ToListAsync();
        Assert.Equal("SELECT Id, Industry, Name FROM Account WHERE (Industry = 'tech')", Queries()[^1]);
        Assert.Equal(["Acme", "Beta"], Assert.Single(tech).Select(a => a.Name).OrderBy(n => n));

        // With other filters and orderings of the groups, before them or after; the others on the client.
        Assert.Equal(["Retail"], context.Accounts.GroupBy(a => a.Industry).Where(g => g.Count() == 1).OrderBy(g => g.Key).Where(g => g.Key != null)
            .AsEnumerable().Select(g => g.Key));
        Assert.Equal("SELECT Id, Industry, Name FROM Account WHERE (Industry != null)", Queries()[^1]);
        Assert.Equal(2, context.Accounts.GroupBy(a => a.Industry).Count(g => g.Key != null));
        Assert.Equal("Retail", context.Accounts.GroupBy(a => a.Industry).OrderBy(g => g.Key).First(g => g.Key!.StartsWith("re")).Key);
        Assert.Equal("SELECT Id, Industry, Name FROM Account WHERE Industry LIKE 're%'", Queries()[^1]);

        // By a parent's key.
        Assert.Equal(["Acme"], context.Contacts.GroupBy(c => c.Account).Where(g => g.Key!.Name == "Acme").AsEnumerable().Select(g => g.Key!.Name));
        Assert.Contains("WHERE (Account.Name = 'Acme')", Queries()[^1]);

        // Text ranges too: the client compares the keys as Salesforce orders text (SalesforceCollation, a null first), as
        // SOQL's ranges compare the rows', and a group's rows differ at most in the case of ASCII letters, which it ignores.
        Assert.Equal(["Tech"], context.Accounts.GroupBy(a => a.Industry).Where(g => g.Key != null && g.Key.CompareTo("S") > 0).AsEnumerable().Select(g => g.Key));
        Assert.Equal("SELECT Id, Industry, Name FROM Account WHERE ((Industry != null) AND (Industry > 'S'))", Queries()[^1]);
        Assert.Equal(["Tech"], context.Accounts.GroupBy(a => a.Industry).Where(g => string.Compare(g.Key, "S") > 0).AsEnumerable().Select(g => g.Key));
        Assert.Equal("SELECT Id, Industry, Name FROM Account WHERE (Industry > 'S')", Queries()[^1]);
        Assert.Equal([null, "Retail"], context.Accounts.GroupBy(a => a.Industry).Where(g => 0 < string.Compare("S", g.Key)).OrderBy(g => g.Key).AsEnumerable().Select(g => g.Key));
        Assert.Equal("SELECT Id, Industry, Name FROM Account WHERE (Industry < 'S')", Queries()[^1]);
        // On the client (after a page of groups, or with an aggregate), compared the same way: a null first, then ASCII
        // ignoring case.
        Assert.Equal([null, "Retail"], context.Accounts.GroupBy(a => a.Industry).OrderBy(g => g.Key).Take(5).Where(g => string.Compare(g.Key, "s") < 0).Select(g => g.Key).ToList());
        Assert.Equal("SELECT Industry FROM Account", Queries()[^1]);
        Assert.Equal(["Tech"], context.Accounts.GroupBy(a => a.Industry).Where(g => g.Count() > 1 && g.Key!.CompareTo("retail") > 0).AsEnumerable().Select(g => g.Key));
        Assert.Equal("SELECT Id, Industry, Name FROM Account", Queries()[^1]);
        Assert.Empty(context.Opportunities.GroupBy(o => o.Probability).Where(g => g.Key > 20).ToList());
        Assert.Equal("SELECT Id, Amount, CloseDate, IsWon, Name, Probability FROM Opportunity WHERE (Probability > 20)", Queries()[^1]);

        // After a page of groups, or reading the elements: on the client.
        Assert.Equal(["Tech"], context.Accounts.GroupBy(a => a.Industry).OrderBy(g => g.Key).Take(5).Where(g => g.Key == "Tech").Select(g => g.Key).ToList());
        Assert.Equal("SELECT Industry FROM Account", Queries()[^1]);
        Assert.Single(context.Accounts.GroupBy(a => a.Industry).Where(g => g.Key == "Tech" && g.Count() > 1).ToList());
        Assert.Equal("SELECT Id, Industry, Name FROM Account", Queries()[^1]);
    }

    [Fact]
    public void Compare_of_a_group_key_is_the_same_in_SOQL_and_on_the_client()
    {
        foreach (var industry in new[] { "é", "É", "straße", "STRASSE", "Tech" })
        {
            _org.Add("Account", new Dictionary<string, object?> { ["Name"] = industry, ["Industry"] = industry });
        }

        var acme = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Acme" });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Doe", ["AccountId"] = acme });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Roe" });
        using var context = CreateContext();

        // string.Compare(...) == 0 is SOQL's = (full case mapping: é = É, straße = STRASSE), on the client as well.
        List<string?> Keys(IEnumerable<IGrouping<string?, Account>> groups) => groups.Select(g => g.Key).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(["É", "é"], Keys(context.Accounts.GroupBy(a => a.Industry).Where(g => string.Compare(g.Key, "é") == 0).ToList()));
        Assert.Equal("SELECT Id, Industry, Name FROM Account WHERE (Industry = 'é')", Queries()[^1]);
        Assert.Equal(["É", "é"], Keys(context.Accounts.GroupBy(a => a.Industry).OrderBy(g => g.Key).Take(10).Where(g => string.Compare(g.Key, "é") == 0).ToList()));
        Assert.Equal(["STRASSE", "straße"], Keys(context.Accounts.GroupBy(a => a.Industry).OrderBy(g => g.Key).Take(10).Where(g => g.Key!.CompareTo("strasse") == 0).ToList()));
        Assert.Equal(["STRASSE", "straße"], Keys(context.Accounts.GroupBy(a => a.Industry).Where(g => 0 == g.Key!.CompareTo("strasse")).ToList()));
        Assert.Equal(4, context.Accounts.GroupBy(a => a.Industry).OrderBy(g => g.Key).Take(10).Count(g => string.Compare(g.Key, "STRASSE") != 0));

        // A range: the collation, É before é, both ways.
        Assert.Equal(["É"], Keys(context.Accounts.GroupBy(a => a.Industry).Where(g => string.Compare(g.Key, "é") < 0 && string.Compare(g.Key, "z") > 0).ToList()));
        Assert.Equal(["É"], Keys(context.Accounts.GroupBy(a => a.Industry).OrderBy(g => g.Key).Take(10).Where(g => string.Compare(g.Key, "é") < 0 && string.Compare(g.Key, "z") > 0).ToList()));

        // An Id key: not sent as a range (how Salesforce orders Ids wasn't checked), compared on the client as .NET compares it.
        var groups = context.Contacts.GroupBy(c => c.AccountId).Where(g => string.Compare(g.Key, acme) >= 0).ToList();
        Assert.DoesNotContain("WHERE", Queries()[^1]);
        Assert.Equal([acme], groups.Select(g => g.Key));
    }

    [Fact]
    public async Task A_condition_over_a_page_of_distinct_values_or_groups_is_evaluated_on_the_client()
    {
        await using (var seed = CreateContext())
        {
            seed.Opportunities.AddRange(
                new Opportunity { Name = "A", Probability = 10, IsWon = false, CloseDate = new DateOnly(2026, 1, 1), Amount = 1.5m },
                new Opportunity { Name = "B", Probability = 50, IsWon = true, CloseDate = new DateOnly(2026, 6, 1), Amount = 2.5m },
                new Opportunity { Name = "C", Probability = 90, IsWon = true, CloseDate = null, Amount = null },
                new Opportunity { Name = "D", Probability = null, IsWon = false, CloseDate = new DateOnly(2026, 6, 1) },
                new Opportunity { Name = "E", Probability = 90, IsWon = true, CloseDate = new DateOnly(2027, 1, 1) });
            await seed.SaveChangesAsync();
        }

        await using var context = CreateContext();
        var probabilities = context.Opportunities.Select(o => o.Probability).Distinct().OrderBy(p => p).Take(3);

        // null, 10, 50 (Salesforce sorts nulls first).
        Assert.True(await probabilities.AnyAsync(p => p == 50));
        Assert.Equal("SELECT Probability g0 FROM Opportunity GROUP BY Probability ORDER BY Probability ASC LIMIT ?", Queries()[^1]);
        Assert.False(probabilities.Any(p => p > 50));
        Assert.Equal(1, probabilities.Count(p => p == null));
        Assert.Equal(2L, await probabilities.LongCountAsync(p => p != null));
        // Any(p => p == 50) is Contains((int?)50) to EF Core; not paged, a count.
        Assert.True(context.Opportunities.Select(o => o.Probability).Contains(90));
        Assert.Equal("SELECT COUNT() FROM Opportunity WHERE (Probability = ?)", Queries()[^1]);
        var minimum = 10;
        Assert.Equal(1, probabilities.Count(p => p > minimum));

        // All with C#'s null semantics, as in a filter (null >= 10 is false).
        Assert.False(probabilities.All(p => p >= 10));
        Assert.True(context.Opportunities.Select(o => o.Probability).Distinct().OrderByDescending(p => p).Take(2).All(p => p >= 50));

        // Checkboxes, dates; a condition-less count is the page's rows.
        Assert.Equal(1, context.Opportunities.Select(o => o.IsWon).Distinct().Take(5).Count(w => w));
        // null, 2026-01-01 and 2026-06-01.
        Assert.Equal(1, context.Opportunities.Select(o => o.CloseDate).Distinct().OrderBy(d => d).Take(3).Count(d => d >= new DateOnly(2026, 2, 1)));
        Assert.Equal(2, context.Opportunities.Select(o => o.CloseDate).Distinct().OrderBy(d => d).Take(3).Count(d => d < new DateOnly(2026, 2, 1) || d == null));
        Assert.True(context.Opportunities.Select(o => o.CloseDate).Distinct().Take(5).Any());

        // A page of groups: by their keys' fields.
        Assert.Equal(1, context.Opportunities.GroupBy(o => o.Probability).Select(g => new { g.Key, Count = g.Count() }).OrderBy(g => g.Key).Take(3).Count(g => g.Key > 10));
        Assert.True(context.Opportunities.GroupBy(o => new { o.IsWon, o.Probability }).Select(g => g.Key).Take(10).Any(k => k.IsWon && k.Probability == 90));

        // Not text, picklists, fractional numbers or aggregates, which the client can't compare as Salesforce does.
        var refused = Assert.Throws<InvalidOperationException>(() => context.Opportunities.Select(o => o.Name).Distinct().Take(2).Any(n => n == "A"));
        Assert.Contains("evaluated on the client, over the page's values", refused.Message);
        Assert.Contains("Not text or picklists (Salesforce compares them ignoring case", refused.Message);
        Assert.Contains("CompareTextOnClient()", refused.Message);
        Assert.Throws<InvalidOperationException>(() => context.Opportunities.Select(o => o.Amount).Distinct().Take(2).Any(a => a > 2));
        Assert.Throws<InvalidOperationException>(() => context.Opportunities.GroupBy(o => o.Probability).Select(g => new { g.Key, Count = g.Count() }).Take(3).Any(g => g.Count > 1));
    }

    private sealed class IndustryKey
    {
        public string? Industry { get; init; }
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
        public DbSet<Contact> Contacts => Set<Contact>();
        public DbSet<Opportunity> Opportunities => Set<Opportunity>();
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? Industry { get; set; }
        public List<Contact> Contacts { get; set; } = [];
    }

    private class Opportunity
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public int? Probability { get; set; }
        public bool IsWon { get; set; }
        public DateOnly? CloseDate { get; set; }
        public decimal? Amount { get; set; }
    }

    private class Contact
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public string? AccountId { get; set; }
        public Account? Account { get; set; }
    }
}
