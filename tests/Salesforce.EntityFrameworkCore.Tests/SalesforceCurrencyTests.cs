using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Salesforce.Client;

namespace Salesforce.EntityFrameworkCore.Tests;

/// <summary>Currency literals (USD5000) for filters in multi-currency orgs.</summary>
public class SalesforceCurrencyTests
{
    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();
    private readonly List<string> _executedSoql = [];

    public SalesforceCurrencyTests()
    {
        _client.When(c => c.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call => _executedSoql.Add(call.Arg<string>()));
        _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(JsonSerializer.Deserialize<SalesforceQueryResult>("""{"totalSize":0,"done":true,"records":[]}""")!);
    }

    private CrmContext CreateContext() => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(_client).Options);

    [Fact]
    public void Currency_amounts_become_ISO_prefixed_literals()
    {
        using var context = CreateContext();
        var code = "EUR";
        var amount = 2500.50m;

        _ = context.Opportunities.Where(o => o.Amount > EF.Functions.Currency("USD", 5000)).ToList();
        _ = context.Opportunities.Where(o => o.Amount <= EF.Functions.Currency(code, amount) && o.Name != null).ToList();

        Assert.Equal(
        [
            "SELECT Id, Amount, Name FROM Opportunity WHERE (Amount > USD5000)",
            "SELECT Id, Amount, Name FROM Opportunity WHERE ((Amount <= EUR2500.5) AND (Name != null))"
        ], _executedSoql);
    }

    [Fact]
    public void Invalid_currency_codes_are_rejected()
    {
        using var context = CreateContext();
        var code = "usd OR Name != null";

        var exception = Assert.Throws<InvalidOperationException>(() =>
            context.Opportunities.Where(o => o.Amount > EF.Functions.Currency(code, 1)).ToList());

        Assert.Contains("is not a valid ISO currency code", exception.Message);
        Assert.Empty(_executedSoql);
    }

    [Fact]
    public void Outside_a_query_it_throws()
        => Assert.Throws<InvalidOperationException>(() => EF.Functions.Currency("USD", 1));

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Opportunity> Opportunities => Set<Opportunity>();
    }

    private class Opportunity
    {
        public string Id { get; set; } = null!;
        public decimal? Amount { get; set; }
        public string? Name { get; set; }
    }
}
