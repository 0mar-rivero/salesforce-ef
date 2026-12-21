using Microsoft.EntityFrameworkCore;
using Sussman.EntityFrameworkCore.Salesforce.Testing;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>
/// Members of nullable values: <c>x.Value</c> translates as the nullable field itself (as the cast <c>(T)x</c> does, and as
/// on EF Core's relational providers), <c>x.HasValue</c> as <c>x != null</c>, <c>x.GetValueOrDefault()</c> and
/// <c>x.GetValueOrDefault(y)</c> as <c>x ?? default</c> and <c>x ?? y</c>; for numbers, enums (picklists, and through a
/// converter), dates, date/times and checkboxes, in every clause.
/// </summary>
public class SalesforceNullableValueTests
{
    private readonly InMemorySalesforceOrg _org = new(new DateTime(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc));

    private CrmContext CreateContext() => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforceInMemory(_org).Options);

    private void Seed()
    {
        var acme = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Acme", ["AnnualRevenue"] = 500m, ["NumberOfEmployees"] = 10, ["Industry"] = "Energy" });
        var big = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Big", ["AnnualRevenue"] = 5000m, ["NumberOfEmployees"] = 900 });
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Blank" });
        _org.Add("Opportunity", new Dictionary<string, object?>
        {
            ["Name"] = "a", ["Amount"] = 1m, ["StageName"] = "Prospecting", ["Tier__c"] = 2, ["CloseDate"] = "2026-01-10", ["AccountId"] = acme
        });
        _org.Add("Opportunity", new Dictionary<string, object?>
        {
            ["Name"] = "b", ["Amount"] = 20m, ["StageName"] = "Closed", ["Tier__c"] = 0, ["CloseDate"] = "2026-03-01", ["AccountId"] = acme
        });
        _org.Add("Opportunity", new Dictionary<string, object?>
        {
            ["Name"] = "c", ["Amount"] = null, ["StageName"] = null, ["Tier__c"] = null, ["CloseDate"] = null, ["AccountId"] = big
        });
        _org.Add("Opportunity", new Dictionary<string, object?>
        {
            ["Name"] = "d", ["Amount"] = 300m, ["StageName"] = "Prospecting", ["Tier__c"] = 1, ["CloseDate"] = "2027-01-01", ["AccountId"] = big
        });
        _org.Add("Contact", new Dictionary<string, object?>
        {
            ["LastName"] = "Old", ["Birthdate"] = "1980-05-01", ["DoNotCall"] = true, ["Reviewed_At__c"] = "2026-01-01T10:00:00.000+0000", ["AccountId"] = acme
        });
        _org.Add("Contact", new Dictionary<string, object?>
        {
            ["LastName"] = "Young", ["Birthdate"] = "1995-07-04", ["DoNotCall"] = false, ["Reviewed_At__c"] = "2026-06-01T10:00:00.000+0000", ["AccountId"] = acme
        });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Unknown", ["AccountId"] = big });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Orphan", ["Birthdate"] = "2001-01-01" });
    }

    [Fact]
    public async Task Value_in_a_condition_is_the_nullable_field()
    {
        Seed();
        await using var context = CreateContext();

        var amount = context.Opportunities.Where(o => o.Amount!.Value == 20m).Select(o => o.Name);
        Assert.Equal("SELECT Name FROM Opportunity WHERE (Amount = 20)", amount.ToQueryString());
        Assert.Equal(["b"], await amount.ToListAsync());

        // As on the nullable field: a null is != 20, and not > 5 (where LINQ to objects would throw).
        Assert.Equal(["a", "c", "d"], await context.Opportunities.Where(o => o.Amount!.Value != 20m).OrderBy(o => o.Name).Select(o => o.Name).ToListAsync());
        var negated = context.Opportunities.Where(o => !(o.Amount!.Value > 5m)).OrderBy(o => o.Name).Select(o => o.Name);
        Assert.Equal("SELECT Name FROM Opportunity WHERE ((Amount <= 5) OR (Amount = null)) ORDER BY Name ASC", negated.ToQueryString());
        Assert.Equal(["a", "c"], await negated.ToListAsync());

        // The same SOQL as the cast.
        Assert.Equal(context.Opportunities.Where(o => (decimal)o.Amount! > 5m).ToQueryString(), context.Opportunities.Where(o => o.Amount!.Value > 5m).ToQueryString());

        // Enums: a picklist, and a number through a converter.
        var stage = context.Opportunities.Where(o => o.Stage!.Value == Stage.Prospecting).OrderBy(o => o.Name).Select(o => o.Name);
        Assert.Equal("SELECT Name FROM Opportunity WHERE (StageName = 'Prospecting') ORDER BY Name ASC", stage.ToQueryString());
        Assert.Equal(["a", "d"], await stage.ToListAsync());
        var tier = context.Opportunities.Where(o => o.Tier!.Value == Stage.Closed).Select(o => o.Name);
        Assert.Equal("SELECT Name FROM Opportunity WHERE (Tier__c = 2)", tier.ToQueryString());
        Assert.Equal(["a"], await tier.ToListAsync());

        // Dates, their members, date/times and checkboxes.
        var born = context.Contacts.Where(c => c.Birthdate!.Value < new DateOnly(1990, 1, 1)).Select(c => c.LastName);
        Assert.Equal("SELECT LastName FROM Contact WHERE (Birthdate < 1990-01-01)", born.ToQueryString());
        Assert.Equal(["Old"], await born.ToListAsync());
        var year = context.Contacts.Where(c => c.Birthdate!.Value.Year > 1990).OrderBy(c => c.LastName).Select(c => c.LastName);
        Assert.Equal("SELECT LastName FROM Contact WHERE (CALENDAR_YEAR(Birthdate) > 1990) ORDER BY LastName ASC", year.ToQueryString());
        Assert.Equal(["Orphan", "Young"], await year.ToListAsync());
        var modified = context.Contacts.Where(c => c.ReviewedAt!.Value > new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc)).Select(c => c.LastName);
        Assert.Equal("SELECT LastName FROM Contact WHERE (Reviewed_At__c > 2026-03-01T00:00:00Z)", modified.ToQueryString());
        Assert.Equal(["Young"], await modified.ToListAsync());
        var doNotCall = context.Contacts.Where(c => c.DoNotCall!.Value).Select(c => c.LastName);
        Assert.Equal("SELECT LastName FROM Contact WHERE (DoNotCall = TRUE)", doNotCall.ToQueryString());
        Assert.Equal(["Old"], await doNotCall.ToListAsync());

        // A parent's field.
        var parent = context.Opportunities.Where(o => o.Account!.AnnualRevenue!.Value > 1000m).OrderBy(o => o.Name).Select(o => o.Name);
        Assert.Equal("SELECT Name FROM Opportunity WHERE (Account.AnnualRevenue > 1000) ORDER BY Name ASC", parent.ToQueryString());
        Assert.Equal(["c", "d"], await parent.ToListAsync());
    }

    [Fact]
    public async Task Value_in_Contains_tests_the_nullable_field()
    {
        Seed();
        await using var context = CreateContext();

        var stages = context.Opportunities.Where(o => new[] { Stage.Prospecting, Stage.Qualification }.Contains(o.Stage!.Value)).OrderBy(o => o.Name).Select(o => o.Name);
        Assert.Equal("SELECT Name FROM Opportunity WHERE StageName IN ('Prospecting', 'Qualification') ORDER BY Name ASC", stages.ToQueryString());
        Assert.Equal(["a", "d"], await stages.ToListAsync());

        // A null isn't in the list.
        var notClosed = context.Opportunities.Where(o => !new[] { Stage.Closed }.Contains(o.Stage!.Value)).OrderBy(o => o.Name).Select(o => o.Name);
        Assert.Equal(["a", "c", "d"], await notClosed.ToListAsync());

        var amounts = new List<decimal> { 1m, 300m };
        Assert.Equal(["a", "d"], await context.Opportunities.Where(o => amounts.Contains(o.Amount!.Value)).OrderBy(o => o.Name).Select(o => o.Name).ToListAsync());
    }

    [Fact]
    public async Task HasValue_is_a_null_test()
    {
        Seed();
        await using var context = CreateContext();

        // Regression: a.AnnualRevenue.HasValue failed with EF Core's generic translation error.
        var withRevenue = context.Accounts.Where(a => a.AnnualRevenue.HasValue).OrderBy(a => a.Name).Select(a => a.Name);
        Assert.Equal("SELECT Name FROM Account WHERE (AnnualRevenue != null) ORDER BY Name ASC", withRevenue.ToQueryString());
        Assert.Equal(["Acme", "Big"], await withRevenue.ToListAsync());

        Assert.Equal(["Blank"], await context.Accounts.Where(a => !a.NumberOfEmployees.HasValue).Select(a => a.Name).ToListAsync());
        Assert.Equal(["c"], await context.Opportunities.Where(o => !o.Stage.HasValue).Select(o => o.Name).ToListAsync());
        Assert.Equal(["Old", "Orphan", "Young"],
            await context.Contacts.Where(c => c.Birthdate.HasValue && c.LastName != "x").OrderBy(c => c.LastName).Select(c => c.LastName).ToListAsync());

        // Projected: computed from the field read.
        Assert.Equal([true, true, false, true], await context.Opportunities.OrderBy(o => o.Name).Select(o => o.Amount.HasValue).ToListAsync());
    }

    [Fact]
    public async Task GetValueOrDefault_compared_with_a_value_includes_the_nulls_the_default_matches()
    {
        Seed();
        await using var context = CreateContext();

        // Regression: a.NumberOfEmployees.GetValueOrDefault() < 50 failed with EF Core's generic translation error.
        var small = context.Accounts.Where(a => a.NumberOfEmployees.GetValueOrDefault() < 50).OrderBy(a => a.Name).Select(a => a.Name);
        Assert.Equal("SELECT Name FROM Account WHERE ((NumberOfEmployees < 50) OR (NumberOfEmployees = null)) ORDER BY Name ASC", small.ToQueryString());
        Assert.Equal(["Acme", "Blank"], await small.ToListAsync());

        // The default doesn't match: the nulls are left out.
        var large = context.Accounts.Where(a => a.NumberOfEmployees.GetValueOrDefault() > 50).Select(a => a.Name);
        Assert.Equal("SELECT Name FROM Account WHERE (NumberOfEmployees > 50)", large.ToQueryString());
        Assert.Equal(["Big"], await large.ToListAsync());
        Assert.Equal(["Acme", "Big"], await context.Accounts.Where(a => !(a.NumberOfEmployees.GetValueOrDefault() < 1)).OrderBy(a => a.Name).Select(a => a.Name).ToListAsync());

        var zero = context.Opportunities.Where(o => o.Amount.GetValueOrDefault() == 0).Select(o => o.Name);
        Assert.Equal("SELECT Name FROM Opportunity WHERE ((Amount = 0) OR (Amount = null))", zero.ToQueryString());
        Assert.Equal(["c"], await zero.ToListAsync());
        var notZero = context.Opportunities.Where(o => o.Amount.GetValueOrDefault() != 0).OrderBy(o => o.Name).Select(o => o.Name);
        Assert.Equal("SELECT Name FROM Opportunity WHERE ((Amount != 0) AND (Amount != null)) ORDER BY Name ASC", notZero.ToQueryString());
        Assert.Equal(["a", "b", "d"], await notZero.ToListAsync());

        // Parameters: whether the fallback matches is decided when the query runs.
        var limit = 10m;
        var fallback = 50m;
        Assert.Equal(["a", "c"], await context.Opportunities.Where(o => o.Amount.GetValueOrDefault() < limit).OrderBy(o => o.Name).Select(o => o.Name).ToListAsync());
        Assert.Equal(["b", "c", "d"], await context.Opportunities.Where(o => o.Amount.GetValueOrDefault(fallback) > limit).OrderBy(o => o.Name).Select(o => o.Name).ToListAsync());
        fallback = 5m;
        Assert.Equal(["b", "d"], await context.Opportunities.Where(o => o.Amount.GetValueOrDefault(fallback) > limit).OrderBy(o => o.Name).Select(o => o.Name).ToListAsync());
        decimal? none = null;
        Assert.Empty(await context.Opportunities.Where(o => o.Amount.GetValueOrDefault() == none).ToListAsync());

        // Enums (default(Stage) is Prospecting), checkboxes and dates.
        var prospecting = context.Opportunities.Where(o => o.Stage.GetValueOrDefault() == Stage.Prospecting).OrderBy(o => o.Name).Select(o => o.Name);
        Assert.Equal("SELECT Name FROM Opportunity WHERE ((StageName = 'Prospecting') OR (StageName = null)) ORDER BY Name ASC", prospecting.ToQueryString());
        Assert.Equal(["a", "c", "d"], await prospecting.ToListAsync());
        // Regression: an enum's ?? compared its fallback with the enum's number, so the nulls were left out.
        Assert.Equal(["a", "c", "d"], await context.Opportunities.Where(o => (o.Stage ?? Stage.Prospecting) == Stage.Prospecting).OrderBy(o => o.Name).Select(o => o.Name).ToListAsync());
        var call = context.Contacts.Where(c => c.DoNotCall.GetValueOrDefault()).Select(c => c.LastName);
        Assert.Equal("SELECT LastName FROM Contact WHERE (DoNotCall = TRUE)", call.ToQueryString());
        Assert.Equal(["Old"], await call.ToListAsync());
        Assert.Equal(["Old", "Unknown", "Young"],
            await context.Contacts.Where(c => c.Birthdate.GetValueOrDefault(new DateOnly(1999, 1, 1)) < new DateOnly(2000, 1, 1)).OrderBy(c => c.LastName).Select(c => c.LastName).ToListAsync());

        // Projected: computed from the field read.
        Assert.Equal([1m, 20m, 7m, 300m], await context.Opportunities.OrderBy(o => o.Name).Select(o => o.Amount.GetValueOrDefault(7)).ToListAsync());
    }

    [Fact]
    public async Task A_coalesce_compared_with_a_value_on_either_side_or_as_text_ignoring_case()
    {
        Seed();
        await using var context = CreateContext();

        // Regression: the value on the left was mirrored only when it was a constant, not a variable.
        var limit = 10m;
        var mirrored = context.Opportunities.Where(o => limit > o.Amount.GetValueOrDefault()).OrderBy(o => o.Name).Select(o => o.Name);
        Assert.Equal(["a", "c"], await mirrored.ToListAsync());
        Assert.Equal(["a", "c"], await context.Opportunities.Where(o => o.Amount.GetValueOrDefault() < limit).OrderBy(o => o.Name).Select(o => o.Name).ToListAsync());
        Assert.Equal(["b", "d"], await context.Opportunities.Where(o => limit <= o.Amount.GetValueOrDefault()).OrderBy(o => o.Name).Select(o => o.Name).ToListAsync());

        // Regression: whether a null record matches compared the text fallback ordinally; SOQL's = ignores case.
        var none = context.Accounts.Where(a => (a.Industry ?? "None") == "NONE").OrderBy(a => a.Name).Select(a => a.Name);
        Assert.Equal("SELECT Name FROM Account WHERE ((Industry = 'NONE') OR (Industry = null)) ORDER BY Name ASC", none.ToQueryString());
        Assert.Equal(["Big", "Blank"], await none.ToListAsync());
        var notNone = context.Accounts.Where(a => (a.Industry ?? "None") != "none").Select(a => a.Name);
        Assert.Equal("SELECT Name FROM Account WHERE ((Industry != 'none') AND (Industry != null))", notNone.ToQueryString());
        Assert.Equal(["Acme"], await notNone.ToListAsync());
        var industry = "NONE";
        Assert.Equal(["Big", "Blank"], await context.Accounts.Where(a => industry == (a.Industry ?? "None")).OrderBy(a => a.Name).Select(a => a.Name).ToListAsync());
    }

    [Fact]
    public async Task A_member_of_a_coalesce_compared_with_a_value_is_the_fields_member_or_the_fallbacks()
    {
        Seed();
        await using var context = CreateContext();
        IQueryable<string> Born(System.Linq.Expressions.Expression<Func<Contact, bool>> condition) => context.Contacts.Where(condition).OrderBy(c => c.LastName).Select(c => c.LastName);

        // default(DateOnly) is the year 1: a null birthdate isn't after 1990, and != 1990 (SOQL's != keeps the nulls of
        // a date function as of the field, checked in an org).
        var after = Born(c => c.Birthdate.GetValueOrDefault().Year > 1990);
        Assert.Equal("SELECT LastName FROM Contact WHERE (CALENDAR_YEAR(Birthdate) > 1990) ORDER BY LastName ASC", after.ToQueryString());
        Assert.Equal(["Orphan", "Young"], await after.ToListAsync());
        var notIn1990 = Born(c => c.Birthdate.GetValueOrDefault().Year != 1990);
        Assert.Equal("SELECT LastName FROM Contact WHERE (CALENDAR_YEAR(Birthdate) != 1990) ORDER BY LastName ASC", notIn1990.ToQueryString());
        Assert.Equal(["Old", "Orphan", "Unknown", "Young"], await notIn1990.ToListAsync());
        var yearOne = Born(c => c.Birthdate.GetValueOrDefault().Year == 1);
        Assert.Equal("SELECT LastName FROM Contact WHERE ((CALENDAR_YEAR(Birthdate) = 1) OR (Birthdate = null)) ORDER BY LastName ASC", yearOne.ToQueryString());
        Assert.Equal(["Unknown"], await yearOne.ToListAsync());

        // A constant fallback that matches: the nulls too. On either side, and negated.
        var orY2K = Born(c => (c.Birthdate ?? new DateOnly(2000, 1, 1)).Year > 1990);
        Assert.Equal("SELECT LastName FROM Contact WHERE ((CALENDAR_YEAR(Birthdate) > 1990) OR (Birthdate = null)) ORDER BY LastName ASC", orY2K.ToQueryString());
        Assert.Equal(["Orphan", "Unknown", "Young"], await orY2K.ToListAsync());
        Assert.Equal(orY2K.ToQueryString(), Born(c => 1990 < (c.Birthdate ?? new DateOnly(2000, 1, 1)).Year).ToQueryString());
        Assert.Equal(["Old"], await Born(c => !((c.Birthdate ?? new DateOnly(2000, 1, 1)).Year > 1990)).ToListAsync());
        Assert.Equal(["Old", "Unknown"], await Born(c => !(c.Birthdate.GetValueOrDefault().Year > 1990)).ToListAsync());

        // A variable: whether its member matches is decided when the query runs.
        var cutoff = new DateOnly(1999, 1, 1);
        var byCutoff = Born(c => (c.Birthdate ?? cutoff).Year > 1990);
        Assert.Equal(
            "SELECT LastName FROM Contact WHERE (((Birthdate != null) AND (CALENDAR_YEAR(Birthdate) > 1990)) OR ((Birthdate = null) AND :cutoff)) ORDER BY LastName ASC",
            byCutoff.ToQueryString().Split(Environment.NewLine)[^1]);
        Assert.Equal(["Orphan", "Unknown", "Young"], await byCutoff.ToListAsync());
        Assert.Equal(["Old"], await Born(c => !((c.Birthdate ?? cutoff).Year > 1990)).ToListAsync());
        Assert.Equal(["Old", "Orphan", "Unknown"], await Born(c => c.Birthdate.GetValueOrDefault(cutoff).Month == 1 || c.Birthdate.GetValueOrDefault(cutoff).Day == 1).ToListAsync());
        cutoff = new DateOnly(1970, 6, 1);
        Assert.Equal(["Orphan", "Young"], await Born(c => (c.Birthdate ?? cutoff).Year > 1990).ToListAsync());
        Assert.Equal(["Old", "Unknown"], await Born(c => 1990 >= (c.Birthdate ?? cutoff).Year).ToListAsync());

        // Regression: a nullable fallback's member was read when the query was translated or run, throwing for a null
        // fallback ("Nullable object must have a value") whatever the rows. A null fallback now leaves the null fields
        // compared as their member is (not > 1990, != 1995), as .Value of a nullable field is in a condition.
        DateOnly? maybe = null;
        Assert.Equal(["Orphan", "Young"], await Born(c => (c.Birthdate ?? maybe).Value.Year > 1990).ToListAsync());
        Assert.Equal(["Old", "Orphan", "Unknown"], await Born(c => (c.Birthdate ?? maybe).Value.Year != 1995).ToListAsync());
        Assert.Equal(["Old", "Orphan", "Unknown"], await Born(c => (c.Birthdate ?? (DateOnly?)null).Value.Year != 1995).ToListAsync());
        maybe = new DateOnly(1999, 1, 1);
        Assert.Equal(["Orphan", "Unknown", "Young"], await Born(c => (c.Birthdate ?? maybe).Value.Year > 1990).ToListAsync());

        // Regression: a member of a value type compared with null (never true in C#) was sent as CALENDAR_YEAR(...) = null.
        var never = Born(c => (int?)(c.Birthdate ?? cutoff).Year == null);
        Assert.DoesNotContain("CALENDAR_YEAR", never.ToQueryString());
        Assert.Empty(await never.ToListAsync());
        Assert.Equal(4, (await Born(c => (int?)(c.Birthdate ?? cutoff).Year != null).ToListAsync()).Count);

        // Date/times: their date functions, and a fallback's parts as LINQ reads them.
        var june = Born(c => c.ReviewedAt.GetValueOrDefault().Month == 6);
        Assert.Equal("SELECT LastName FROM Contact WHERE (CALENDAR_MONTH(Reviewed_At__c) = 6) ORDER BY LastName ASC", june.ToQueryString());
        Assert.Equal(["Young"], await june.ToListAsync());
        var reviewed = new DateTime(2026, 1, 1, 18, 0, 0, DateTimeKind.Utc);
        Assert.Equal(["Old", "Orphan", "Unknown"], await Born(c => (c.ReviewedAt ?? reviewed).Date == new DateTime(2026, 1, 1)).ToListAsync());
        Assert.Equal(["Orphan", "Unknown"], await Born(c => (c.ReviewedAt ?? reviewed).Hour > 12).ToListAsync());

        // In a child subquery and a semi-join. (Not merged with another read of the children: the client doesn't evaluate
        // date functions, as for c.Birthdate.Value.Year.)
        cutoff = new DateOnly(1999, 1, 1);
        var children = context.Accounts.OrderBy(a => a.Name).Select(a => a.Contacts.Count(c => c.Birthdate.GetValueOrDefault(cutoff).Year > 1990));
        Assert.Equal([1, 1, 0], await children.ToListAsync());
        Assert.Contains("only once", (await Assert.ThrowsAsync<InvalidOperationException>(() => context.Accounts
            .Select(a => new { After = a.Contacts.Count(c => (c.Birthdate ?? cutoff).Year > 1990), All = a.Contacts.Count() }).ToListAsync())).Message);
        var semi = context.Accounts.Where(a => a.Contacts.Any(c => c.Birthdate.GetValueOrDefault().Year < 1900)).Select(a => a.Name);
        Assert.Equal("SELECT Name FROM Account WHERE Id IN (SELECT AccountId FROM Contact WHERE ((CALENDAR_YEAR(Birthdate) < 1900) OR (Birthdate = null)))", semi.ToQueryString());
        Assert.Equal(["Big"], await semi.ToListAsync());

        // Projected: computed from the field read.
        Assert.Equal([1980, 2001, 1999, 1995], await context.Contacts.OrderBy(c => c.LastName).Select(c => c.Birthdate.GetValueOrDefault(cutoff).Year).ToListAsync());
    }

    [Fact]
    public void GetValueOrDefault_where_SOQL_has_no_fallback_fails_translation()
    {
        using var context = CreateContext();

        // ORDER BY and GROUP BY can't replace a null with a value (an ordering is sorted on the client, when nothing pages it:
        // SalesforceCoalesceOrderingTests).
        Assert.Contains("can't follow", Assert.Throws<InvalidOperationException>(() => context.Opportunities.OrderBy(o => o.Amount.GetValueOrDefault()).Take(2).ToQueryString()).Message);
        Assert.Throws<InvalidOperationException>(() => context.Opportunities.GroupBy(o => o.Amount.GetValueOrDefault()).Select(g => g.Key).ToQueryString());

        // A member of a coalesce SOQL has no function for, in an ordering or a group key; a fallback of another field, a
        // date literal.
        var member = Assert.Throws<InvalidOperationException>(() => context.Contacts.Where(c => c.Birthdate.GetValueOrDefault().DayOfWeek == DayOfWeek.Monday).ToQueryString());
        Assert.Contains("a member of a ?? of a field", member.Message);
        Assert.Contains("Year, Month, Day", member.Message);
        Assert.Contains("the provider sends as SOQL date functions", member.Message);
        var ordered = Assert.Throws<InvalidOperationException>(() => context.Contacts.OrderBy(c => c.Birthdate.GetValueOrDefault().Year).ToQueryString());
        Assert.Contains("can't order by a member of a ??", ordered.Message);
        Assert.Contains("Order by the ?? itself", ordered.Message);
        Assert.Contains("AsEnumerable()", ordered.Message);
        // Months of different dates interleave: ordering by the ?? isn't ordering by its month.
        var byMonth = Assert.Throws<InvalidOperationException>(() => context.Contacts.OrderBy(c => c.Birthdate.GetValueOrDefault().Month).ToQueryString());
        Assert.Contains("can't order by a member of a ??", byMonth.Message);
        Assert.DoesNotContain("Order by the ?? itself", byMonth.Message);
        var grouped = Assert.Throws<InvalidOperationException>(() => context.Contacts.GroupBy(c => c.Birthdate.GetValueOrDefault().Year).Select(g => new { g.Key, Count = g.Count() }).ToQueryString());
        Assert.Contains("can't group by a ?? of a field, or a member of one", grouped.Message);
        Assert.Contains("can't group by a ?? of a field", Assert.Throws<InvalidOperationException>(() => context.Opportunities.GroupBy(o => o.Amount ?? 5).Select(g => g.Key).ToQueryString()).Message);
        var otherYear = Assert.Throws<InvalidOperationException>(() => context.Contacts.Where(c => c.Birthdate.GetValueOrDefault().Year > c.Account!.NumberOfEmployees).ToQueryString());
        Assert.Contains("compared with a value", otherYear.Message);
        var otherField = Assert.Throws<InvalidOperationException>(() => context.Opportunities.Where(o => o.Amount.GetValueOrDefault(o.Probability!.Value) > 1m).ToQueryString());
        Assert.Contains("no fallback for a null field", otherField.Message);
        Assert.Contains("GetValueOrDefault()", otherField.Message);
        var literal = Assert.Throws<InvalidOperationException>(() => context.Contacts.Where(c => c.ReviewedAt.GetValueOrDefault() < EF.Functions.DateLiteral("TODAY")).ToQueryString());
        Assert.Contains("date literal", literal.Message);
        Assert.DoesNotContain("couldn't be evaluated", literal.Message);

        // A text range of a ??: Salesforce orders text by its own collation, so whether the fallback matches isn't known.
        var error = Assert.Throws<InvalidOperationException>(() => context.Accounts.Where(a => string.Compare(a.Name ?? "M", "B") < 0).ToQueryString());
        Assert.Contains("??", error.Message);
    }

    [Fact]
    public async Task Value_in_orderings_and_projections_is_the_field()
    {
        Seed();
        await using var context = CreateContext();

        var ordered = context.Opportunities.OrderBy(o => o.Amount!.Value).ThenByDescending(o => o.CloseDate!.Value).Select(o => o.Name);
        Assert.Equal("SELECT Name FROM Opportunity ORDER BY Amount ASC, CloseDate DESC NULLS LAST", ordered.ToQueryString());
        Assert.Equal(["c", "a", "b", "d"], await ordered.ToListAsync());
        var byParent = context.Opportunities.OrderByDescending(o => o.Account!.AnnualRevenue!.Value).ThenBy(o => o.Name).Select(o => o.Name);
        Assert.Equal("SELECT Name FROM Opportunity ORDER BY Account.AnnualRevenue DESC NULLS LAST, Name ASC", byParent.ToQueryString());
        Assert.Equal(["c", "d", "a", "b"], await byParent.ToListAsync());

        var values = context.Opportunities.Where(o => o.Amount != null).OrderBy(o => o.Name).Select(o => new { o.Name, Amount = o.Amount!.Value, Stage = o.Stage!.Value, Tier = o.Tier!.Value });
        Assert.Equal("SELECT Amount, Name, StageName, Tier__c FROM Opportunity WHERE (Amount != null) ORDER BY Name ASC", values.ToQueryString());
        Assert.Equal([("a", 1m, Stage.Prospecting, Stage.Closed), ("b", 20m, Stage.Closed, Stage.Prospecting), ("d", 300m, Stage.Prospecting, Stage.Qualification)],
            (await values.ToListAsync()).Select(v => (v.Name, v.Amount, v.Stage, v.Tier)));
        Assert.Equal([500m, 500m], await context.Contacts.Where(c => c.Account!.Name == "Acme").Select(c => c.Account!.AnnualRevenue!.Value).ToListAsync());

        // Projected, a null's Value throws, as in LINQ.
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Opportunities.Select(o => o.Amount!.Value).ToListAsync());
        Assert.Contains("null", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Value_in_groupings_and_aggregates_is_the_field()
    {
        Seed();
        await using var context = CreateContext();

        var byStage = context.Opportunities.Where(o => o.Stage != null).GroupBy(o => o.Stage!.Value).Select(g => new { g.Key, Sum = g.Sum(o => o.Amount!.Value) });
        Assert.Equal("SELECT StageName g0, SUM(Amount) a1 FROM Opportunity WHERE (StageName != null) GROUP BY StageName", byStage.ToQueryString());
        Assert.Equal([(Stage.Closed, 20m), (Stage.Prospecting, 301m)], (await byStage.ToListAsync()).Select(g => (g.Key, g.Sum)).OrderBy(g => g.Key.ToString()));

        var having = context.Opportunities.GroupBy(o => o.AccountId).Where(g => g.Sum(o => o.Amount!.Value) > 100m).Select(g => new { g.Key, Count = g.Count() });
        Assert.Equal("SELECT AccountId g0, COUNT(Id) a1, SUM(Amount) a2 FROM Opportunity GROUP BY AccountId HAVING (SUM(Amount) > 100)", having.ToQueryString());
        Assert.Equal(2, Assert.Single(await having.ToListAsync()).Count);

        var byYear = context.Contacts.Where(c => c.Birthdate != null).GroupBy(c => c.Birthdate!.Value.Year).Select(g => new { g.Key, Count = g.Count() });
        Assert.Equal("SELECT CALENDAR_YEAR(Birthdate) g0, COUNT(Id) a1 FROM Contact WHERE (Birthdate != null) GROUP BY CALENDAR_YEAR(Birthdate)", byYear.ToQueryString());
        Assert.Equal([(1980, 1), (1995, 1), (2001, 1)], (await byYear.ToListAsync()).Select(g => (g.Key, g.Count)).OrderBy(g => g.Key));

        // SUM leaves the nulls out.
        Assert.Equal(321m, await context.Opportunities.SumAsync(o => o.Amount!.Value));
        Assert.Equal(300m, await context.Opportunities.MaxAsync(o => o.Amount!.Value));

        // Groups returned and filtered on the client.
        var groups = await context.Opportunities.Where(o => o.Stage != null).GroupBy(o => o.Stage!.Value).Where(g => g.Max(o => o.Amount!.Value) > 100m).ToListAsync();
        Assert.Equal(Stage.Prospecting, Assert.Single(groups).Key);
    }

    [Fact]
    public async Task Value_in_child_subqueries_is_the_field()
    {
        Seed();
        await using var context = CreateContext();

        var born = context.Accounts.OrderBy(a => a.Name)
            .Select(a => new { a.Name, Contacts = a.Contacts.Where(c => c.Birthdate!.Value.Year > 1990).OrderBy(c => c.Birthdate!.Value).Select(c => c.LastName).ToList() });
        Assert.Equal("SELECT Name, (SELECT LastName FROM Contacts WHERE (CALENDAR_YEAR(Birthdate) > 1990) ORDER BY Birthdate ASC) FROM Account ORDER BY Name ASC",
            born.ToQueryString());
        Assert.Equal([("Acme", "Young"), ("Big", ""), ("Blank", "")], (await born.ToListAsync()).Select(a => (a.Name, string.Join(",", a.Contacts))));

        var calls = context.Accounts.OrderBy(a => a.Name).Select(a => a.Contacts.Count(c => c.DoNotCall!.Value));
        Assert.Equal([1, 0, 0], await calls.ToListAsync());

        // A parameter's fallback, decided when the query runs, in the merged children's client filter too.
        var cutoff = new DateOnly(1990, 1, 1);
        Assert.Equal([(1, 2), (1, 1), (0, 0)], (await context.Accounts.OrderBy(a => a.Name)
            .Select(a => new { Before = a.Contacts.Count(c => c.Birthdate.GetValueOrDefault(cutoff) <= cutoff), All = a.Contacts.Count() }).ToListAsync()).Select(a => (a.Before, a.All)));

        var withBirthdates = context.Accounts.Where(a => a.Contacts.Any(c => c.Birthdate.HasValue)).Select(a => a.Name);
        Assert.Equal("SELECT Name FROM Account WHERE Id IN (SELECT AccountId FROM Contact WHERE (Birthdate != null))", withBirthdates.ToQueryString());
        Assert.Equal(["Acme"], await withBirthdates.ToListAsync());
    }

    [Fact]
    public async Task Value_in_ExecuteUpdate_and_DefaultIfEmpty_conditions_is_the_field()
    {
        Seed();
        await using var context = CreateContext();

        Assert.Equal(3, await context.Opportunities.Where(o => o.Amount!.Value > 0m).ExecuteUpdateAsync(s => s.SetProperty(o => o.Probability, o => o.Amount!.Value / 1000m)));
        Assert.Equal([0.001m, 0.02m, null, 0.3m], _org.Records("Opportunity").OrderBy(r => r["Name"]).Select(r => r.TryGetValue("Probability", out var p) && p != null ? Convert.ToDecimal(p) : (decimal?)null));

        // The default row of no rows: its fields are null.
        var none = context.Opportunities.Where(o => o.Name == "none").DefaultIfEmpty().Where(o => !(o!.Amount!.Value > 5m)).Select(o => o!.Name);
        Assert.Equal([null], await none.ToListAsync());
        var limit = 10m;
        var fallback = 50m;
        Assert.Equal([null], await context.Opportunities.Where(o => o.Name == "none").DefaultIfEmpty().Where(o => o!.Amount.GetValueOrDefault(fallback) > limit).Select(o => o!.Name).ToListAsync());
        fallback = 5m;
        Assert.Empty(await context.Opportunities.Where(o => o.Name == "none").DefaultIfEmpty().Where(o => o!.Amount.GetValueOrDefault(fallback) > limit).Select(o => o!.Name).ToListAsync());
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
        public DbSet<Contact> Contacts => Set<Contact>();
        public DbSet<Opportunity> Opportunities => Set<Opportunity>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Opportunity>(b =>
            {
                b.Property(o => o.Stage).HasSalesforceFieldName("StageName");
                // A number field holding the enum's value.
                b.Property(o => o.Tier).HasSalesforceFieldName("Tier__c").HasConversion<int?>();
            });
            modelBuilder.Entity<Contact>().Property(c => c.ReviewedAt).HasSalesforceFieldName("Reviewed_At__c");
        }
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string Name { get; set; } = null!;
        public decimal? AnnualRevenue { get; set; }
        public int? NumberOfEmployees { get; set; }
        public string? Industry { get; set; }
        public List<Contact> Contacts { get; set; } = [];
    }

    private class Contact
    {
        public string Id { get; set; } = null!;
        public string LastName { get; set; } = null!;
        public DateOnly? Birthdate { get; set; }
        public bool? DoNotCall { get; set; }
        public DateTime? ReviewedAt { get; set; }
        public string? AccountId { get; set; }
        public Account? Account { get; set; }
    }

    private class Opportunity
    {
        public string Id { get; set; } = null!;
        public string Name { get; set; } = null!;
        public decimal? Amount { get; set; }
        public decimal? Probability { get; set; }
        public Stage? Stage { get; set; }
        public Stage? Tier { get; set; }
        public DateOnly? CloseDate { get; set; }
        public string? AccountId { get; set; }
        public Account? Account { get; set; }
    }

    private enum Stage
    {
        Prospecting,
        Qualification,
        Closed
    }
}
