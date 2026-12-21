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
/// A member of a <c>??</c> of a field compared with a value (<c>c.Birthdate.GetValueOrDefault().Year &gt; 1990</c>), sent
/// as the field's date function with the field's null check (<c>CALENDAR_YEAR(Birthdate) &gt; 1990 OR Birthdate = null</c>),
/// returns what LINQ returns over the same contacts, which the test creates and deletes: what it relies on is that a date
/// function of a null field is left out of <c>=</c> and the ranges (<c>CALENDAR_YEAR(Birthdate) &gt; 1990</c> leaves out the
/// contacts without one) and kept in <c>!=</c>, as the field is, and that the functions of a date/time take its UTC parts.
/// </summary>
[Trait("Category", "Live")]
public class LiveCoalesceMemberTests(ITestOutputHelper output)
{
    [LiveFact]
    public async Task Members_of_a_coalesce_compared_with_a_value_match_LINQ()
    {
        var run = LiveSettings.RecordPrefix + "member-" + Guid.NewGuid().ToString("N")[..10];
        await using var services = LiveSettings.CreateServices();
        var client = services.GetRequiredService<ISalesforceClient>();
        var account = await client.CreateAsync("Account", new Dictionary<string, object?> { ["Name"] = run + "-acct" });
        try
        {
            foreach (var (name, birthdate, bounced) in new[]
                     {
                         ("old", "1980-05-01", "2030-01-31T23:30:00Z"), ("young", "1995-07-04", "2030-06-01T10:00:00Z"), ("none", null, null),
                         ("y2k", "2000-01-01", null), ("ninety", "1990-12-31", "2030-02-01T00:30:00Z")
                     })
            {
                await client.CreateAsync("Contact", new Dictionary<string, object?>
                {
                    ["LastName"] = $"{run}-{name}", ["Birthdate"] = birthdate, ["EmailBouncedDate"] = bounced, ["AccountId"] = account
                });
            }

            // What the translation relies on: a date function of a null field is left out of = and the ranges, and kept in
            // != (as the field itself is).
            async Task<int> Count(string where)
                => (await client.ExecuteSoqlAsync($"SELECT Id FROM Contact WHERE AccountId = '{account}' AND ({where})")).Records.Count;
            Assert.Equal(2, await Count("CALENDAR_YEAR(Birthdate) > 1990"));
            Assert.Equal(2, await Count("CALENDAR_YEAR(Birthdate) <= 1990"));
            // Unknown for a null field, as a range of the field is: NOT leaves it out too (the provider negates such a
            // comparison with the field's null check).
            Assert.Equal(2, await Count("NOT (CALENDAR_YEAR(Birthdate) > 1990)"));
            Assert.Equal(4, await Count("CALENDAR_YEAR(Birthdate) != 1990"));
            Assert.Equal(0, await Count("CALENDAR_YEAR(Birthdate) = 1"));
            output.WriteLine("Org time zone: " + (await client.ExecuteSoqlAsync("SELECT TimeZoneSidKey FROM Organization")).Records[0].GetProperty("TimeZoneSidKey").GetString());
            // UTC parts: 2030-01-31T23:30Z is in January, 2030-02-01T00:30Z in February.
            Assert.Equal(1, await Count("CALENDAR_MONTH(EmailBouncedDate) = 1"));
            Assert.Equal(1, await Count("CALENDAR_MONTH(EmailBouncedDate) = 2"));
            Assert.Equal(1, await Count("HOUR_IN_DAY(EmailBouncedDate) = 10"));
            // In the user's time zone, which isn't UTC when this is 0 (2030-06-01T10:00Z isn't 10:00 there).
            output.WriteLine($"HOUR_IN_DAY(convertTimezone(EmailBouncedDate)) = 10: {await Count("HOUR_IN_DAY(convertTimezone(EmailBouncedDate)) = 10")}");

            await using var context = new MemberContext(new DbContextOptionsBuilder<MemberContext>()
                .UseSalesforce(LiveSettings.CreateConfig())
                .LogTo(output.WriteLine, LogLevel.Information)
                .Options);
            var prefix = run + "-";
            var mine = context.Contacts.Where(c => c.LastName.StartsWith(prefix));
            var rows = await mine.AsNoTracking().ToListAsync();
            Assert.Equal(5, rows.Count);

            var cutoff = new DateOnly(1999, 1, 1);
            var early = new DateOnly(1970, 6, 1);
            var bouncedFallback = new DateTime(2030, 6, 15, 10, 0, 0, DateTimeKind.Utc);
            var cases = new (string Name, Expression<Func<MemberContact, bool>> Condition)[]
            {
                ("GetValueOrDefault().Year > 1990", c => c.Birthdate.GetValueOrDefault().Year > 1990),
                ("GetValueOrDefault().Year < 1990", c => c.Birthdate.GetValueOrDefault().Year < 1990),
                ("GetValueOrDefault().Year != 1990", c => c.Birthdate.GetValueOrDefault().Year != 1990),
                ("(Birthdate ?? 2000-01-01).Year == 2000", c => (c.Birthdate ?? new DateOnly(2000, 1, 1)).Year == 2000),
                ("(Birthdate ?? cutoff).Year > 1990", c => (c.Birthdate ?? cutoff).Year > 1990),
                ("(Birthdate ?? early).Year > 1990", c => (c.Birthdate ?? early).Year > 1990),
                ("!((Birthdate ?? cutoff).Year > 1990)", c => !((c.Birthdate ?? cutoff).Year > 1990)),
                ("(Birthdate ?? early).Year != 1980", c => (c.Birthdate ?? early).Year != 1980),
                ("1990 >= (Birthdate ?? cutoff).Year", c => 1990 >= (c.Birthdate ?? cutoff).Year),
                ("GetValueOrDefault(cutoff).Month == 1", c => c.Birthdate.GetValueOrDefault(cutoff).Month == 1),
                ("GetValueOrDefault(cutoff).Day == 1", c => c.Birthdate.GetValueOrDefault(cutoff).Day == 1),
                ("GetValueOrDefault(cutoff).DayOfYear > 100", c => c.Birthdate.GetValueOrDefault(cutoff).DayOfYear > 100),
                ("EmailBouncedDate.GetValueOrDefault().Month == 1", c => c.EmailBouncedDate.GetValueOrDefault().Month == 1),
                ("(EmailBouncedDate ?? fallback).Month == 6", c => (c.EmailBouncedDate ?? bouncedFallback).Month == 6),
                ("(EmailBouncedDate ?? fallback).Hour >= 10", c => (c.EmailBouncedDate ?? bouncedFallback).Hour >= 10),
                ("(EmailBouncedDate ?? fallback).Date == 2030-06-15", c => (c.EmailBouncedDate ?? bouncedFallback).Date == new DateTime(2030, 6, 15)),
            };
            var failures = new List<string>();
            foreach (var (name, condition) in cases)
            {
                var expected = rows.Where(condition.Compile()).Select(c => c.LastName).Order().ToList();
                var actual = (await mine.Where(condition).Select(c => c.LastName).ToListAsync()).Order().ToList();
                output.WriteLine($"{name}: {string.Join(", ", actual.Select(n => n[prefix.Length..]))}");
                if (!expected.SequenceEqual(actual))
                {
                    failures.Add($"{name}: expected [{string.Join(", ", expected)}], got [{string.Join(", ", actual)}]");
                }
            }

            // In a child subquery and a semi-join.
            var children = await context.Accounts.Where(a => a.Id == account)
                .Select(a => a.Contacts.Count(c => c.Birthdate.GetValueOrDefault(cutoff).Year > 1990)).SingleAsync();
            Assert.Equal(rows.Count(c => c.Birthdate.GetValueOrDefault(cutoff).Year > 1990), children);
            Assert.True(await context.Accounts.Where(a => a.Id == account).AnyAsync(a => a.Contacts.Any(c => c.Birthdate.GetValueOrDefault().Year < 1900)));

            Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
        }
        finally
        {
            await client.DeleteAsync("Account", account); // and its contacts
        }
    }

    private class MemberContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<MemberAccount> Accounts => Set<MemberAccount>();
        public DbSet<MemberContact> Contacts => Set<MemberContact>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<MemberAccount>().ToSalesforceObject("Account");
            modelBuilder.Entity<MemberContact>().ToSalesforceObject("Contact");
        }
    }

    private class MemberAccount
    {
        public string Id { get; set; } = null!;
        public string Name { get; set; } = null!;
        public List<MemberContact> Contacts { get; set; } = [];
    }

    private class MemberContact
    {
        public string Id { get; set; } = null!;
        public string LastName { get; set; } = null!;
        public DateOnly? Birthdate { get; set; }
        public DateTime? EmailBouncedDate { get; set; }
        public string? AccountId { get; set; }
        public MemberAccount? Account { get; set; }
    }
}
