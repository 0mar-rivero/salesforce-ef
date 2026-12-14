using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Salesforce.Rest;

namespace Salesforce.EntityFrameworkCore.Tests;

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
