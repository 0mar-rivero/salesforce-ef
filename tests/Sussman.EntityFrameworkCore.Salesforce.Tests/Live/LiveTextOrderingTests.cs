using System.Globalization;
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
                Assert.All(results, r => Assert.True(r.Success, string.Join("; ", r.Errors)));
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
}
