using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.TestUtilities;
using NSubstitute;
using Sussman.EntityFrameworkCore.Salesforce.Query.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Testing;
using Sussman.EntityFrameworkCore.Salesforce.TestUtilities;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>
/// Null lookups in IN lists, semi-joins and anti-joins, in both in-memory evaluators (the in-memory org and the
/// specification tests' evaluator). Salesforce matches a null to a null, as LINQ does (verified against an org, see
/// the live test <c>Null_lookups_in_semi_joins_and_anti_joins</c>).
/// </summary>
public class SalesforceNullLookupTests
{
    public static TheoryData<string> Evaluators => ["org", "spec"];

    private static NullContext CreateContext(string evaluator, out string acmeId)
    {
        if (evaluator == "org")
        {
            var org = new InMemorySalesforceOrg();
            var acme = org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Acme" });
            var other = org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Other" });
            org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Lonely" });
            org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Doe", ["AccountId"] = acme });
            org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Zed", ["AccountId"] = other });
            org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Nobody" });
            org.Add("Opportunity", new Dictionary<string, object?> { ["Name"] = "Big", ["AccountId"] = other });
            org.Add("Opportunity", new Dictionary<string, object?> { ["Name"] = "Orphan" });
            acmeId = acme;
            return new NullContext(new DbContextOptionsBuilder<NullContext>().UseSalesforceInMemory(org).Options);
        }

        acmeId = SpecData.AcmeId;
        return new NullContext(new DbContextOptionsBuilder<NullContext>()
            .UseSalesforce(Substitute.For<ISalesforceClient>())
            .ReplaceService<ISalesforceQueryExecutor, SpecExecutor>()
            .Options);
    }

    private static async Task<string[]> Names(IQueryable<Contact> contacts)
        => (await contacts.Select(c => c.LastName!).ToListAsync()).Order().ToArray();

    [Theory]
    [MemberData(nameof(Evaluators))]
    public async Task A_null_lookup_is_NOT_IN_a_query_of_Ids(string evaluator)
    {
        await using var context = CreateContext(evaluator, out _);

        var orphans = context.Contacts.Where(c => !context.Accounts.Any(a => a.Id == c.AccountId));
        Assert.EndsWith("WHERE AccountId NOT IN (SELECT Id FROM Account)", orphans.ToQueryString());
        Assert.Equal(["Nobody"], await Names(orphans));
        Assert.Equal(["Doe", "Zed"], await Names(context.Contacts.Where(c => context.Accounts.Select(a => a.Id).Contains(c.AccountId!))));
    }

    [Theory]
    [MemberData(nameof(Evaluators))]
    public async Task A_null_lookup_matches_a_null_in_the_inner_query(string evaluator)
    {
        await using var context = CreateContext(evaluator, out _);
        var accounts = context.Opportunities.Select(o => o.AccountId);

        Assert.Equal(["Nobody", "Zed"], await Names(context.Contacts.Where(c => accounts.Contains(c.AccountId))));
        Assert.Equal(["Doe"], await Names(context.Contacts.Where(c => !accounts.Contains(c.AccountId))));
    }

    [Theory]
    [MemberData(nameof(Evaluators))]
    public async Task A_null_in_an_IN_list_matches_a_null_lookup(string evaluator)
    {
        await using var context = CreateContext(evaluator, out var acme);
        List<string?> withNull = [null, acme];
        List<string?> onlyAcme = [acme];

        Assert.Equal(["Doe", "Nobody"], await Names(context.Contacts.Where(c => withNull.Contains(c.AccountId))));
        Assert.Equal(["Zed"], await Names(context.Contacts.Where(c => !withNull.Contains(c.AccountId))));
        Assert.Equal(["Nobody", "Zed"], await Names(context.Contacts.Where(c => !onlyAcme.Contains(c.AccountId))));

        var inline = context.Contacts.Where(c => new[] { null, acme }.Contains(c.AccountId));
        Assert.Contains("AccountId IN (null, ", inline.ToQueryString());
        Assert.Equal(["Doe", "Nobody"], await Names(inline));
        Assert.Equal(["Zed"], await Names(context.Contacts.Where(c => !new[] { null, acme }.Contains(c.AccountId))));
    }

    [Fact]
    public async Task A_null_in_a_long_IN_list_split_into_queries_matches_a_null_lookup()
    {
        await using var context = CreateContext("org", out var acme);
        var ids = Enumerable.Range(0, 1200).Select(i => (string?)$"001{i:D15}").Append(null).Append(acme).ToList();

        Assert.Equal(["Doe", "Nobody"], await Names(context.Contacts.Where(c => c.LastName != null && ids.Contains(c.AccountId))));
    }

    private sealed class SpecExecutor() : InMemorySoqlExecutor(new SpecData());

    private sealed class SpecData : ISetSource
    {
        public const string AcmeId = "001000000000001AAA";
        private const string OtherId = "001000000000002AAA";

        private static readonly Account[] Accounts =
        [
            new() { Id = AcmeId, Name = "Acme" },
            new() { Id = OtherId, Name = "Other" },
            new() { Id = "001000000000003AAA", Name = "Lonely" },
        ];

        private static readonly Contact[] Contacts =
        [
            new() { Id = "003000000000001AAA", LastName = "Doe", AccountId = AcmeId },
            new() { Id = "003000000000002AAA", LastName = "Zed", AccountId = OtherId },
            new() { Id = "003000000000003AAA", LastName = "Nobody" },
        ];

        private static readonly Opportunity[] Opportunities =
        [
            new() { Id = "006000000000001AAA", Name = "Big", AccountId = OtherId },
            new() { Id = "006000000000002AAA", Name = "Orphan" },
        ];

        public IQueryable<TEntity> Set<TEntity>()
            where TEntity : class
            => (typeof(TEntity) == typeof(Account) ? Accounts.Cast<TEntity>()
                : typeof(TEntity) == typeof(Contact) ? Contacts.Cast<TEntity>()
                : Opportunities.Cast<TEntity>()).AsQueryable();
    }

    private class NullContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
        public DbSet<Contact> Contacts => Set<Contact>();
        public DbSet<Opportunity> Opportunities => Set<Opportunity>();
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
        public string? LastName { get; set; }
        public string? AccountId { get; set; }
        public Account? Account { get; set; }
    }

    private class Opportunity
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? AccountId { get; set; }
        public Account? Account { get; set; }
    }
}
