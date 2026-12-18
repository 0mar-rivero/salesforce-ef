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
/// How Salesforce evaluates <c>SUM</c> of a group whose values are all null (null, where LINQ's Sum is 0), and that the
/// provider's HAVING and projections of Sum return what LINQ to objects does, over opportunities the test creates and
/// deletes.
/// </summary>
[Trait("Category", "Live")]
public class LiveGroupSumTests(ITestOutputHelper output)
{
    private static readonly (string Group, decimal? Amount)[] Rows =
        [("nulls", null), ("nulls", null), ("three", 3), ("ten", 10), ("zero", 0), ("neg", -4)];

    [LiveFact]
    public async Task Sums_of_groups_of_nulls_are_null_in_Salesforce_and_0_through_the_provider()
    {
        var run = LiveSettings.RecordPrefix + Guid.NewGuid().ToString("N")[..12];
        await using var services = LiveSettings.CreateServices();
        var client = services.GetRequiredService<ISalesforceClient>();
        var ids = new List<string>();
        try
        {
            foreach (var (group, amount) in Rows)
            {
                ids.Add(await client.CreateAsync("Opportunity", new Dictionary<string, object?>
                {
                    ["Name"] = $"{run}-{group}", ["StageName"] = "Prospecting", ["CloseDate"] = "2030-01-01", ["Amount"] = amount
                }));
            }

            async Task<List<(string Group, decimal? Total)>> Read(string rest)
                => (await client.ExecuteSoqlAsync($"SELECT Name, SUM(Amount) total FROM Opportunity WHERE Name LIKE '{run}-%' GROUP BY Name {rest}"))
                    .Records.Select(r => (r.GetProperty("Name").GetString()![(run.Length + 1)..],
                        r.GetProperty("total").ValueKind == System.Text.Json.JsonValueKind.Null ? (decimal?)null : r.GetProperty("total").GetDecimal()))
                    .ToList();

            async Task<string> Groups(string having)
            {
                var text = string.Join(",", (await Read("HAVING " + having)).Select(r => r.Group).Order());
                output.WriteLine($"HAVING {having}: {text}");
                return text;
            }

            // SUM of only nulls is null, compared as a null field is: = null and != v match it, ranges and NOT of them don't.
            Assert.Null((await Read("")).Single(r => r.Group == "nulls").Total);
            Assert.Equal("nulls", await Groups("SUM(Amount) = null"));
            Assert.Equal("neg,ten,three,zero", await Groups("SUM(Amount) != null"));
            Assert.Equal("neg,three,zero", await Groups("SUM(Amount) < 5"));
            Assert.Equal("ten", await Groups("NOT (SUM(Amount) < 5)"));
            Assert.Equal("neg,nulls,three,zero", await Groups("SUM(Amount) < 5 OR SUM(Amount) = null"));
            Assert.Equal("ten", await Groups("NOT (SUM(Amount) < 5 OR SUM(Amount) = null)"));
            Assert.Equal("neg,nulls,ten,three", await Groups("SUM(Amount) != 0"));
            Assert.Equal("neg,ten,three", await Groups("SUM(Amount) != 0 AND SUM(Amount) != null"));
            Assert.Equal("", await Groups("NOT (SUM(Amount) != 5)"));
            Assert.Equal("", await Groups("SUM(Amount) = null AND SUM(Amount) != null"));
            Assert.Equal("neg,nulls,ten,three,zero", await Groups("SUM(Amount) = null OR SUM(Amount) != null"));

            // Ordered by SUM, the null group comes first both ways (LINQ would put its 0 among the values).
            Assert.Equal(["nulls", "neg", "zero", "three", "ten"], (await Read("ORDER BY SUM(Amount)")).Select(r => r.Group));
            Assert.Equal(["nulls", "ten", "three", "zero", "neg"], (await Read("ORDER BY SUM(Amount) DESC")).Select(r => r.Group));

            // A constant HAVING: Id can't be tested there, a count can; a range with null is refused.
            Assert.Equal("", await Groups("COUNT(Id) < 0"));
            Assert.Equal("neg,nulls,ten,three,zero", await Groups("COUNT(Id) > 0"));
            foreach (var (having, error) in new[] { ("(Id = null)", "MALFORMED_QUERY"), ("MAX(Amount) > null", "INVALID_QUERY_FILTER_OPERATOR") })
            {
                var exception = await Assert.ThrowsAsync<SalesforceApiException>(() => Read("HAVING " + having));
                Assert.Equal(error, exception.ErrorCode);
            }

            // NULLS FIRST / LAST place them in a grouped query.
            Assert.Equal(["nulls", "neg", "zero", "three", "ten"], (await Read("ORDER BY SUM(Amount) ASC NULLS FIRST")).Select(r => r.Group));
            Assert.Equal(["ten", "three", "zero", "neg", "nulls"], (await Read("ORDER BY SUM(Amount) DESC NULLS LAST")).Select(r => r.Group));

            await using var context = new OpportunityContext(new DbContextOptionsBuilder<OpportunityContext>()
                .UseSalesforce(LiveSettings.CreateConfig())
                .LogTo(output.WriteLine, LogLevel.Information)
                .Options);
            var rows = Rows.Select(r => new LiveSumOpportunity { Name = $"{run}-{r.Group}", Amount = r.Amount }).ToList();
            var prefix = run + "-";

            async Task Check(Expression<Func<IGrouping<string, LiveSumOpportunity>, bool>> predicate)
            {
                var actual = await context.Opportunities.Where(o => o.Name.StartsWith(prefix)).GroupBy(o => o.Name).Where(predicate).Select(g => g.Key).ToListAsync();
                Assert.Equal(rows.GroupBy(o => o.Name).Where(predicate.Compile()).Select(g => g.Key).Order(), actual.Order());
            }

            decimal? max = 5, zero = 0, none = null;
            await Check(g => g.Sum(o => o.Amount) < 5);
            await Check(g => !(g.Sum(o => o.Amount) < 5));
            await Check(g => g.Sum(o => o.Amount) > -1);
            await Check(g => !(g.Sum(o => o.Amount) > -1));
            await Check(g => g.Sum(o => o.Amount) == 0);
            await Check(g => g.Sum(o => o.Amount) != 0);
            await Check(g => g.Sum(o => o.Amount) != 3);
            await Check(g => g.Sum(o => o.Amount) < max);
            await Check(g => g.Sum(o => o.Amount) != zero);
            await Check(g => g.Sum(o => o.Amount) < none);
            await Check(g => !(g.Sum(o => o.Amount) <= none));

            await Check(g => (g.Sum(o => o.Amount) ?? 0) == null);
            await Check(g => g.Max(o => o.Amount) > none);
            await Check(g => !(g.Max(o => o.Amount) > none));

            // Without negative sums or a sum of 0 (which a null group's 0 would tie with), ordered as in LINQ.
            var positive = rows.Where(o => !o.Name.EndsWith("-neg") && !o.Name.EndsWith("-zero")).ToList();
            var (neg, zeroName) = (prefix + "neg", prefix + "zero");
            var query = context.Opportunities.Where(o => o.Name.StartsWith(prefix) && o.Name != neg && o.Name != zeroName).GroupBy(o => o.Name);
            Assert.Equal(positive.GroupBy(o => o.Name).OrderBy(g => g.Sum(o => o.Amount)).Select(g => g.Key),
                await query.OrderBy(g => g.Sum(o => o.Amount)).Select(g => g.Key).ToListAsync());
            Assert.Equal(positive.GroupBy(o => o.Name).OrderByDescending(g => g.Sum(o => o.Amount)).Select(g => g.Key),
                await query.OrderByDescending(g => g.Sum(o => o.Amount)).Select(g => g.Key).ToListAsync());

            // With negative sums and a sum of 0, ordered by the sums on the client (not paged): the group of nulls is at 0, and
            // ordered by the following ThenBy among the sums of 0.
            var all = context.Opportunities.Where(o => o.Name.StartsWith(prefix)).GroupBy(o => o.Name);
            Assert.Equal(rows.GroupBy(o => o.Name).OrderBy(g => g.Sum(o => o.Amount)).ThenBy(g => g.Key, StringComparer.Ordinal).Select(g => g.Key),
                await all.OrderBy(g => g.Sum(o => o.Amount)).ThenBy(g => g.Key).Select(g => g.Key).ToListAsync());
            Assert.Equal(rows.GroupBy(o => o.Name).OrderByDescending(g => g.Sum(o => o.Amount)).ThenByDescending(g => g.Key, StringComparer.Ordinal).Select(g => g.Key),
                await all.OrderByDescending(g => g.Sum(o => o.Amount)).ThenByDescending(g => g.Key).Select(g => g.Key).ToListAsync());

            var sums = await context.Opportunities.Where(o => o.Name.StartsWith(prefix)).GroupBy(o => o.Name)
                .Select(g => new { g.Key, Total = g.Sum(o => o.Amount) }).ToListAsync();
            Assert.Equal(0, sums.Single(s => s.Key == prefix + "nulls").Total);
        }
        finally
        {
            foreach (var id in ids)
            {
                await client.DeleteAsync("Opportunity", id);
            }
        }
    }

    private class OpportunityContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<LiveSumOpportunity> Opportunities => Set<LiveSumOpportunity>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<LiveSumOpportunity>().ToSalesforceObject("Opportunity");
    }

    public class LiveSumOpportunity
    {
        public string Id { get; set; } = null!;
        public string Name { get; set; } = null!;
        public decimal? Amount { get; set; }
    }
}
