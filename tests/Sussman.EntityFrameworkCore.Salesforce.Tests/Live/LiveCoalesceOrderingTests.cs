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
/// What an ordering by <c>field ?? fallback</c> relies on: Salesforce saves no date before the year 1700 or after 4000,
/// and no number of 19 digits (so <c>DateOnly.MinValue</c>/<c>MaxValue</c> and <c>decimal.MinValue</c>/<c>MaxValue</c>
/// sort below or above every value), and the provider's orderings by a <c>??</c> match LINQ, over contacts and
/// opportunities the test creates and deletes.
/// </summary>
[Trait("Category", "Live")]
public class LiveCoalesceOrderingTests(ITestOutputHelper output)
{
    [LiveFact]
    public async Task Fallbacks_beyond_the_values_Salesforce_saves_sort_as_NULLS_FIRST_or_LAST_and_others_on_the_client()
    {
        var run = LiveSettings.RecordPrefix + Guid.NewGuid().ToString("N")[..12];
        await using var services = LiveSettings.CreateServices();
        var client = services.GetRequiredService<ISalesforceClient>();
        var account = await client.CreateAsync("Account", new Dictionary<string, object?> { ["Name"] = run + "-acct" });
        var opportunities = new List<string>();
        try
        {
            // The range Salesforce saves: dates from 1700-01-01 to 4000-12-31, numbers of at most 18 digits.
            foreach (var (birthdate, saved) in new[] { ("1699-12-31", false), ("1700-01-01", true), ("4000-12-31", true), ("4001-01-01", false) })
            {
                var row = new Dictionary<string, object?> { ["LastName"] = $"{run}-{birthdate}", ["Birthdate"] = birthdate, ["AccountId"] = account };
                if (saved)
                {
                    await client.CreateAsync("Contact", row);
                }
                else
                {
                    var error = await Assert.ThrowsAsync<SalesforceApiException>(() => client.CreateAsync("Contact", row));
                    output.WriteLine($"Birthdate {birthdate} => {error.ErrorCode}: {error.Message}");
                }
            }

            // A date/time too (an event's).
            foreach (var (start, saved) in new[] { ("1699-12-31T12:00:00Z", false), ("1700-01-02T12:00:00Z", true), ("4000-12-30T12:00:00Z", true), ("4001-01-01T12:00:00Z", false) })
            {
                var row = new Dictionary<string, object?> { ["Subject"] = $"{run}-{start}", ["ActivityDateTime"] = start, ["DurationInMinutes"] = 30, ["WhatId"] = account };
                if (saved)
                {
                    await client.DeleteAsync("Event", await client.CreateAsync("Event", row));
                }
                else
                {
                    var error = await Assert.ThrowsAsync<SalesforceApiException>(() => client.CreateAsync("Event", row));
                    output.WriteLine($"ActivityDateTime {start} => {error.ErrorCode}: {error.Message}");
                }
            }

            foreach (var (revenue, saved) in new[] { (999_999_999_999_999_999m, true), (-999_999_999_999_999_999m, true), (1_000_000_000_000_000_000m, false), (-1_000_000_000_000_000_000m, false) })
            {
                var row = new Dictionary<string, object?> { ["Name"] = $"{run}-{revenue}", ["AnnualRevenue"] = revenue };
                if (saved)
                {
                    await client.DeleteAsync("Account", await client.CreateAsync("Account", row));
                }
                else
                {
                    var error = await Assert.ThrowsAsync<SalesforceApiException>(() => client.CreateAsync("Account", row));
                    output.WriteLine($"AnnualRevenue {revenue} => {error.ErrorCode}: {error.Message}");
                }
            }

            foreach (var (name, amount) in new[] { ("a", (decimal?)1m), ("b", 20m), ("c", null), ("d", 300m), ("e", null) })
            {
                opportunities.Add(await client.CreateAsync("Opportunity", new Dictionary<string, object?>
                {
                    ["Name"] = $"{run}-{name}", ["StageName"] = "Prospecting", ["CloseDate"] = "2030-01-01", ["Amount"] = amount, ["AccountId"] = account
                }));
            }

            await using var context = new CoalesceContext(new DbContextOptionsBuilder<CoalesceContext>()
                .UseSalesforce(LiveSettings.CreateConfig())
                .LogTo(output.WriteLine, LogLevel.Information)
                .Options);
            var prefix = run + "-";
            var rows = await context.Opportunities.Where(o => o.Name.StartsWith(prefix)).ToListAsync();
            var mine = context.Opportunities.Where(o => o.Name.StartsWith(prefix));
            var contacts = context.Contacts.Where(c => c.LastName.StartsWith(prefix));

            // NULLS LAST, NULLS FIRST, paged; the client's sort with ties in the following ordering's order.
            Assert.Equal(rows.OrderBy(o => o.Amount ?? decimal.MaxValue).ThenBy(o => o.Name).Take(4).Select(o => o.Name),
                await mine.OrderBy(o => o.Amount ?? decimal.MaxValue).ThenBy(o => o.Name).Take(4).Select(o => o.Name).ToListAsync());
            Assert.Equal(rows.OrderByDescending(o => o.Amount ?? decimal.MaxValue).ThenBy(o => o.Name).Select(o => o.Name),
                await mine.OrderByDescending(o => o.Amount ?? decimal.MaxValue).ThenBy(o => o.Name).Select(o => o.Name).ToListAsync());
            Assert.Equal(rows.OrderBy(o => o.Amount ?? 20).ThenByDescending(o => o.Name).Select(o => o.Name),
                await mine.OrderBy(o => o.Amount ?? 20).ThenByDescending(o => o.Name).Select(o => o.Name).ToListAsync());
            Assert.Equal(["1700-01-01", "4000-12-31"], (await contacts.OrderBy(c => c.Birthdate ?? DateOnly.MaxValue).Take(2).Select(c => c.LastName).ToListAsync())
                .Select(n => n[prefix.Length..]));
            Assert.Equal(["4000-12-31", "1700-01-01"], (await contacts.OrderByDescending(c => c.Birthdate ?? DateOnly.MinValue).Take(2).Select(c => c.LastName).ToListAsync())
                .Select(n => n[prefix.Length..]));
        }
        finally
        {
            foreach (var id in opportunities)
            {
                await client.DeleteAsync("Opportunity", id);
            }

            await client.DeleteAsync("Account", account); // and its contacts
        }
    }

    private class CoalesceContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<CoalesceContact> Contacts => Set<CoalesceContact>();
        public DbSet<CoalesceOpportunity> Opportunities => Set<CoalesceOpportunity>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<CoalesceContact>().ToSalesforceObject("Contact");
            modelBuilder.Entity<CoalesceOpportunity>().ToSalesforceObject("Opportunity");
        }
    }

    private class CoalesceContact
    {
        public string Id { get; set; } = null!;
        public string LastName { get; set; } = null!;
        public DateOnly? Birthdate { get; set; }
    }

    private class CoalesceOpportunity
    {
        public string Id { get; set; } = null!;
        public string Name { get; set; } = null!;
        public decimal? Amount { get; set; }
    }
}
