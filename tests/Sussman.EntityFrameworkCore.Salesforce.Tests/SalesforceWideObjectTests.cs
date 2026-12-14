using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>Objects with so many fields that one query's URL would be too long are queried in parts, merged by Id.</summary>
public class SalesforceWideObjectTests
{
    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();
    private readonly List<string> _executedSoql = [];
    private string? _vanished;

    private static string FieldName(int i) => $"F{i:00}_" + new string('x', 400) + "__c";

    public SalesforceWideObjectTests()
        => _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                // Answers with exactly the selected fields, for records W1..W3 (or the requested Ids).
                var soql = call.Arg<string>();
                _executedSoql.Add(soql);
                var fields = Regex.Match(soql, "^SELECT (.*?) FROM").Groups[1].Value.Split(", ");
                var byId = Regex.Match(soql, @"Id IN \(([^)]*)\)", RegexOptions.IgnoreCase);
                var ids = byId.Success
                    ? byId.Groups[1].Value.Split(", ").Select(v => v.Trim('\'')).Where(id => id != _vanished).ToArray()
                    : ["W1", "W2", "W3"];
                // Salesforce returns "Id" however it was spelled in the query.
                var records = ids.Select(id => "{" + string.Join(",", fields.Select(f => f.Equals("Id", StringComparison.OrdinalIgnoreCase)
                    ? $"\"Id\":\"{id}\""
                    : $"\"{f}\":\"{id}:{f[..3]}\"")) + "}");
                return JsonSerializer.Deserialize<SalesforceQueryResult>(
                    $"{{\"totalSize\":{ids.Length},\"done\":true,\"records\":[{string.Join(",", records)}]}}")!;
            });

    [Fact]
    public async Task A_query_too_long_for_one_request_is_split_by_fields_and_merged_by_Id()
    {
        await using var context = new WideContext(new DbContextOptionsBuilder<WideContext>().UseSalesforce(_client).Options);

        var rows = await context.Wides.Where(w => w.P00 != null).OrderBy(w => w.P01).Take(3).ToListAsync();

        // The first query decides the rows: filter, ordering and limit. The others read fields of those rows by Id.
        Assert.True(_executedSoql.Count > 1);
        Assert.All(_executedSoql, q => Assert.True(Uri.EscapeDataString(q).Length <= 15_000));
        Assert.Contains("ORDER BY", _executedSoql[0]);
        Assert.EndsWith("LIMIT 3", _executedSoql[0]);
        Assert.All(_executedSoql.Skip(1), q => Assert.Contains("WHERE ID IN ('W1', 'W2', 'W3')", q));

        Assert.Equal(["W1", "W2", "W3"], rows.Select(r => r.Id));
        var properties = typeof(Wide).GetProperties().Where(p => p.Name.StartsWith('P')).ToList();
        Assert.All(rows, row => Assert.All(properties, p => Assert.Equal($"{row.Id}:F{p.Name[1..]}", p.GetValue(row))));
    }

    [Fact]
    public async Task A_record_that_vanishes_between_the_parts_fails_the_query()
    {
        _vanished = "W2";
        await using var context = new WideContext(new DbContextOptionsBuilder<WideContext>().UseSalesforce(_client).Options);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Wides.ToListAsync());

        Assert.Contains("changed between the parts", exception.Message);
        Assert.Contains("W2", exception.Message);
    }

    private class WideContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Wide> Wides => Set<Wide>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Wide>(b =>
            {
                b.ToSalesforceObject("Wide__c");
                // Spelled differently from what Salesforce returns ("Id").
                b.Property(w => w.Id).HasSalesforceFieldName("ID");
                foreach (var property in typeof(Wide).GetProperties().Where(p => p.Name.StartsWith('P')))
                {
                    b.Property(property.Name).HasSalesforceFieldName(FieldName(int.Parse(property.Name[1..])));
                }
            });
    }

    private class Wide
    {
        public string Id { get; set; } = null!;
        public string? P00 { get; set; }
        public string? P01 { get; set; }
        public string? P02 { get; set; }
        public string? P03 { get; set; }
        public string? P04 { get; set; }
        public string? P05 { get; set; }
        public string? P06 { get; set; }
        public string? P07 { get; set; }
        public string? P08 { get; set; }
        public string? P09 { get; set; }
        public string? P10 { get; set; }
        public string? P11 { get; set; }
        public string? P12 { get; set; }
        public string? P13 { get; set; }
        public string? P14 { get; set; }
        public string? P15 { get; set; }
        public string? P16 { get; set; }
        public string? P17 { get; set; }
        public string? P18 { get; set; }
        public string? P19 { get; set; }
        public string? P20 { get; set; }
        public string? P21 { get; set; }
        public string? P22 { get; set; }
        public string? P23 { get; set; }
        public string? P24 { get; set; }
        public string? P25 { get; set; }
        public string? P26 { get; set; }
        public string? P27 { get; set; }
        public string? P28 { get; set; }
        public string? P29 { get; set; }
        public string? P30 { get; set; }
        public string? P31 { get; set; }
        public string? P32 { get; set; }
        public string? P33 { get; set; }
        public string? P34 { get; set; }
        public string? P35 { get; set; }
        public string? P36 { get; set; }
        public string? P37 { get; set; }
        public string? P38 { get; set; }
        public string? P39 { get; set; }
    }
}
