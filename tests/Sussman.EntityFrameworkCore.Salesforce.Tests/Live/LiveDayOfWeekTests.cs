using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sussman.Salesforce;
using Sussman.Salesforce.Rest;
#if !NET11_0_OR_GREATER
using Xunit.Abstractions; // xunit v3 (EF Core 11) has ITestOutputHelper in Xunit
#endif

namespace Sussman.EntityFrameworkCore.Salesforce.Tests.Live;

/// <summary>
/// <c>.DayOfWeek</c> as <c>DAY_IN_WEEK</c> against an org: 1 is Sunday and 7 Saturday, of a date/time in UTC, and a null
/// date's is a null (out of <c>=</c>, <c>IN</c> and the ranges, in <c>!=</c>); and the provider's conditions and group keys
/// return what LINQ returns over the same contacts, which the test creates and deletes.
/// </summary>
[Trait("Category", "Live")]
public class LiveDayOfWeekTests(ITestOutputHelper output)
{
    [LiveFact]
    public async Task Days_of_the_week_match_LINQ()
    {
        var run = LiveSettings.RecordPrefix + "dow-" + Guid.NewGuid().ToString("N")[..10];
        await using var services = LiveSettings.CreateServices();
        var client = services.GetRequiredService<ISalesforceClient>();
        var account = await client.CreateAsync("Account", new Dictionary<string, object?> { ["Name"] = run + "-acct" });
        try
        {
            // 2030-06-02 is a Sunday: a contact for each day of the week, whose date/time is late or early that day in UTC.
            var sunday = new DateOnly(2030, 6, 2);
            Assert.Equal(DayOfWeek.Sunday, sunday.DayOfWeek);
            for (var i = 0; i < 8; i++)
            {
                await client.CreateAsync("Contact", new Dictionary<string, object?>
                {
                    ["LastName"] = $"{run}-{i}", ["AccountId"] = account,
                    ["Birthdate"] = i == 7 ? null : sunday.AddDays(i).AddYears(-40).ToString("yyyy-MM-dd"),
                    ["EmailBouncedDate"] = i == 7 ? null : sunday.AddDays(i).ToString("yyyy-MM-dd") + (i % 2 == 0 ? "T23:30:00Z" : "T00:30:00Z")
                });
            }

            async Task<List<string>> Names(string where)
                => (await client.ExecuteSoqlAsync($"SELECT LastName FROM Contact WHERE AccountId = '{account}' AND ({where}) ORDER BY LastName"))
                    .Records.Select(r => r.GetProperty("LastName").GetString()![(run.Length + 1)..]).ToList();
            for (var number = 1; number <= 7; number++)
            {
                Assert.Equal([$"{number - 1}"], await Names($"DAY_IN_WEEK(EmailBouncedDate) = {number}"));
            }

            Assert.Equal(["0", "6"], await Names("DAY_IN_WEEK(EmailBouncedDate) IN (1, 7)"));
            // The null: out of the ranges and IN, in != and NOT IN.
            Assert.Equal(["0", "1"], await Names("DAY_IN_WEEK(EmailBouncedDate) < 3"));
            Assert.Equal(["2", "3", "4", "5", "6"], await Names("NOT (DAY_IN_WEEK(EmailBouncedDate) < 3)"));
            Assert.Equal(["1", "2", "3", "4", "5", "6", "7"], await Names("DAY_IN_WEEK(EmailBouncedDate) != 1"));
            Assert.Equal(["1", "2", "3", "4", "5", "7"], await Names("NOT DAY_IN_WEEK(EmailBouncedDate) IN (1, 7)"));
            Assert.Equal([], await Names("DAY_IN_WEEK(EmailBouncedDate) = 8"));
            var fraction = await Assert.ThrowsAsync<SalesforceApiException>(() => Names("DAY_IN_WEEK(EmailBouncedDate) > 5.5"));
            Assert.Contains("must be of type integer", fraction.Message);

            await using var context = new DayContext(new DbContextOptionsBuilder<DayContext>()
                .UseSalesforce(LiveSettings.CreateConfig())
                .LogTo(output.WriteLine, LogLevel.Information)
                .Options);
            var mine = context.Contacts.Where(c => c.AccountId == account);
            var rows = await mine.AsNoTracking().ToListAsync();
            Assert.Equal(8, rows.Count);

            var weekend = new[] { DayOfWeek.Saturday, DayOfWeek.Sunday };
            var years = new[] { 1990, 2030 };
            var dates = new[] { new DateTime(2030, 6, 3), new DateTime(2030, 6, 5) };
            var friday = DayOfWeek.Friday;
            var cutoff = new DateOnly(2030, 6, 7);
            var failures = new List<string>();
            async Task Check(string name, Expression<Func<DayContact, bool>> condition, Func<DayContact, bool> linq)
            {
                var expected = rows.Where(linq).Select(c => c.LastName).Order().ToList();
                var actual = (await mine.Where(condition).Select(c => c.LastName).ToListAsync()).Order().ToList();
                if (!expected.SequenceEqual(actual))
                {
                    failures.Add($"{name}: expected [{string.Join(", ", expected)}], got [{string.Join(", ", actual)}]");
                }
            }

            foreach (var day in Enum.GetValues<DayOfWeek>())
            {
                await Check($"date {day}", c => c.Birthdate!.Value.DayOfWeek == day, c => c.Birthdate?.DayOfWeek == day);
                await Check($"date/time {day}", c => c.EmailBouncedDate!.Value.DayOfWeek == day, c => c.EmailBouncedDate?.DayOfWeek == day);
            }

            await Check("!= Monday", c => c.Birthdate!.Value.DayOfWeek != DayOfWeek.Monday, c => c.Birthdate?.DayOfWeek != DayOfWeek.Monday);
            await Check("friday <= day", c => friday <= c.EmailBouncedDate!.Value.DayOfWeek, c => friday <= c.EmailBouncedDate?.DayOfWeek);
            await Check("!(day < friday)", c => !(c.EmailBouncedDate!.Value.DayOfWeek < friday), c => !(c.EmailBouncedDate?.DayOfWeek < friday));
            await Check("(int)day > 3", c => (int)c.EmailBouncedDate!.Value.DayOfWeek > 3, c => (int?)c.EmailBouncedDate?.DayOfWeek > 3);
            await Check("weekend", c => weekend.Contains(c.EmailBouncedDate!.Value.DayOfWeek),
                c => c.EmailBouncedDate is { } d && weekend.Contains(d.DayOfWeek));
            await Check("!weekend", c => !weekend.Contains(c.EmailBouncedDate!.Value.DayOfWeek),
                c => !(c.EmailBouncedDate is { } d && weekend.Contains(d.DayOfWeek)));
            await Check("years", c => years.Contains(c.Birthdate!.Value.Year), c => c.Birthdate is { } d && years.Contains(d.Year));
            await Check("dates", c => dates.Contains(c.EmailBouncedDate!.Value.Date), c => c.EmailBouncedDate is { } d && dates.Contains(d.Date));

            // A null in the list, and values with a time (never the date of a date/time).
            var orNull = new int?[] { 1990, null };
            var daysOrNull = new DayOfWeek?[] { DayOfWeek.Monday, null };
            var datesOrNull = new DateTime?[] { new DateTime(2030, 6, 3), null };
            var hoursOrNull = new int?[] { 23, null };
            var morning = new DateTime(2030, 6, 4, 10, 0, 0);
            var mixed = new[] { morning, new DateTime(2030, 6, 6) };
            await Check("year or null", c => orNull.Contains(c.Birthdate!.Value.Year), c => orNull.Contains(c.Birthdate?.Year));
            await Check("day or null", c => daysOrNull.Contains(c.EmailBouncedDate!.Value.DayOfWeek), c => daysOrNull.Contains(c.EmailBouncedDate?.DayOfWeek));
            await Check("!(day or null)", c => !daysOrNull.Contains(c.EmailBouncedDate!.Value.DayOfWeek), c => !daysOrNull.Contains(c.EmailBouncedDate?.DayOfWeek));
            await Check("date or null", c => datesOrNull.Contains(c.EmailBouncedDate!.Value.Date), c => datesOrNull.Contains(c.EmailBouncedDate?.Date));
            await Check("!(date or null)", c => !datesOrNull.Contains(c.EmailBouncedDate!.Value.Date), c => !datesOrNull.Contains(c.EmailBouncedDate?.Date));
            await Check("hour or null", c => hoursOrNull.Contains(c.EmailBouncedDate!.Value.Hour), c => hoursOrNull.Contains(c.EmailBouncedDate?.Hour));
            await Check("dates with a time", c => mixed.Contains(c.EmailBouncedDate!.Value.Date), c => c.EmailBouncedDate is { } d && mixed.Contains(d.Date));
            await Check("== with a time", c => c.EmailBouncedDate!.Value.Date == morning, c => c.EmailBouncedDate?.Date == morning);
            await Check("!= with a time", c => c.EmailBouncedDate!.Value.Date != morning, c => c.EmailBouncedDate?.Date != morning);
            await Check("< with a time", c => c.EmailBouncedDate!.Value.Date < morning, c => c.EmailBouncedDate?.Date < morning);
            await Check(">= with a time", c => c.EmailBouncedDate!.Value.Date >= morning, c => c.EmailBouncedDate?.Date >= morning);
            await Check("GetValueOrDefault() == Monday", c => c.Birthdate.GetValueOrDefault().DayOfWeek == DayOfWeek.Monday,
                c => c.Birthdate.GetValueOrDefault().DayOfWeek == DayOfWeek.Monday);
            await Check("(?? cutoff) == friday", c => (c.Birthdate ?? cutoff).DayOfWeek == friday, c => (c.Birthdate ?? cutoff).DayOfWeek == friday);
            Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));

            // Group keys, the null group included, and groups filtered by them.
            var groups = await mine.GroupBy(c => (DayOfWeek?)c.EmailBouncedDate!.Value.DayOfWeek)
                .Select(g => new { g.Key, Count = g.Count(), Born = g.Count(c => c.Birthdate != null) }).OrderBy(x => x.Key).ToListAsync();
            Assert.Equal(rows.GroupBy(c => c.EmailBouncedDate?.DayOfWeek)
                .Select(g => new { g.Key, Count = g.Count(), Born = g.Count(c => c.Birthdate != null) }).OrderBy(x => x.Key), groups);
            var unread = await Assert.ThrowsAsync<InvalidOperationException>(() => mine.GroupBy(c => c.EmailBouncedDate!.Value.DayOfWeek).Select(g => g.Key).ToListAsync());
            Assert.Contains("DAY_IN_WEEK(EmailBouncedDate) is null", unread.Message);
            var kept = await mine.GroupBy(c => c.Birthdate!.Value.DayOfWeek).Where(g => g.Count() == 1 && weekend.Contains(g.Key))
                .Select(g => g.Key).ToListAsync();
            Assert.Equal(rows.Where(c => c.Birthdate is { } d && weekend.Contains(d.DayOfWeek)).Select(c => c.Birthdate!.Value.DayOfWeek).Order(), kept.Order());
        }
        finally
        {
            await client.DeleteAsync("Account", account); // and its contacts
        }

        var left = await client.ExecuteSoqlAsync($"SELECT COUNT() FROM Contact WHERE LastName LIKE '{run}%'");
        Assert.Equal(0, left.TotalSize);
        Assert.Equal(0, (await client.ExecuteSoqlAsync($"SELECT COUNT() FROM Account WHERE Name LIKE '{run}%'")).TotalSize);
    }

    private class DayContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<DayContact> Contacts => Set<DayContact>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<DayContact>().ToSalesforceObject("Contact");
    }

    private class DayContact
    {
        public string Id { get; set; } = null!;
        public string LastName { get; set; } = null!;
        public DateOnly? Birthdate { get; set; }
        public DateTime? EmailBouncedDate { get; set; }
        public string? AccountId { get; set; }
    }
}
