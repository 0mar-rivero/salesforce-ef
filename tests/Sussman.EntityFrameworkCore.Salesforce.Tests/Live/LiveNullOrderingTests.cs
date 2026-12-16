using System.Text.Json;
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
/// Where Salesforce sorts nulls (first by default both ways, except Ids and lookups descending), and that the provider's
/// orderings put them where LINQ does, over an account, contacts, opportunities and tasks the test creates and deletes.
/// </summary>
[Trait("Category", "Live")]
public class LiveNullOrderingTests(ITestOutputHelper output)
{
    private static readonly (string Name, string? Title, string? Birthdate)[] ContactRows =
        [("b", "Mid", "2000-01-01"), ("a", null, null), ("c", "Zed", "2010-01-01"), ("d", "Abe", "1990-01-01")];

    private static readonly (string Name, string? Step, decimal? Quantity, bool WithAccount)[] OpportunityRows =
        [("b", "Mid", 5, true), ("a", null, null, false), ("c", "Zed", 9, true), ("d", "Abe", 1, false)];

    [LiveFact]
    public async Task Nulls_sort_first_both_ways_by_default_and_as_LINQ_sorts_them_through_the_provider()
    {
        var run = LiveSettings.RecordPrefix + Guid.NewGuid().ToString("N")[..12];
        await using var services = LiveSettings.CreateServices();
        var client = services.GetRequiredService<ISalesforceClient>();
        var account = await client.CreateAsync("Account", new Dictionary<string, object?> { ["Name"] = run + "-acct" });
        var created = new List<(string Object, string Id)>();
        try
        {
            foreach (var (name, title, birth) in ContactRows)
            {
                created.Add(("Contact", await client.CreateAsync("Contact",
                    new Dictionary<string, object?> { ["LastName"] = $"{run}-{name}", ["Title"] = title, ["Birthdate"] = birth, ["AccountId"] = account })));
            }

            foreach (var (name, step, quantity, withAccount) in OpportunityRows)
            {
                created.Add(("Opportunity", await client.CreateAsync("Opportunity", new Dictionary<string, object?>
                {
                    ["Name"] = $"{run}-{name}", ["StageName"] = "Prospecting", ["CloseDate"] = "2030-01-01", ["NextStep"] = step,
                    ["TotalOpportunityQuantity"] = quantity, ["AccountId"] = withAccount ? account : null
                })));
            }

            created.Add(("Task", await client.CreateAsync("Task", new Dictionary<string, object?> { ["Subject"] = run + "-t1", ["WhatId"] = account })));
            created.Add(("Task", await client.CreateAsync("Task", new Dictionary<string, object?> { ["Subject"] = run + "-t2" })));

            async Task<string> Order(string soql, Func<JsonElement, string> show)
            {
                var text = string.Join(",", (await client.ExecuteSoqlAsync(soql)).Records.Select(show));
                output.WriteLine($"{soql.Replace(run, "R")}: {text}");
                return text;
            }

            static string Field(JsonElement r, string name) => r.GetProperty(name).ValueKind == JsonValueKind.Null ? "null" : r.GetProperty(name).ToString();
            string Short(JsonElement r, string name) => Field(r, name).Replace(run + "-", "");
            Task<string> Contacts(string order) => Order($"SELECT LastName FROM Contact WHERE LastName LIKE '{run}-%' ORDER BY {order}", r => Short(r, "LastName"));
            Task<string> Opportunities(string order) => Order($"SELECT Name FROM Opportunity WHERE Name LIKE '{run}-%' ORDER BY {order}", r => Short(r, "Name"));
            Task<string> Groups(string order)
                => Order($"SELECT NextStep, MAX(TotalOpportunityQuantity) m FROM Opportunity WHERE Name LIKE '{run}-%' GROUP BY NextStep ORDER BY {order}", r => Field(r, "NextStep"));
            Task<string> Children(string order)
                => Order($"SELECT Id, (SELECT Title FROM Contacts ORDER BY {order}) FROM Account WHERE Id = '{account}'",
                    r => string.Join("/", r.GetProperty("Contacts").GetProperty("records").EnumerateArray().Select(c => Field(c, "Title"))));
            Task<string> Tasks(string order) => Order($"SELECT Subject FROM Task WHERE Subject LIKE '{run}-%' ORDER BY {order}", r => Short(r, "Subject"));

            // Nulls first both ways: text, dates, numbers, parents' fields, grouped fields, aggregates, child subqueries.
            Assert.Equal("a,d,b,c", await Contacts("Title ASC"));
            Assert.Equal("a,c,b,d", await Contacts("Title DESC"));
            Assert.Equal("a,c,b,d", await Contacts("Birthdate DESC"));
            Assert.Equal("a,c,b,d", await Opportunities("TotalOpportunityQuantity DESC"));
            Assert.Equal("a,c,b,d", await Opportunities("NextStep DESC"));
            Assert.Equal("null,Zed,Mid,Abe", await Groups("NextStep DESC"));
            Assert.Equal("null,Zed,Mid,Abe", await Groups("MAX(TotalOpportunityQuantity) DESC"));
            Assert.Equal("null/Zed/Mid/Abe", await Children("Title DESC"));
            Assert.Equal("t2,t1", await Tasks("What.Name DESC"));
            Assert.Equal("a,d", string.Join(",", (await Opportunities("Account.Name DESC")).Split(',').Take(2).Order()));
            // Ids and lookups put them last descending.
            Assert.Equal("a,d", string.Join(",", (await Opportunities("AccountId ASC")).Split(',').Take(2).Order()));
            Assert.Equal("a,d", string.Join(",", (await Opportunities("AccountId DESC")).Split(',').Skip(2).Order()));
            Assert.Equal("t1,t2", await Tasks("WhatId DESC"));

            // ROLLUP: the subtotal row's key is null, and sorts with the nulls (NULLS LAST is accepted).
            Task<string> Rollup(string order)
                => Order($"SELECT NextStep, GROUPING(NextStep) s FROM Opportunity WHERE Name LIKE '{run}-%' GROUP BY ROLLUP(NextStep) ORDER BY {order}",
                    r => Field(r, "s") == "1" ? "sub" : Field(r, "NextStep"));
            Assert.Equal("Zed,Mid,Abe,null,sub", string.Join(",", (await Rollup("NextStep DESC NULLS LAST")).Split(',') is var last ? last[..3].Concat(last[3..].Order()) : []));
            Assert.Equal("null,sub", string.Join(",", (await Rollup("NextStep DESC")).Split(',')[..2].Order()));

            // NULLS LAST is accepted everywhere the provider orders.
            Assert.Equal("c,b,d,a", await Contacts("Title DESC NULLS LAST"));
            Assert.Equal("Zed,Mid,Abe,null", await Groups("NextStep DESC NULLS LAST"));
            Assert.Equal("Zed,Mid,Abe,null", await Groups("MAX(TotalOpportunityQuantity) DESC NULLS LAST"));
            Assert.Equal("Zed/Mid/Abe/null", await Children("Title DESC NULLS LAST"));
            Assert.Equal("t1,t2", await Tasks("What.Name DESC NULLS LAST"));
            Assert.Equal("a,d", string.Join(",", (await Opportunities("Account.Name DESC NULLS LAST")).Split(',').Skip(2).Order()));
            Assert.Equal("c,b,d,a", await Order(
                $"SELECT CALENDAR_YEAR(Birthdate) y FROM Contact WHERE LastName LIKE '{run}-%' GROUP BY CALENDAR_YEAR(Birthdate) ORDER BY CALENDAR_YEAR(Birthdate) DESC NULLS LAST",
                r => Field(r, "y") switch { "2010" => "c", "2000" => "b", "1990" => "d", _ => "a" }));
            await Order($"SELECT Name FROM Account WHERE Id = '{account}' ORDER BY DISTANCE(BillingAddress, GEOLOCATION(1, 2), 'km') DESC NULLS LAST", r => Field(r, "Name"));

            // Through the provider: LINQ's order.
            await using var context = new OrderContext(new DbContextOptionsBuilder<OrderContext>()
                .UseSalesforce(LiveSettings.CreateConfig())
                .LogTo(output.WriteLine, LogLevel.Information)
                .Options);
            var prefix = run + "-";
            var contacts = ContactRows.Select(c => new OrderContact { LastName = prefix + c.Name, Title = c.Title, Birthdate = c.Birthdate == null ? null : DateOnly.Parse(c.Birthdate) }).ToList();
            var opportunities = OpportunityRows.Select(o => new OrderOpportunity { Name = prefix + o.Name, NextStep = o.Step, Quantity = o.Quantity }).ToList();
            var mine = context.Contacts.Where(c => c.LastName.StartsWith(prefix));

            Assert.Equal(contacts.OrderByDescending(c => c.Title).Select(c => c.LastName), await mine.OrderByDescending(c => c.Title).Select(c => c.LastName).ToListAsync());
            Assert.Equal(contacts.OrderByDescending(c => c.Birthdate).Select(c => c.LastName), await mine.OrderByDescending(c => c.Birthdate).Select(c => c.LastName).ToListAsync());
            Assert.Equal(contacts.OrderBy(c => c.Title).Select(c => c.LastName), await mine.OrderBy(c => c.Title).Select(c => c.LastName).ToListAsync());
            Assert.Equal(contacts.OrderBy(c => c.Title).Last().LastName, (await mine.OrderBy(c => c.Title).LastAsync()).LastName);
            Assert.Equal(contacts.OrderByDescending(c => c.Title).First().LastName, (await mine.OrderByDescending(c => c.Title).FirstAsync()).LastName);
            Assert.Equal(contacts.OrderByDescending(c => c.Title).Select(c => c.Title),
                await context.Accounts.Where(a => a.Id == account).Select(a => a.Contacts.OrderByDescending(c => c.Title).Select(c => c.Title).ToList()).SingleAsync());
            Assert.Equal(contacts.OrderBy(c => c.Title).Last().Title,
                await context.Accounts.Where(a => a.Id == account).Select(a => a.Contacts.OrderBy(c => c.Title).Select(c => c.Title).LastOrDefault()).SingleAsync());
            Assert.Equal(opportunities.GroupBy(o => o.NextStep).OrderByDescending(g => g.Max(o => o.Quantity)).Select(g => g.Key),
                await context.Opportunities.Where(o => o.Name.StartsWith(prefix)).GroupBy(o => o.NextStep).OrderByDescending(g => g.Max(o => o.Quantity)).Select(g => g.Key).ToListAsync());
            Assert.Equal(opportunities.GroupBy(o => o.NextStep).OrderByDescending(g => g.Key).Select(g => g.Key),
                await context.Opportunities.Where(o => o.Name.StartsWith(prefix)).GroupBy(o => o.NextStep).OrderByDescending(g => g.Key).Select(g => g.Key).ToListAsync());
        }
        finally
        {
            foreach (var (objectName, id) in created.Where(c => c.Object != "Contact"))
            {
                await client.DeleteAsync(objectName, id);
            }

            await client.DeleteAsync("Account", account); // and its contacts
        }
    }

    private class OrderContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<OrderAccount> Accounts => Set<OrderAccount>();
        public DbSet<OrderContact> Contacts => Set<OrderContact>();
        public DbSet<OrderOpportunity> Opportunities => Set<OrderOpportunity>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<OrderAccount>().ToSalesforceObject("Account");
            modelBuilder.Entity<OrderContact>(b =>
            {
                b.ToSalesforceObject("Contact");
                b.HasOne<OrderAccount>().WithMany(a => a.Contacts).HasForeignKey(c => c.AccountId);
            });
            modelBuilder.Entity<OrderOpportunity>(b =>
            {
                b.ToSalesforceObject("Opportunity");
                b.Property(o => o.Quantity).HasSalesforceFieldName("TotalOpportunityQuantity");
            });
        }
    }

    public class OrderAccount
    {
        public string Id { get; set; } = null!;
        public string Name { get; set; } = null!;
        public List<OrderContact> Contacts { get; set; } = [];
    }

    public class OrderContact
    {
        public string Id { get; set; } = null!;
        public string LastName { get; set; } = null!;
        public string? Title { get; set; }
        public DateOnly? Birthdate { get; set; }
        public string? AccountId { get; set; }
    }

    public class OrderOpportunity
    {
        public string Id { get; set; } = null!;
        public string Name { get; set; } = null!;
        public string? NextStep { get; set; }
        public decimal? Quantity { get; set; }
    }
}
