using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sussman.EntityFrameworkCore.Salesforce.Testing;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>
/// <c>.DayOfWeek</c> of dates and date/times as SOQL's <c>DAY_IN_WEEK</c>, whose 1 (Sunday) to 7 (Saturday) are .NET's 0
/// to 6: the values compared with it are converted as they're sent, and the days it returns as they're read.
/// </summary>
public class SalesforceDayOfWeekTests
{
    private readonly InMemorySalesforceOrg _org = new();
    private readonly List<string> _log = [];
    private readonly List<Contact> _rows = [];

    public SalesforceDayOfWeekTests()
    {
        // 2030-06-02 is a Sunday. The visits are late in the day, in UTC.
        for (var i = 0; i < 8; i++)
        {
            Add($"c{i}", new DateOnly(2030, 6, 2).AddDays(i), new DateTime(2030, 6, 2, 23, 30, 0, DateTimeKind.Utc).AddDays(i));
        }

        Add("none", null, new DateTime(2030, 6, 5, 0, 0, 0, DateTimeKind.Utc));
    }

    private void Add(string name, DateOnly? birthdate, DateTime visited)
    {
        var id = _org.Add("Contact", new Dictionary<string, object?>
        {
            ["LastName"] = name, ["Birthdate"] = birthdate?.ToString("yyyy-MM-dd"), ["Visited__c"] = visited.ToString("yyyy-MM-dd'T'HH:mm:ss.fff+0000"),
            ["Meeting_Day__c"] = birthdate?.DayOfWeek.ToString()
        });
        _rows.Add(new Contact { Id = id, LastName = name, Birthdate = birthdate, Visited = visited, MeetingDay = birthdate?.DayOfWeek });
    }

    private CrmContext CreateContext()
        => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforceInMemory(_org).EnableSensitiveDataLogging().LogTo(_log.Add, LogLevel.Information).Options);

    /// <summary>The condition's rows are LINQ's (<paramref name="linq"/> when a null field would throw there), with <paramref name="where"/> sent.</summary>
    private async Task AssertRows(Expression<Func<Contact, bool>> condition, string where, Func<Contact, bool>? linq = null)
    {
        await using var context = CreateContext();
        _log.Clear();
        var actual = await context.Contacts.Where(condition).Select(c => c.LastName).ToListAsync();
        Assert.Contains($"WHERE {where}", _log.Single(l => l.Contains("SELECT")).ReplaceLineEndings("\n").Split('\n').Single(l => l.Contains("SELECT")).TrimEnd() + "\n");
        Assert.Equal(_rows.Where(linq ?? condition.Compile()).Select(c => c.LastName), actual);
    }

    [Theory]
    [InlineData(DayOfWeek.Sunday, 1)]
    [InlineData(DayOfWeek.Monday, 2)]
    [InlineData(DayOfWeek.Tuesday, 3)]
    [InlineData(DayOfWeek.Wednesday, 4)]
    [InlineData(DayOfWeek.Thursday, 5)]
    [InlineData(DayOfWeek.Friday, 6)]
    [InlineData(DayOfWeek.Saturday, 7)]
    public async Task Each_day_is_SOQL_s_number_of_it(DayOfWeek day, int number)
    {
        await AssertRows(c => c.Visited.DayOfWeek == day, $"(DAY_IN_WEEK(Visited__c) = {number})\n");
        await AssertRows(c => c.Birthdate!.Value.DayOfWeek == day, $"(DAY_IN_WEEK(Birthdate) = {number})\n", c => c.Birthdate?.DayOfWeek == day);
    }

    [Fact]
    public async Task Comparisons_with_constants_and_variables()
    {
        await AssertRows(c => c.Visited.DayOfWeek == DayOfWeek.Monday, "(DAY_IN_WEEK(Visited__c) = 2)\n");
        await AssertRows(c => c.Visited.DayOfWeek != DayOfWeek.Sunday, "(DAY_IN_WEEK(Visited__c) != 1)\n");
        await AssertRows(c => c.Visited.DayOfWeek >= DayOfWeek.Friday, "(DAY_IN_WEEK(Visited__c) >= 6)\n");
        await AssertRows(c => c.Visited.DayOfWeek.Equals(DayOfWeek.Monday), "(DAY_IN_WEEK(Visited__c) = 2)\n");

        // The value on the left, cast to a number, computed.
        var day = DayOfWeek.Tuesday;
        var number = 3;
        await AssertRows(c => DayOfWeek.Tuesday > c.Visited.DayOfWeek, "(DAY_IN_WEEK(Visited__c) < 3)\n");
        await AssertRows(c => day >= c.Visited.DayOfWeek, "(DAY_IN_WEEK(Visited__c) <= 3)\n");
        await AssertRows(c => (int)c.Visited.DayOfWeek == 6, "(DAY_IN_WEEK(Visited__c) = 7)\n");
        await AssertRows(c => (int)c.Visited.DayOfWeek < number, "(DAY_IN_WEEK(Visited__c) < 4)\n");
        await AssertRows(c => (int)c.Visited.DayOfWeek == number + 1, "(DAY_IN_WEEK(Visited__c) = 5)\n");
        await AssertRows(c => (long)c.Visited.DayOfWeek == 2L, "(DAY_IN_WEEK(Visited__c) = 3)\n");
        await AssertRows(c => (double)c.Visited.DayOfWeek > 4.0, "(DAY_IN_WEEK(Visited__c) > 5)\n");

        // A day that isn't one matches nothing.
        await AssertRows(c => (int)c.Visited.DayOfWeek == 7, "(DAY_IN_WEEK(Visited__c) = 8)\n");
    }

    [Fact]
    public async Task Lists_of_days()
    {
        var weekend = new[] { DayOfWeek.Saturday, DayOfWeek.Sunday };
        var list = weekend.ToList();
        var numbers = new List<int> { 1, 2 };
        await AssertRows(c => weekend.Contains(c.Visited.DayOfWeek), "DAY_IN_WEEK(Visited__c) IN (7, 1)\n");
        await AssertRows(c => !list.Contains(c.Visited.DayOfWeek), "(NOT DAY_IN_WEEK(Visited__c) IN (7, 1))\n");
        await AssertRows(c => new[] { DayOfWeek.Monday, DayOfWeek.Friday }.Contains(c.Visited.DayOfWeek), "DAY_IN_WEEK(Visited__c) IN (2, 6)\n");
        await AssertRows(c => new[] { DayOfWeek.Monday, list[0] }.Contains(c.Visited.DayOfWeek), "DAY_IN_WEEK(Visited__c) IN (2, 7)\n");
        await AssertRows(c => numbers.Contains((int)c.Visited.DayOfWeek), "DAY_IN_WEEK(Visited__c) IN (2, 3)\n");
        await AssertRows(c => list.Contains(c.Birthdate!.Value.DayOfWeek), "DAY_IN_WEEK(Birthdate) IN (7, 1)\n",
            c => c.Birthdate != null && list.Contains(c.Birthdate.Value.DayOfWeek));

        // The other parts of dates too.
        var years = new[] { 2029, 2030 };
        await AssertRows(c => !years.Contains(c.Visited.Year), "(NOT CALENDAR_YEAR(Visited__c) IN (2029, 2030))\n");
        var dates = new[] { new DateTime(2030, 6, 3), new DateTime(2030, 6, 5) };
        await AssertRows(c => dates.Contains(c.Visited.Date), "DAY_ONLY(Visited__c) IN (2030-06-03, 2030-06-05)\n");
    }

    [Fact]
    public async Task A_null_in_a_list_is_compared_apart()
    {
        // DAY_ONLY(...) IN (2030-06-02, null) finds only the nulls in an org, and HOUR_IN_DAY(...) IN (10, null) fails.
        var days = new DayOfWeek?[] { DayOfWeek.Monday, null };
        var years = new List<int?> { null };
        await AssertRows(c => days.Contains(c.Birthdate!.Value.DayOfWeek), "(DAY_IN_WEEK(Birthdate) IN (2) OR DAY_IN_WEEK(Birthdate) = null)\n",
            c => days.Contains(c.Birthdate?.DayOfWeek));
        await AssertRows(c => !days.Contains(c.Birthdate!.Value.DayOfWeek), "(NOT (DAY_IN_WEEK(Birthdate) IN (2) OR DAY_IN_WEEK(Birthdate) = null))\n",
            c => !days.Contains(c.Birthdate?.DayOfWeek));
        await AssertRows(c => new int?[] { 2030, null }.Contains(c.Birthdate!.Value.Year), "(CALENDAR_YEAR(Birthdate) IN (2030) OR CALENDAR_YEAR(Birthdate) = null)\n",
            c => true);
        await AssertRows(c => years.Contains(c.Birthdate!.Value.Year), "(CALENDAR_YEAR(Birthdate) = null)\n", c => c.Birthdate == null);
        await AssertRows(c => c.LastName != "c1" && days.Contains(c.Birthdate!.Value.DayOfWeek),
            "((LastName != 'c1') AND (DAY_IN_WEEK(Birthdate) IN (2) OR DAY_IN_WEEK(Birthdate) = null))\n",
            c => c.LastName != "c1" && days.Contains(c.Birthdate?.DayOfWeek));
    }

    [Fact]
    public async Task A_date_never_equals_a_value_with_a_time()
    {
        var midnight = new DateTime(2030, 6, 4);
        var morning = new DateTime(2030, 6, 4, 10, 0, 0);
        var mixed = new[] { morning, new DateTime(2030, 6, 6) };
        var times = new List<DateTime> { morning };
        await AssertRows(c => mixed.Contains(c.Visited.Date), "DAY_ONLY(Visited__c) IN (2030-06-06)\n");
        await AssertRows(c => !mixed.Contains(c.Visited.Date), "(NOT DAY_ONLY(Visited__c) IN (2030-06-06))\n");
        await AssertRows(c => times.Contains(c.Visited.Date), "(Id = null)\n");
        await AssertRows(c => !times.Contains(c.Visited.Date), "(NOT (Id = null))\n");
        await AssertRows(c => new[] { morning, midnight }.Contains(c.Visited.Date), "DAY_ONLY(Visited__c) IN (2030-06-04)\n");
        await AssertRows(c => new[] { new DateTime(2030, 6, 4, 10, 0, 0), new DateTime(2030, 6, 5) }.Contains(c.Visited.Date), "DAY_ONLY(Visited__c) IN (2030-06-05)\n");

        await AssertRows(c => c.Visited.Date == morning, "(Id = null)\n");
        await AssertRows(c => c.Visited.Date != morning, "(Id != null)\n");
        await AssertRows(c => !(c.Visited.Date == morning), "(NOT (Id = null))\n");
        await AssertRows(c => c.Visited.Date == new DateTime(2030, 6, 4, 10, 0, 0), "(Id = null)\n");
        await AssertRows(c => c.Visited.Date < morning, "(DAY_ONLY(Visited__c) <= 2030-06-04)\n");
        await AssertRows(c => c.Visited.Date <= morning, "(DAY_ONLY(Visited__c) <= 2030-06-04)\n");
        await AssertRows(c => c.Visited.Date > morning, "(DAY_ONLY(Visited__c) > 2030-06-04)\n");
        await AssertRows(c => c.Visited.Date >= morning, "(DAY_ONLY(Visited__c) > 2030-06-04)\n");
        await AssertRows(c => morning > c.Visited.Date, "(DAY_ONLY(Visited__c) <= 2030-06-04)\n");

        // Without a time, as before.
        await AssertRows(c => c.Visited.Date == midnight, "(DAY_ONLY(Visited__c) = 2030-06-04)\n");
        await AssertRows(c => c.Visited.Date < midnight, "(DAY_ONLY(Visited__c) < 2030-06-04)\n");
        await AssertRows(c => c.Visited.Date >= midnight, "(DAY_ONLY(Visited__c) >= 2030-06-04)\n");
    }

    [Fact]
    public async Task A_null_group_key_isn_t_read_as_Sunday_or_midnight()
    {
        await using var context = CreateContext();

        var days = context.Contacts.GroupBy(c => c.Birthdate!.Value.DayOfWeek).Select(g => new { g.Key, Count = g.Count() });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => days.ToListAsync());
        Assert.Contains("DAY_IN_WEEK(Birthdate) is null", error.Message);
        Assert.Contains("GroupBy(c => (DayOfWeek?)c.Birthdate.Value.DayOfWeek)", error.Message);

        // Without null dates it's read; and with them, as nullable.
        Assert.Equal(7, (await context.Contacts.Where(c => c.Birthdate != null).GroupBy(c => c.Birthdate!.Value.DayOfWeek).Select(g => g.Key).ToListAsync()).Count);
        Assert.Contains(null, await context.Contacts.GroupBy(c => (DayOfWeek?)c.Birthdate!.Value.DayOfWeek).Select(g => g.Key).ToListAsync());

        // The subtotal rows of ROLLUP; the year, whose default isn't a year of the data, still reads as it.
        error = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Contacts
            .GroupBy(c => EF.Functions.Rollup(new { c.Visited.DayOfWeek })).Select(g => new { g.Key.DayOfWeek, Count = g.Count() }).ToListAsync());
        Assert.Contains("subtotal of ROLLUP or CUBE", error.Message);
        error = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Contacts
            .GroupBy(c => EF.Functions.Rollup(new { c.Visited.Hour })).Select(g => new { g.Key.Hour, Count = g.Count() }).ToListAsync());
        Assert.Contains("HOUR_IN_DAY(Visited__c) is null", error.Message);
        Assert.Contains("(int?)", error.Message);
        Assert.Contains(0, await context.Contacts.GroupBy(c => EF.Functions.Rollup(new { c.Visited.Year })).Select(g => g.Key.Year).ToListAsync());
    }

    [Fact]
    public async Task Null_dates_have_no_day()
    {
        // As a comparison of any null: out of = and the ranges, in != and the negations.
        await AssertRows(c => c.Birthdate!.Value.DayOfWeek < DayOfWeek.Wednesday, "(DAY_IN_WEEK(Birthdate) < 4)\n", c => c.Birthdate?.DayOfWeek < DayOfWeek.Wednesday);
        await AssertRows(c => c.Birthdate!.Value.DayOfWeek != DayOfWeek.Monday, "(DAY_IN_WEEK(Birthdate) != 2)\n", c => c.Birthdate?.DayOfWeek != DayOfWeek.Monday);
        await AssertRows(c => !(c.Birthdate!.Value.DayOfWeek < DayOfWeek.Wednesday), "((DAY_IN_WEEK(Birthdate) >= 4) OR (Birthdate = null))\n",
            c => !(c.Birthdate?.DayOfWeek < DayOfWeek.Wednesday));
    }

    [Fact]
    public async Task Members_of_a_coalesce()
    {
        // default(DateOnly) is a Monday.
        await AssertRows(c => c.Birthdate.GetValueOrDefault().DayOfWeek == DayOfWeek.Monday, "((DAY_IN_WEEK(Birthdate) = 2) OR (Birthdate = null))\n");
        await AssertRows(c => c.Birthdate.GetValueOrDefault().DayOfWeek == DayOfWeek.Friday, "(DAY_IN_WEEK(Birthdate) = 6)\n");
        await AssertRows(c => (int)(c.Birthdate ?? new DateOnly(2030, 6, 8)).DayOfWeek > 4, "((DAY_IN_WEEK(Birthdate) > 5) OR (Birthdate = null))\n");
        var saturday = new DateOnly(2030, 6, 8);
        var day = DayOfWeek.Saturday;
        await AssertRows(c => (c.Birthdate ?? saturday).DayOfWeek == day, "(((Birthdate != null) AND (DAY_IN_WEEK(Birthdate) = 7)) OR ((Birthdate = null) AND (Id != null)))\n");
        await AssertRows(c => DayOfWeek.Monday == (c.Birthdate ?? saturday).DayOfWeek, "(((Birthdate != null) AND (DAY_IN_WEEK(Birthdate) = 2)) OR ((Birthdate = null) AND (Id = null)))\n");
    }

    [Fact]
    public async Task Group_keys_are_read_as_days()
    {
        await using var context = CreateContext();

        var byDay = context.Contacts.GroupBy(c => c.Visited.DayOfWeek).Select(g => new { g.Key, Count = g.Count() }).OrderBy(x => x.Key);
        Assert.Equal("SELECT DAY_IN_WEEK(Visited__c) g0, COUNT(Id) a1 FROM Contact GROUP BY DAY_IN_WEEK(Visited__c) ORDER BY DAY_IN_WEEK(Visited__c) ASC", byDay.ToQueryString());
        Assert.Equal(_rows.GroupBy(c => c.Visited.DayOfWeek).Select(g => new { g.Key, Count = g.Count() }).OrderBy(x => x.Key), await byDay.ToListAsync());

        // Cast, with other keys, a nullable date's (the null group), and filtered groups.
        Assert.Equal(_rows.GroupBy(c => (int)c.Visited.DayOfWeek).Select(g => g.Key).Order(),
            (await context.Contacts.GroupBy(c => (int)c.Visited.DayOfWeek).Select(g => g.Key).ToListAsync()).Order());
        Assert.Equal(_rows.GroupBy(c => new { c.Visited.Year, c.Visited.DayOfWeek }).Select(g => (g.Key.Year, g.Key.DayOfWeek, g.Count())).Order(),
            (await context.Contacts.GroupBy(c => new { c.Visited.Year, c.Visited.DayOfWeek }).Select(g => new { g.Key.Year, g.Key.DayOfWeek, Count = g.Count() }).ToListAsync())
            .Select(x => (x.Year, x.DayOfWeek, x.Count)).Order());
        Assert.Equal(_rows.GroupBy(c => c.Birthdate?.DayOfWeek).Select(g => g.Key).Order(),
            (await context.Contacts.GroupBy(c => (DayOfWeek?)c.Birthdate!.Value.DayOfWeek).Select(g => g.Key).ToListAsync()).Order());
        var sundays = context.Contacts.GroupBy(c => c.Visited.DayOfWeek).Where(g => g.Key == DayOfWeek.Sunday && g.Count() > 1).Select(g => new { g.Key, Count = g.Count() });
        Assert.Equal(new { Key = DayOfWeek.Sunday, Count = 2 }, await sundays.SingleAsync());

        // With a conditional aggregate, joined by the day.
        Assert.Equal(_rows.GroupBy(c => c.Visited.DayOfWeek).Select(g => new { g.Key, Dated = g.Count(c => c.Birthdate != null) }).OrderBy(x => x.Key),
            await context.Contacts.GroupBy(c => c.Visited.DayOfWeek).Select(g => new { g.Key, Dated = g.Count(c => c.Birthdate != null) }).OrderBy(x => x.Key).ToListAsync());
    }

    [Fact]
    public async Task Projected_from_a_row_it_s_computed_from_the_field()
    {
        await using var context = CreateContext();

        Assert.Equal(_rows.Select(c => c.Visited.DayOfWeek), await context.Contacts.Select(c => c.Visited.DayOfWeek).ToListAsync());
    }

    [Fact]
    public async Task The_user_s_time_zone_is_taken_with_ConvertTimezone()
    {
        await using var context = CreateContext();

        Assert.EndsWith("WHERE (DAY_IN_WEEK(convertTimezone(Visited__c)) = 2)",
            context.Contacts.Where(c => EF.Functions.ConvertTimezone(c.Visited).DayOfWeek == DayOfWeek.Monday).ToQueryString());
    }

    [Fact]
    public async Task A_picklist_mapped_to_the_enum_keeps_its_names()
    {
        await using var context = CreateContext();
        var days = new[] { DayOfWeek.Monday };

        await AssertRows(c => c.MeetingDay == DayOfWeek.Monday, "(Meeting_Day__c = 'Monday')\n");
        await AssertRows(c => days.Contains(c.MeetingDay!.Value), "Meeting_Day__c IN ('Monday')\n", c => c.MeetingDay == DayOfWeek.Monday);
        Assert.Equal(_rows.GroupBy(c => c.MeetingDay).Select(g => g.Key).Order(),
            (await context.Contacts.GroupBy(c => c.MeetingDay).Select(g => g.Key).ToListAsync()).Order());
        Assert.Equal(DayOfWeek.Monday, (await context.Contacts.Where(c => c.MeetingDay == DayOfWeek.Monday).GroupBy(c => c.MeetingDay)
            .Select(g => new { g.Key, Last = g.Max(c => c.MeetingDay) }).SingleAsync()).Last);
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Contact> Contacts => Set<Contact>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Contact>(b =>
            {
                b.Property(c => c.Visited).HasSalesforceFieldName("Visited__c");
                b.Property(c => c.MeetingDay).HasSalesforceFieldName("Meeting_Day__c");
            });
    }

    private class Contact
    {
        public string Id { get; set; } = null!;
        public string LastName { get; set; } = null!;
        public DateOnly? Birthdate { get; set; }
        public DateTime Visited { get; set; }
        public DayOfWeek? MeetingDay { get; set; }
    }
}
