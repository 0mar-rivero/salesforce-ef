using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Salesforce.Rest;

namespace Salesforce.EntityFrameworkCore.Tests;

/// <summary>The README's quick start sends what it says.</summary>
public class ReadmeExampleTests
{
    [Fact]
    public async Task The_quick_start_query_sends_what_it_says()
    {
        var client = Substitute.For<ISalesforceClient>();
        string? sent = null;
        client.ExecuteSoqlAsync(Arg.Do<string>(q => sent = q), Arg.Any<CancellationToken>())
            .Returns(new SalesforceQueryResult(0, true, null, []));
        await using var context = new CrmContext(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(client).Options);

        await context.Accounts.Where(a => a.Industry == "Energy").OrderBy(a => a.Name).Take(10).ToListAsync();

        Assert.Equal("SELECT Id, Industry, Name FROM Account WHERE (Industry = 'Energy') ORDER BY Name ASC LIMIT 10", sent);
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
    }
}
