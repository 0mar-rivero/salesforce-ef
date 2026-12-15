using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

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
    public async Task First_and_Single_add_a_LIMIT_unless_the_text_has_one()
    {
        Returns("""{"Id":"001","Name":"Acme"}""");
        await using var context = CreateContext();

        var first = await context.Accounts.FromSoql($"SELECT Id, Name FROM Account ORDER BY Name LIMIT 1").FirstAsync();
        var single = await context.Accounts.FromSoql($"SELECT Id, Name FROM Account WHERE Id = '001'").SingleOrDefaultAsync();

        Assert.Same(first, single);
        Assert.Equal("SELECT Id, Name FROM Account ORDER BY Name LIMIT 1", _executedSoql[0]);
        Assert.Equal("SELECT Id, Name FROM Account WHERE Id = '001' LIMIT 2", _executedSoql[1]);
    }

    [Fact]
    public async Task First_takes_the_first_of_several_rows_and_Single_detects_several()
    {
        // The constructor's mock returns two accounts. The text has its own LIMIT, so rows are counted on the client.
        await using var context = CreateContext();

        var first = await context.Accounts.FromSoql($"SELECT Id, Name FROM Account ORDER BY Name LIMIT 100").FirstAsync();
        Assert.Equal("Acme", first.Name);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            context.Accounts.FromSoql($"SELECT Id, Name FROM Account LIMIT 100").SingleAsync());
        Assert.All(_executedSoql, q => Assert.EndsWith("LIMIT 100", q));
    }

    [Fact]
    public async Task Arguments_are_parameters_so_the_query_is_compiled_once()
    {
        // A cache of its own: EF Core's shared compiled-query cache also counts other tests' queries running in parallel.
        var cache = new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());
        await using var context = new CrmContext(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(_client).UseMemoryCache(cache).Options);
        await context.Accounts.FromSoql($"SELECT Id, Name FROM Account WHERE Name = {"warm-up"}").ToListAsync();
        var cached = cache.Count;
        Assert.True(cached > 0, "The warm-up query should be in EF Core's compiled-query cache.");

        foreach (var name in new[] { "A", "B", "C" })
        {
            await context.Accounts.FromSoql($"SELECT Id, Name FROM Account WHERE Name = {name}").ToListAsync();
        }

        // EF Core's compiled-query cache gained no entries for the new argument values.
        Assert.Equal(cached, cache.Count);
        Assert.Equal("SELECT Id, Name FROM Account WHERE Name = 'C'", _executedSoql[^1]);
    }

    [Fact]
    public void Global_query_filters_apply_to_FromSoql()
    {
        using var context = new FilteredContext(new DbContextOptionsBuilder<FilteredContext>().UseSalesforce(_client).Options);

        context.Accounts.FromSoql($"SELECT Id, Name FROM Account WHERE Industry = 'Energy'").ToList();
        context.Accounts.FromSoql($"SELECT Id, Name FROM Account").IgnoreQueryFilters().ToList();

        Assert.Equal(
            ["SELECT Id, Name FROM Account WHERE (Industry = 'Energy') AND (Name != null)", "SELECT Id, Name FROM Account"],
            _executedSoql);
    }

    private class FilteredContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Account>().HasQueryFilter(a => a.Name != null);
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
    public void LINQ_operators_are_merged_into_the_SOQL()
    {
        using var context = CreateContext();
        var industry = "Energy";
        var name = "Acme";
        var accounts = () => context.Accounts.FromSoql($"SELECT Id, Name FROM Account WHERE Industry = {industry} ORDER BY Name FOR VIEW");

        accounts().Where(a => a.Name == name).ToList();
        accounts().OrderByDescending(a => a.Id).Skip(10).Take(5).ToList();
        context.Accounts.FromSoql($"SELECT Id, Name FROM Account").Where(a => a.Name!.StartsWith("A")).OrderBy(a => a.Name).ToList();

        _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(JsonSerializer.Deserialize<SalesforceQueryResult>("""{"totalSize":7,"done":true,"records":[]}""")!);
        Assert.Equal(7, accounts().Count(a => a.Name != null));

        Assert.Equal(
        [
            "SELECT Id, Name FROM Account WHERE (Industry = 'Energy') AND (Name = 'Acme') ORDER BY Name FOR VIEW",
            "SELECT Id, Name FROM Account WHERE Industry = 'Energy' ORDER BY Id DESC LIMIT 5 OFFSET 10 FOR VIEW",
            "SELECT Id, Name FROM Account WHERE Name LIKE 'A%' ORDER BY Name ASC",
            "SELECT COUNT() FROM Account WHERE (Industry = 'Energy') AND (Name != null)"
        ], _executedSoql);
    }

    [Fact]
    public void WithUserMode_is_not_dropped_when_the_text_has_another_WITH_clause()
    {
        using var context = CreateContext();

        var exception = Assert.Throws<InvalidOperationException>(() => context.Accounts
            .FromSoql($"SELECT Id, Name FROM Account WITH DATA CATEGORY Geography__c AT asia__c").WithUserMode().ToList());
        Assert.Contains("already has 'WITH DATA CATEGORY", exception.Message);

        // Already user mode: kept as is.
        context.Accounts.FromSoql($"SELECT Id, Name FROM Account WITH USER_MODE").WithUserMode().ToList();
        Assert.Equal("SELECT Id, Name FROM Account WITH USER_MODE", _executedSoql.Single());
    }

        [Fact]
    public void Keywords_in_literals_and_subqueries_are_not_clauses()
    {
        using var context = CreateContext();

        context.Accounts
            .FromSoql($"SELECT Id, Name, (SELECT Id FROM Contacts WHERE Title = 'VP' ORDER BY Name) FROM Account WHERE Name != 'LIMIT 5 WHERE x'")
            .Where(a => a.Id != null)
            .ToList();

        Assert.Equal(
            "SELECT Id, Name, (SELECT Id FROM Contacts WHERE Title = 'VP' ORDER BY Name) FROM Account WHERE (Name != 'LIMIT 5 WHERE x') AND (Id != null)",
            _executedSoql.Single());
    }

    [Fact]
    public void Operators_that_would_change_the_SOQL_s_meaning_fail_clearly()
    {
        using var context = CreateContext();

        // A filter after LIMIT would filter the first rows only.
        var exception = Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.FromSoql($"SELECT Id, Name FROM Account LIMIT 10").Where(a => a.Name == "x").ToList());
        Assert.Contains("A filter can't be composed onto this FromSoql query", exception.Message);

        Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.FromSoql($"SELECT Id, Name FROM Account LIMIT 10").Take(5).ToList());
        Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.FromSoql($"SELECT Id, Name FROM Account OFFSET 10").Count());
        Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.FromSoql($"SELECT Id, Name FROM Account").Take(5).Where(a => a.Name == "x").ToList());
        Assert.Empty(_executedSoql);
    }

    [Fact]
    public void Only_queries_are_accepted()
    {
        using var context = CreateContext();

        Assert.Throws<ArgumentException>(() => context.Accounts.FromSoqlRaw("DELETE FROM Account"));
    }

    [Fact]
    public void Semi_joins_composed_onto_FromSoql_stay_at_the_WHERE_s_top_level()
    {
        using var context = CreateContext();

        // Salesforce rejects a semi-join in a parenthesized group of conditions (verified against an org).
        context.Accounts.FromSoql($"SELECT Id, Name FROM Account WHERE Name != 'x'")
            .Where(a => a.Name != "y" && a.Contacts.Any() && a.Name != "z").ToList();
        context.Accounts.FromSoql($"SELECT Id, Name FROM Account WHERE Id IN (SELECT AccountId FROM Contact) AND Name != 'x'")
            .Where(a => a.Name != "y").ToList();
        // Text that only mentions SELECT in a literal keeps its parentheses (it may have an OR).
        context.Accounts.FromSoql($"SELECT Id, Name FROM Account WHERE Name = '(SELECT x' OR Name = 'z'")
            .Where(a => context.Contacts.Select(c => c.AccountId).Contains(a.Id)).ToList();

        Assert.Equal(
        [
            "SELECT Id, Name FROM Account WHERE (Name != 'x') AND (Name != 'y') AND Id IN (SELECT AccountId FROM Contact) AND (Name != 'z')",
            "SELECT Id, Name FROM Account WHERE Id IN (SELECT AccountId FROM Contact) AND Name != 'x' AND (Name != 'y')",
            "SELECT Id, Name FROM Account WHERE (Name = '(SELECT x' OR Name = 'z') AND Id IN (SELECT AccountId FROM Contact)"
        ], _executedSoql);
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
        public DbSet<Contact> Contacts => Set<Contact>();
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public List<Contact> Contacts { get; set; } = [];
    }

    private class Contact
    {
        public string Id { get; set; } = null!;
        public string? AccountId { get; set; }
        public Account? Account { get; set; }
    }
}
