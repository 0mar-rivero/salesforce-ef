using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>Subtotals: GROUP BY ROLLUP/CUBE (EF.Functions.Rollup, Cube) and GROUPING (EF.Functions.Grouping).</summary>
public class SalesforceRollupTests
{
    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();
    private readonly List<string> _soql = [];

    public SalesforceRollupTests()
    {
        _client.When(c => c.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())).Do(call => _soql.Add(call.Arg<string>()));
        // As Salesforce answers (verified against an org): the subtotal rows' rolled-up fields are null, GROUPING is 1 in them.
        _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ => JsonSerializer.Deserialize<SalesforceQueryResult>("""
            {"totalSize":4,"done":true,"records":[
              {"g0":null,"a1":4,"a2":1},
              {"g0":"Energy","a1":3,"a2":0},
              {"g0":"Media","a1":1,"a2":0},
              {"g0":null,"a1":0,"a2":0}]}
            """)!);
    }

    private CrmContext CreateContext() => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(_client).Options);

    [Fact]
    public async Task Rollup_returns_subtotals_told_apart_by_Grouping()
    {
        await using var context = CreateContext();

        var rows = await context.Accounts
            .GroupBy(a => EF.Functions.Rollup(a.Industry))
            .Select(g => new { Industry = g.Key, Count = g.Count(), IsTotal = EF.Functions.Grouping(g.Key) })
            .ToListAsync();

        Assert.Equal("SELECT Industry g0, COUNT(Id) a1, GROUPING(Industry) a2 FROM Account GROUP BY ROLLUP(Industry)", _soql.Single());
        Assert.Equal([(null, 4, true), ("Energy", 3, false), ("Media", 1, false), (null, 0, false)],
            rows.Select(r => (r.Industry, r.Count, r.IsTotal)));
    }

    [Fact]
    public void Rollup_and_Cube_take_several_fields_and_parents()
    {
        using var context = CreateContext();

        Assert.Equal(
            "SELECT Industry g0, Type g1, SUM(AnnualRevenue) a2, GROUPING(Industry) a3, GROUPING(Type) a4 FROM Account GROUP BY ROLLUP(Industry, Type)",
            context.Accounts
                .GroupBy(a => EF.Functions.Rollup(new { a.Industry, a.Type }))
                .Select(g => new
                {
                    g.Key.Industry,
                    g.Key.Type,
                    Revenue = g.Sum(a => a.AnnualRevenue),
                    AllIndustries = EF.Functions.Grouping(g.Key.Industry),
                    AllTypes = EF.Functions.Grouping(g.Key.Type)
                })
                .ToQueryString());

        Assert.Equal(
            "SELECT Owner.Name g0, Industry g1, COUNT(Id) a2, GROUPING(Owner.Name) a3 FROM Account GROUP BY CUBE(Owner.Name, Industry)",
            context.Accounts
                .GroupBy(a => EF.Functions.Cube(new { Owner = a.Owner!.Name, a.Industry }))
                .Select(g => new { g.Key.Owner, g.Key.Industry, Count = g.Count(), AllOwners = EF.Functions.Grouping(g.Key.Owner) })
                .ToQueryString());

        // With HAVING and ORDER BY, as Salesforce takes them.
        Assert.Equal(
            "SELECT Industry g0, COUNT(Id) a1 FROM Account GROUP BY ROLLUP(Industry) HAVING (COUNT(Id) > 1) ORDER BY Industry ASC",
            context.Accounts
                .GroupBy(a => EF.Functions.Rollup(a.Industry))
                .Select(g => new { g.Key, Count = g.Count() })
                .Where(g => g.Count > 1)
                .OrderBy(g => g.Key)
                .ToQueryString());
    }

    [Fact]
    public void Grouping_works_without_subtotals_too()
    {
        // Salesforce takes GROUPING with a plain GROUP BY (verified against an org): 0 in every row.
        using var context = CreateContext();

        Assert.Equal("SELECT Industry g0, GROUPING(Industry) a1 FROM Account GROUP BY Industry",
            context.Accounts.GroupBy(a => a.Industry).Select(g => new { g.Key, Total = EF.Functions.Grouping(g.Key) }).ToQueryString());
    }

    [Fact]
    public async Task A_non_nullable_key_reads_as_its_default_in_subtotal_rows_and_a_nullable_one_as_null()
    {
        await using var context = CreateContext();
        // The rows' g0 are null (the subtotals), "Energy" and "Media": read as years, that's 0 or null.
        _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ => JsonSerializer.Deserialize<SalesforceQueryResult>("""
            {"totalSize":2,"done":true,"records":[{"g0":null,"a1":4},{"g0":2026,"a1":4}]}
            """)!);

        var years = await context.Accounts.GroupBy(a => EF.Functions.Rollup(a.CreatedDate.Year)).Select(g => new { g.Key, Count = g.Count() }).ToListAsync();
        var nullable = await context.Accounts.GroupBy(a => EF.Functions.Rollup((int?)a.CreatedDate.Year)).Select(g => new { g.Key, Count = g.Count() }).ToListAsync();

        Assert.Equal([0, 2026], years.Select(y => y.Key));
        Assert.Equal([null, 2026], nullable.Select(y => y.Key));
        Assert.Equal("SELECT CALENDAR_YEAR(CreatedDate) g0, COUNT(Id) a1 FROM Account GROUP BY ROLLUP(CALENDAR_YEAR(CreatedDate))", _soql[1]);
    }

    [Fact]
    public void A_field_twice_in_the_key_is_grouped_once()
    {
        using var context = CreateContext();

        Assert.StartsWith("SELECT Industry g0, COUNT(Id) a1 FROM Account GROUP BY ROLLUP(Industry)",
            context.Accounts.GroupBy(a => EF.Functions.Rollup(new { a.Industry, Again = a.Industry }))
                .Select(g => new { g.Key.Industry, g.Key.Again, Count = g.Count() }).ToQueryString());
    }

    [Fact]
    public void What_SOQL_doesn_t_take_fails_clearly()
    {
        using var context = CreateContext();

        Assert.Contains("takes at most 3 fields, not 4", Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.GroupBy(a => EF.Functions.Rollup(new { a.Industry, a.Type, a.Name, a.Rating }))
                .Select(g => new { g.Key, Count = g.Count() }).ToQueryString()).Message);

        Assert.Contains("GROUPING takes a field, not CALENDAR_YEAR(CreatedDate)", Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.GroupBy(a => EF.Functions.Rollup(a.CreatedDate.Year))
                .Select(g => new { g.Key, Total = EF.Functions.Grouping(g.Key) }).ToQueryString()).Message);

        Assert.Contains("needs a field of the group's key", Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.GroupBy(a => EF.Functions.Rollup(a.Industry))
                .Select(g => new { g.Key, Total = EF.Functions.Grouping(g.Max(a => a.Name)) }).ToQueryString()).Message);

        Assert.Contains("can only be the whole key of GroupBy", Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.Select(a => EF.Functions.Rollup(a.Industry)).ToQueryString()).Message);

        Assert.Contains("can only be selected from a group", Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.Where(a => EF.Functions.Grouping(a.Industry)).ToQueryString()).Message);
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? Industry { get; set; }
        public string? Type { get; set; }
        public string? Rating { get; set; }
        public decimal? AnnualRevenue { get; set; }
        public DateTime CreatedDate { get; set; }
        public string? OwnerId { get; set; }
        public User? Owner { get; set; }
    }

    private class User
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
    }
}
