using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sussman.EntityFrameworkCore.Salesforce.Testing;
using Sussman.Salesforce.Rest;
#if !NET11_0_OR_GREATER
using Xunit.Abstractions; // xunit v3 (EF Core 11) has ITestOutputHelper in Xunit
#endif

namespace Sussman.EntityFrameworkCore.Salesforce.Tests.Live;

/// <summary>
/// How Salesforce sorts a picklist (in the field's order, values it doesn't have after them, descending the reverse), and
/// that a string picklist whose values the model lists sorts the same through the provider, on the client and in the
/// in-memory org, over accounts the test creates and deletes.
/// </summary>
[Trait("Category", "Live")]
public class LivePicklistOrderTests(ITestOutputHelper output)
{
    // Industry is unrestricted: it keeps values it doesn't have (in the case they were first written in, the org showed).
    private static readonly (string Name, string? Industry, string? Country)[] Rows =
    [
        ("a", "Technology", "DE"), ("b", "Other", "ES"), ("c", "Agriculture", "CH"), ("d", null, null),
        ("e", "Aardvark Unlisted", "US"), ("f", "Zulu Unlisted", "AX"), ("g", "Banking", "AF")
    ];

    [LiveFact]
    public async Task A_picklist_sorts_in_the_field_s_order_and_so_does_a_string_picklist_with_its_values_listed()
    {
        var run = LiveSettings.RecordPrefix + Guid.NewGuid().ToString("N")[..12];
        await using var services = LiveSettings.CreateServices();
        var client = services.GetRequiredService<ISalesforceClient>();
        var industry = (await client.DescribeAsync("Account")).FindField("Industry")!;
        // The describe lists the values in the field's order (Other last).
        var values = industry.PicklistValues!.Where(v => v.Active).Select(v => v.Value).ToArray();
        Assert.Equal("Other", values[^1]);

        var created = new List<string>();
        try
        {
            foreach (var (name, value, country) in Rows)
            {
                created.Add(await client.CreateAsync("Account", new Dictionary<string, object?>
                {
                    ["Name"] = $"{run}-{name}", ["Industry"] = value, ["BillingCountryCode"] = country
                }));
            }

            async Task<string> Order(string order, string field)
            {
                var result = await client.ExecuteSoqlAsync($"SELECT Name, {field} FROM Account WHERE Name LIKE '{run}-%' ORDER BY {order}");
                var text = string.Join(",", result.Records.Select(r => r.GetProperty("Name").GetString()![^1..]));
                output.WriteLine($"{order}: {text}");
                return text;
            }

            // The field's order (Agriculture, Banking, Technology, Other), then values it doesn't have as text; descending
            // is the reverse, nulls first unless NULLS LAST.
            Assert.Equal("d,c,g,a,b,e,f", await Order("Industry ASC", "Industry"));
            Assert.Equal("d,f,e,b,a,g,c", await Order("Industry DESC", "Industry"));
            Assert.Equal("f,e,b,a,g,c,d", await Order("Industry DESC NULLS LAST", "Industry"));
            // A country picklist too: by country name, as the field lists the codes (Germany, Spain, Switzerland), not by code.
            Assert.Equal("d,g,f,a,b,c,e", await Order("BillingCountryCode ASC", "BillingCountryCode"));

            // Through the provider, against the org and the in-memory org with the same records: the same order.
            var org = new InMemorySalesforceOrg();
            foreach (var (name, value, _) in Rows)
            {
                org.Add("Account", new Dictionary<string, object?> { ["Name"] = $"{run}-{name}", ["Industry"] = value });
            }

            var prefix = run + "-";
            foreach (var options in new[]
                     {
                         new DbContextOptionsBuilder<PicklistContext>().UseSalesforce(LiveSettings.CreateConfig()).Options,
                         new DbContextOptionsBuilder<PicklistContext>().UseSalesforceInMemory(org).Options
                     })
            {
                await using var context = new PicklistContext(options, values);
                var mine = context.Accounts.Where(a => a.Name.StartsWith(prefix));
                Assert.Equal("dcgabef", string.Concat(await mine.OrderBy(a => a.Industry).Select(a => a.Name.Substring(a.Name.Length - 1)).ToListAsync()));
                Assert.Equal("febagcd", string.Concat(await mine.OrderByDescending(a => a.Industry).Select(a => a.Name.Substring(a.Name.Length - 1)).ToListAsync()));
                // Grouped in SOQL, and the groups of a final GroupBy ordered on the client.
                Assert.Equal([null, "Agriculture", "Banking", "Technology", "Other", "Aardvark Unlisted", "Zulu Unlisted"],
                    await mine.GroupBy(a => a.Industry).OrderBy(g => g.Key).Select(g => g.Key).ToListAsync());
                Assert.Equal(["Zulu Unlisted", "Aardvark Unlisted", "Other"],
                    await mine.GroupBy(a => a.Industry).OrderByDescending(g => g.Key).Take(3).Select(g => g.Key).ToListAsync());
                Assert.Equal([null, "Agriculture", "Banking"], await mine.GroupBy(a => a.Industry).OrderBy(g => g.Key).Take(3).Select(g => g.Key).ToListAsync());
            }

            // The values listed as the describe gives them are the org's: no warning.
            await using (var context = new PicklistContext(new DbContextOptionsBuilder<PicklistContext>().UseSalesforce(LiveSettings.CreateConfig()).Options, values))
            {
                Assert.DoesNotContain((await context.Database.ValidateSalesforceModelAsync()).Issues, i => i.Member == nameof(PicklistAccount.Industry));
            }
        }
        finally
        {
            foreach (var id in created)
            {
                await client.DeleteAsync("Account", id);
            }
        }
    }

    private class PicklistContext(DbContextOptions options, string[] industries) : DbContext(options)
    {
        public DbSet<PicklistAccount> Accounts => Set<PicklistAccount>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<PicklistAccount>(b =>
            {
                b.ToSalesforceObject("Account");
                b.Property(a => a.Industry).IsSalesforcePicklist(industries);
            });
    }

    public class PicklistAccount
    {
        public string Id { get; set; } = null!;
        public string Name { get; set; } = null!;
        public string? Industry { get; set; }
    }
}
