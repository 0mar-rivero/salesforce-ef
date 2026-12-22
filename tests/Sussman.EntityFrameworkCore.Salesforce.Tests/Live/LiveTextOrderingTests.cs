using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Sussman.EntityFrameworkCore.Salesforce.Query.Internal;
using Sussman.Salesforce;
using Sussman.Salesforce.Rest;
#if !NET11_0_OR_GREATER
using Xunit.Abstractions; // xunit v3 (EF Core 11) has ITestOutputHelper in Xunit
#endif

namespace Sussman.EntityFrameworkCore.Salesforce.Tests.Live;

/// <summary>
/// How SOQL orders text (<c>ORDER BY</c> and ranges), on contacts of an account created for the run (deleted after), and
/// whether <see cref="SalesforceCollation"/>, which the in-memory org and the client's groups order with, agrees: the
/// texts of <see cref="SalesforceCollationTests.OrgOrder"/>.
/// </summary>
[Trait("Category", "Live")]
public class LiveTextOrderingTests(ITestOutputHelper output)
{
    [LiveFact]
    public async Task Text_is_ordered_ascii_first_ignoring_its_case_then_by_code_point()
    {
        var groups = SalesforceCollationTests.Groups.ToList();
        var texts = groups.SelectMany(g => g).ToList();
        using var services = LiveSettings.CreateServices();
        var client = services.GetRequiredService<ISalesforceClient>();
        var accountId = await client.CreateAsync("Account", new Dictionary<string, object?> { ["Name"] = LiveSettings.RecordPrefix + Guid.NewGuid().ToString("N")[..12] });
        try
        {
            // Created in reverse, so the order isn't the records'; FirstName numbers them, to break ties both ways.
            var records = texts.AsEnumerable().Reverse().Select((t, i) => new SalesforceNewRecord("Contact", new Dictionary<string, object?>
            {
                ["LastName"] = t, ["Title"] = t, ["FirstName"] = i.ToString("000", CultureInfo.InvariantCulture), ["AccountId"] = accountId
            })).ToList();
            foreach (var chunk in records.Chunk(200))
            {
                var results = await client.CreateRecordsAsync(chunk);
                Assert.All(results, r => Assert.True(r.IsSuccess, string.Join("; ", r.Errors)));
            }

            static string Literal(string text) => text.Replace("\\", "\\\\").Replace("'", "\\'");
            async Task<List<string>> LastNamesAsync(string clauses)
                => (await client.ExecuteSoqlAsync($"SELECT LastName FROM Contact WHERE AccountId = '{accountId}' {clauses}"))
                    .Records.Select(r => r.GetProperty("LastName").GetString()!).ToList();

            // Each group at its place, with ties broken both ways; a text field (Title) as the name field (LastName).
            foreach (var orderBy in new[] { "LastName, FirstName", "LastName, FirstName DESC", "Title, FirstName" })
            {
                var ordered = await LastNamesAsync("ORDER BY " + orderBy);
                output.WriteLine($"ORDER BY {orderBy}: {string.Join(" ", ordered)}");
                var position = 0;
                foreach (var group in groups)
                {
                    Assert.Equal(group.Order(StringComparer.Ordinal), ordered.Skip(position).Take(group.Length).Order(StringComparer.Ordinal));
                    position += group.Length;
                }
            }

            var descending = await LastNamesAsync("ORDER BY LastName DESC, FirstName");
            Assert.Equal(
                texts.AsEnumerable().Reverse().Select((t, i) => (t, i)).OrderByDescending(x => x.t, SalesforceCollation.Comparer).ThenBy(x => x.i).Select(x => x.t),
                descending);

            // Ranges compare the same way, also where = matches what doesn't tie (É = é, yet É < é).
            foreach (var bound in new[] { "a", "B", "[", "_", "0", "x x", "XAX", "é", "É", "Éa", "ss", "ß", "中", "ǅa" })
            {
                foreach (var (op, test) in new (string, Func<int, bool>)[] { ("<", c => c < 0), ("<=", c => c <= 0), (">", c => c > 0), (">=", c => c >= 0) })
                {
                    var matched = await LastNamesAsync($"AND LastName {op} '{Literal(bound)}'");
                    Assert.Equal(texts.Where(t => test(SalesforceCollation.Compare(t, bound))).Order(StringComparer.Ordinal), matched.Order(StringComparer.Ordinal));
                }
            }

            Assert.Contains("É", await LastNamesAsync("AND LastName = 'é'"));
        }
        finally
        {
            await client.DeleteAsync("Account", accountId);
        }
    }

    /// <summary>
    /// What <c>CompareTextOnClient()</c> relies on in child subqueries: a child subquery's <c>ORDER BY</c> sorts text as a
    /// top-level query does, and its <c>WHERE</c> ranges compare it as <see cref="SalesforceCollation"/> does (a null first),
    /// so merged reads of a relationship that filter by text ranges or sort by text apply them on the client as each
    /// read's own subquery would.
    /// </summary>
    [LiveFact]
    public async Task Child_subqueries_order_and_compare_text_as_top_level_queries_do()
    {
        var texts = SalesforceCollationTests.Groups.SelectMany(g => g).ToList();
        await using var context = new CrmContext(new DbContextOptionsBuilder<CrmContext>()
            .UseSalesforce(LiveSettings.CreateConfig(), o => o.CompareTextOnClient()).Options);
        var client = context.GetService<ISalesforceClient>();
        var accountId = await client.CreateAsync("Account", new Dictionary<string, object?> { ["Name"] = LiveSettings.RecordPrefix + Guid.NewGuid().ToString("N")[..12] });
        try
        {
            // FirstName numbers the contacts (a tie-breaker); one has no Title, which sorts first.
            var records = texts.AsEnumerable().Reverse().Select((t, i) => (LastName: t, Title: (string?)t))
                .Append(("zz-no-title", null))
                .Select((r, i) => new SalesforceNewRecord("Contact", new Dictionary<string, object?>
                {
                    ["LastName"] = r.LastName, ["Title"] = r.Title, ["FirstName"] = i.ToString("000", CultureInfo.InvariantCulture), ["AccountId"] = accountId
                })).ToList();
            foreach (var chunk in records.Chunk(200))
            {
                var results = await client.CreateRecordsAsync(chunk);
                Assert.All(results, r => Assert.True(r.IsSuccess, string.Join("; ", r.Errors)));
            }

            var titles = records.ToDictionary(r => (string)r.Fields["FirstName"]!, r => (string?)r.Fields["Title"]);
            static string Literal(string text) => text.Replace("\\", "\\\\").Replace("'", "\\'");
            static string Number(JsonElement record) => record.GetProperty("FirstName").GetString()!;

            async Task<List<string>> TopLevelAsync(string clauses)
                => (await client.ExecuteSoqlAsync($"SELECT FirstName FROM Contact WHERE AccountId = '{accountId}' {clauses}")).Records.Select(Number).ToList();

            // The children of the account, following the child set's own pages.
            async Task<List<string>> ChildrenAsync(string clauses)
            {
                var account = Assert.Single((await client.ExecuteSoqlAsync($"SELECT Id, (SELECT FirstName FROM Contacts {clauses}) FROM Account WHERE Id = '{accountId}'")).Records);
                var children = account.GetProperty("Contacts");
                if (children.ValueKind == JsonValueKind.Null)
                {
                    return [];
                }

                var numbers = children.GetProperty("records").EnumerateArray().Select(Number).ToList();
                var next = children.TryGetProperty("nextRecordsUrl", out var url) ? url.GetString() : null;
                while (!children.GetProperty("done").GetBoolean() && next != null)
                {
                    var page = await client.GetNextRecordsAsync(next);
                    numbers.AddRange(page.Records.Select(Number));
                    next = page.Done ? null : page.NextRecordsUrl;
                    if (next == null)
                    {
                        break;
                    }
                }

                return numbers;
            }

            // ORDER BY in a child subquery: the order of a top-level query, ties broken by FirstName both ways.
            foreach (var orderBy in new[] { "LastName, FirstName", "LastName DESC, FirstName", "Title, FirstName", "Title DESC NULLS LAST, FirstName DESC" })
            {
                var child = await ChildrenAsync("ORDER BY " + orderBy);
                output.WriteLine($"child ORDER BY {orderBy}: {child.Count} rows");
                Assert.Equal(await TopLevelAsync("ORDER BY " + orderBy), child);
            }

            // WHERE ranges in a child subquery: as SalesforceCollation compares, a null Title first.
            foreach (var bound in new[] { "a", "B", "[", "0", "x x", "XAX", "é", "É", "ss", "ß", "中" })
            {
                foreach (var (op, test) in new (string, Func<int, bool>)[] { ("<", c => c < 0), ("<=", c => c <= 0), (">", c => c > 0), (">=", c => c >= 0) })
                {
                    var matched = await ChildrenAsync($"WHERE Title {op} '{Literal(bound)}'");
                    Assert.Equal(
                        titles.Where(t => test(SalesforceCollation.Compare(t.Value, bound))).Select(t => t.Key).Order(StringComparer.Ordinal),
                        matched.Order(StringComparer.Ordinal));
                }
            }

            // Through the provider: merged reads in other orders of text and with text ranges, applied on the client, give
            // what each read's own query gives in Salesforce.
            var row = await context.Accounts.Where(a => a.Id == accountId).Select(a => new
            {
                ByLastName = a.Contacts.OrderBy(c => c.LastName).ThenBy(c => c.FirstName).Select(c => c.FirstName).ToList(),
                ByTitle = a.Contacts.OrderByDescending(c => c.Title).ThenBy(c => c.FirstName).Select(c => c.FirstName).ToList(),
                BeforeAccent = a.Contacts.Count(c => string.Compare(c.Title, "é") < 0),
                UpToCapital = a.Contacts.Count(c => string.Compare(c.LastName, "É") <= 0),
                AfterX = a.Contacts.Where(c => c.Title!.CompareTo("x x") > 0).OrderBy(c => c.FirstName).Select(c => c.FirstName).ToList(),
            }).SingleAsync();
            Assert.Equal(await TopLevelAsync("ORDER BY LastName, FirstName"), row.ByLastName);
            Assert.Equal(await TopLevelAsync("ORDER BY Title DESC NULLS LAST, FirstName"), row.ByTitle);
            Assert.Equal((await TopLevelAsync("AND Title < 'é'")).Count, row.BeforeAccent);
            Assert.Equal((await TopLevelAsync("AND LastName <= 'É'")).Count, row.UpToCapital);
            Assert.Equal(await TopLevelAsync("AND Title > 'x x' ORDER BY FirstName"), row.AfterX);
        }
        finally
        {
            await client.DeleteAsync("Account", accountId);
        }
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
        public DbSet<Contact> Contacts => Set<Contact>();
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public List<Contact> Contacts { get; set; } = [];
    }

    private class Contact
    {
        public string Id { get; set; } = null!;
        public string? FirstName { get; set; }
        public string? LastName { get; set; }
        public string? Title { get; set; }
        public string? AccountId { get; set; }
    }
}
