using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>context.Database.ExplainAsync: a LINQ query's SOQL explained by the org.</summary>
public class SalesforceExplainTests
{
    [Fact]
    public async Task A_LINQ_query_is_explained_as_its_SOQL()
    {
        var client = Substitute.For<ISalesforceClient>();
        client.ExplainSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(JsonSerializer.Deserialize<SalesforceQueryExplanation>("""{"plans":[{"leadingOperationType":"TableScan","relativeCost":2.1,"cardinality":9000,"sobjectCardinality":9000,"sobjectType":"Account"}]}""")!);
        await using var context = new CrmContext(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(client).Options);
        var name = "Acme";

        var plan = await context.Database.ExplainAsync(context.Accounts.Where(a => a.Name == name).OrderBy(a => a.Name));

        // The values are in the SOQL explained, as they would be sent.
        await client.Received(1).ExplainSoqlAsync("SELECT Id, Name FROM Account WHERE (Name = 'Acme') ORDER BY Name ASC", Arg.Any<CancellationToken>());
        Assert.False(plan.IsSelective);
        await client.DidNotReceiveWithAnyArgs().ExecuteSoqlAsync(default!, default);
    }

    [Fact]
    public async Task Bulk_queries_are_explained_without_a_job_and_other_contexts_or_deleted_records_are_refused()
    {
        var client = Substitute.For<ISalesforceClient>();
        client.ExplainSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(JsonSerializer.Deserialize<SalesforceQueryExplanation>("""{"sourceQuery":"x"}""")!);
        var bulk = Substitute.For<Sussman.Salesforce.Bulk.ISalesforceBulkClient>();
        await using var context = new CrmContext(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(client, s => s.UseBulkClient(bulk)).Options);
        await using var other = new CrmContext(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(Substitute.For<ISalesforceClient>()).Options);

        var plan = await context.Database.ExplainAsync(context.Accounts.WithBulkApi().Where(a => a.Name == "x"));
        Assert.Empty(plan.Plans);                    // a response without plans
        Assert.False(plan.IsSelective);
        bulk.DidNotReceiveWithAnyArgs().QueryAsync(default!, default, default);

        Assert.Contains("another context's", (await Assert.ThrowsAsync<InvalidOperationException>(() => context.Database.ExplainAsync(other.Accounts))).Message);
        Assert.Contains("queryAll", (await Assert.ThrowsAsync<NotSupportedException>(() => context.Database.ExplainAsync(context.Accounts.IncludeDeleted()))).Message);
    }

    [Fact]
    public async Task A_split_query_is_explained_by_its_least_selective_statement()
    {
        var client = Substitute.For<ISalesforceClient>();
        var calls = 0;
        client.ExplainSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ => JsonSerializer.Deserialize<SalesforceQueryExplanation>(++calls == 2
            ? """{"plans":[{"leadingOperationType":"TableScan","relativeCost":3,"cardinality":1,"sobjectCardinality":1,"sobjectType":"Account"}]}"""
            : """{"plans":[{"leadingOperationType":"Index","relativeCost":0.1,"cardinality":1,"sobjectCardinality":1,"sobjectType":"Account"}]}""")!);
        await using var context = new CrmContext(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(client).Options);
        var names = Enumerable.Range(0, 2000).Select(i => $"Account number {i:D6}").ToList();

        var plan = await context.Database.ExplainAsync(context.Accounts.Where(a => names.Contains(a.Name!)));

        Assert.True(calls > 1);
        Assert.Equal("TableScan", plan.Chosen!.LeadingOperationType);
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
    }
}
