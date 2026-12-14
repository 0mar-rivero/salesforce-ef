using System.Text;
using System.Text.Json;
using BenchmarkDotNet.Attributes;
using Microsoft.EntityFrameworkCore;
using System.Reflection;
using Sussman.EntityFrameworkCore.Salesforce;
using Sussman.Salesforce.Rest;

namespace Sussman.Salesforce.Benchmarks;

/// <summary>LINQ queries: translation (cached after the first run), SOQL generation and materialization.</summary>
[MemoryDiagnoser]
public class QueryBenchmarks
{
    private DbContextOptions<CrmContext> _options = null!;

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
                 "OwnerId":"005000000000001","Owner":{"Name":"Ann"} }
                """);
        }

        var page = JsonSerializer.Deserialize<SalesforceQueryResult>($$"""{"totalSize":{{Records}},"done":true,"records":[{{records}}]}""")!;
        _options = new DbContextOptionsBuilder<CrmContext>().UseSalesforce(PageClient.Create(page)).Options;
    }

    private CrmContext CreateContext() => new(_options);

    /// <summary>A client whose queries all return the page, with no mocking framework's overhead.</summary>
    public class PageClient : DispatchProxy
    {
        private SalesforceQueryResult _page = null!;

        public static ISalesforceClient Create(SalesforceQueryResult page)
        {
            var client = Create<ISalesforceClient, PageClient>();
            ((PageClient)(object)client)._page = page;
            return client;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod?.Name switch
            {
                nameof(ISalesforceClient.ExecuteSoqlAsync) => Task.FromResult(_page),
                _ => throw new NotSupportedException($"{targetMethod?.Name} isn't used by the benchmarks.")
            };
    }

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
