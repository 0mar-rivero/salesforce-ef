using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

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

    [Fact]
    public async Task The_quick_start_save_posts_the_account_and_reads_its_Id_back()
    {
        var client = Substitute.For<ISalesforceClient>();
        IReadOnlyList<SalesforceCompositeSubrequest>? sent = null;
        client.ExecuteCompositeAsync(Arg.Do<IReadOnlyList<SalesforceCompositeSubrequest>>(r => sent = r), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlyList<SalesforceCompositeSubresponse>)call.Arg<IReadOnlyList<SalesforceCompositeSubrequest>>()
                .Select(r => new SalesforceCompositeSubresponse(r.ReferenceId, 201,
                    System.Text.Json.JsonDocument.Parse("""{"id":"001NEW","success":true}""").RootElement.Clone()))
                .ToList());
        await using var context = new CrmContext(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(client).Options);
        var account = new Account { Name = "Acme", Industry = "Energy" };

        context.Accounts.Add(account);
        await context.SaveChangesAsync();

        Assert.Equal([("POST", "sobjects/Account")], sent!.Select(r => (r.Method, r.Url)));
        Assert.Equal("001NEW", account.Id);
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
