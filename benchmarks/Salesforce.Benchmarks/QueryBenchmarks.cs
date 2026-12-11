using System.Text;
using System.Text.Json;
using BenchmarkDotNet.Attributes;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Salesforce.EntityFrameworkCore;
using Salesforce.Rest;

namespace Salesforce.Benchmarks;

/// <summary>LINQ queries: translation (cached after the first run), SOQL generation and materialization.</summary>
[MemoryDiagnoser]
public class QueryBenchmarks
{
    private ISalesforceClient _client = null!;
    private SalesforceQueryResult _page = null!;

    [Params(200, 2000)]
    public int Records { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        var records = new StringBuilder();
        for (var i = 0; i < Records; i++)
        {
            records.Append(i == 0 ? "" : ",").Append($$"""
                {"attributes":{"type":"Account"},"Id":"001{{i:D15}}","Name":"Account {{i}}","Industry":"Energy",
                 "AnnualRevenue":{{i * 1000}},"CreatedDate":"2026-12-01T10:00:00.000+0000","BillingCity":"Paris","BillingCountry":"France",
                 "Owner":{"Name":"Ann"} }
                """);
        }

        _page = JsonSerializer.Deserialize<SalesforceQueryResult>($$"""{"totalSize":{{Records}},"done":true,"records":[{{records}}]}""")!;
        _client = Substitute.For<ISalesforceClient>();
        _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ => _page);
    }

    private CrmContext CreateContext() => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(_client).Options);

    [Benchmark(Baseline = true)]
    public async Task<int> Tracked_entities()
    {
        await using var context = CreateContext();
        return (await context.Accounts.Where(a => a.Industry == "Energy").ToListAsync()).Count;
    }

    [Benchmark]
    public async Task<int> No_tracking()
    {
        await using var context = CreateContext();
        return (await context.Accounts.AsNoTracking().Where(a => a.Industry == "Energy").ToListAsync()).Count;
    }

    [Benchmark]
    public async Task<int> Projection_with_a_parent_field()
    {
        await using var context = CreateContext();
        var industry = "Energy";
        return (await context.Accounts.Where(a => a.Industry == industry && a.AnnualRevenue > 0)
            .OrderBy(a => a.Name)
            .Select(a => new { a.Id, a.Name, Owner = a.Owner!.Name, a.BillingAddress.City })
            .ToListAsync()).Count;
    }

    private sealed class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Account>(b =>
            {
                b.ComplexProperty(a => a.BillingAddress).HasSalesforceFieldPrefix("Billing");
                b.HasOne(a => a.Owner).WithMany().HasForeignKey(a => a.OwnerId);
            });
    }

    private sealed class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? Industry { get; set; }
        public decimal? AnnualRevenue { get; set; }
        public DateTime CreatedDate { get; set; }
        public Address BillingAddress { get; set; } = new();
        public string? OwnerId { get; set; }
        public User? Owner { get; set; }
    }

    private sealed class Address
    {
        public string? City { get; set; }
        public string? Country { get; set; }
    }

    private sealed class User
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
    }
}
