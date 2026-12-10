using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Salesforce.Client;

namespace Salesforce.EntityFrameworkCore.Tests;

public class SalesforceFromSoqlTests
{
    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();
    private readonly List<string> _executedSoql = [];
    private readonly List<string> _logs = [];

    public SalesforceFromSoqlTests()
    {
        _client.When(c => c.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call => _executedSoql.Add(call.Arg<string>()));
        Returns("""{"Id":"001","Name":"Acme"}""", """{"Id":"002","Name":"Globex"}""");
    }

    private void Returns(params string[] records)
        => _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => JsonSerializer.Deserialize<SalesforceQueryResult>(
                $$"""{"totalSize":{{records.Length}},"done":true,"records":[{{string.Join(",", records)}}]}""")!);

    private CrmContext CreateContext(bool sensitive = false)
    {
        var builder = new DbContextOptionsBuilder<CrmContext>()
            .UseSalesforce(_client)
            .LogTo(_logs.Add, LogLevel.Information);

        return new CrmContext((sensitive ? builder.EnableSensitiveDataLogging() : builder).Options);
    }

    [Fact]
    public async Task FromSoql_runs_the_query_and_tracks_the_results()
    {
        await using var context = CreateContext();

        var accounts = await context.Accounts.FromSoql($"SELECT Id, Name FROM Account WHERE Industry = 'Energy' FOR VIEW").ToListAsync();

        Assert.Equal("SELECT Id, Name FROM Account WHERE Industry = 'Energy' FOR VIEW", _executedSoql.Single());
        Assert.Equal(["Acme", "Globex"], accounts.Select(a => a.Name));
        Assert.All(accounts, a => Assert.Equal(EntityState.Unchanged, context.Entry(a).State));
    }

    [Fact]
    public async Task Interpolated_values_are_escaped_literals()
    {
        await using var context = CreateContext();
        var name = @"O'Brien\' OR Name != '";
        var since = new DateTime(2024, 1, 15, 0, 0, 0, DateTimeKind.Utc);

        await context.Accounts.FromSoql($"SELECT Id, Name FROM Account WHERE Name = {name} AND CreatedDate > {since}").ToListAsync();

        Assert.Equal(
            @"SELECT Id, Name FROM Account WHERE Name = 'O\'Brien\\\' OR Name != \'' AND CreatedDate > 2024-01-15T00:00:00Z",
            _executedSoql.Single());
    }

    [Fact]
    public async Task Values_are_logged_as_placeholders_unless_sensitive_logging_is_on()
    {
        var name = "Secret Corp";

        await using (var context = CreateContext())
        {
            Assert.Equal("SELECT Id, Name FROM Account WHERE Name = :p0",
                context.Accounts.FromSoql($"SELECT Id, Name FROM Account WHERE Name = {name}").ToQueryString());
            await context.Accounts.FromSoql($"SELECT Id, Name FROM Account WHERE Name = {name}").ToListAsync();
        }

        Assert.Contains(_logs, l => l.Contains("WHERE Name = :p0"));
        Assert.DoesNotContain(_logs, l => l.Contains("Secret Corp"));

        _logs.Clear();
        await using (var context = CreateContext(sensitive: true))
        {
            await context.Accounts.FromSoql($"SELECT Id, Name FROM Account WHERE Name = {name}").ToListAsync();
        }

        Assert.Contains(_logs, l => l.Contains("WHERE Name = 'Secret Corp'"));
    }

    [Fact]
    public async Task Different_values_are_not_served_from_the_same_compiled_query()
    {
        await using var context = CreateContext();

        foreach (var name in new[] { "A", "B" })
        {
            await context.Accounts.FromSoql($"SELECT Id, Name FROM Account WHERE Name = {name}").ToListAsync();
        }

        Assert.Equal(
            ["SELECT Id, Name FROM Account WHERE Name = 'A'", "SELECT Id, Name FROM Account WHERE Name = 'B'"],
            _executedSoql);
    }

    [Fact]
    public async Task FromSoqlRaw_runs_text_as_is()
    {
        await using var context = CreateContext();

        await context.Accounts.FromSoqlRaw("SELECT Id, Name FROM Account WHERE Name LIKE 'A{%}'").ToListAsync();

        Assert.Equal("SELECT Id, Name FROM Account WHERE Name LIKE 'A{%}'", _executedSoql.Single());
    }

    [Fact]
    public async Task First_and_Single_work_without_changing_the_text()
    {
        Returns("""{"Id":"001","Name":"Acme"}""");
        await using var context = CreateContext();

        var first = await context.Accounts.FromSoql($"SELECT Id, Name FROM Account ORDER BY Name LIMIT 1").FirstAsync();
        var single = await context.Accounts.FromSoql($"SELECT Id, Name FROM Account WHERE Id = '001'").SingleOrDefaultAsync();

        Assert.Same(first, single);
        Assert.Equal("SELECT Id, Name FROM Account ORDER BY Name LIMIT 1", _executedSoql[0]);
        Assert.Equal("SELECT Id, Name FROM Account WHERE Id = '001'", _executedSoql[1]);
    }

    [Fact]
    public async Task Projections_are_applied_to_the_rows()
    {
        await using var context = CreateContext();

        var names = await context.Accounts.FromSoql($"SELECT Id, Name FROM Account").Select(a => a.Name).ToListAsync();

        Assert.Equal(["Acme", "Globex"], names);
        Assert.Equal("SELECT Id, Name FROM Account", _executedSoql.Single());
    }

    [Fact]
    public async Task Fields_missing_from_the_query_give_actionable_error()
    {
        Returns("""{"Id":"001"}""");
        await using var context = CreateContext();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            context.Accounts.FromSoql($"SELECT Id FROM Account").ToListAsync());

        Assert.Contains("didn't select field 'Name'", exception.Message);
    }

    [Fact]
    public void Composing_LINQ_operators_fails_clearly()
    {
        using var context = CreateContext();

        Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.FromSoql($"SELECT Id, Name FROM Account").Where(a => a.Name == "x").ToList());
        Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.FromSoql($"SELECT Id, Name FROM Account").Count());
        Assert.Empty(_executedSoql);
    }

    [Fact]
    public void Only_queries_are_accepted()
    {
        using var context = CreateContext();

        Assert.Throws<ArgumentException>(() => context.Accounts.FromSoqlRaw("DELETE FROM Account"));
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
