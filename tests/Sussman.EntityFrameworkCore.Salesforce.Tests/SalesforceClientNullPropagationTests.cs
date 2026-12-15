using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.TestUtilities;
using NSubstitute;
using Sussman.EntityFrameworkCore.Salesforce.Query.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Testing;
using Sussman.EntityFrameworkCore.Salesforce.TestUtilities;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>
/// Members and methods of a value read from Salesforce, evaluated on the client in a projection (<c>c.Title.Length</c>):
/// null for a null value, as EF Core's relational providers return them, in both in-memory evaluators (the in-memory org
/// and the specification tests' evaluator). They threw <see cref="NullReferenceException"/>.
/// </summary>
public class SalesforceClientNullPropagationTests
{
    public static TheoryData<string> Evaluators => ["org", "spec"];

    // Acme: Doe ("Manager"), Moe (no title); Beta: none.
    private static CrmContext CreateContext(string evaluator)
    {
        if (evaluator == "org")
        {
            var org = new InMemorySalesforceOrg();
            foreach (var account in SpecData.Accounts)
            {
                org.Add("Account", new Dictionary<string, object?> { ["Id"] = account.Id, ["Name"] = account.Name });
            }

            foreach (var contact in SpecData.Contacts)
            {
                org.Add("Contact", new Dictionary<string, object?>
                {
                    ["Id"] = contact.Id, ["LastName"] = contact.LastName, ["Title"] = contact.Title, ["AccountId"] = contact.AccountId,
                });
            }

            return new CrmContext(new DbContextOptionsBuilder<CrmContext>().UseSalesforceInMemory(org).Options);
        }

        return new CrmContext(new DbContextOptionsBuilder<CrmContext>()
            .UseSalesforce(Substitute.For<ISalesforceClient>())
            .ReplaceService<ISalesforceQueryExecutor, SpecExecutor>()
            .Options);
    }

    [Theory]
    [MemberData(nameof(Evaluators))]
    public async Task A_member_of_a_null_field_is_null(string evaluator)
    {
        await using var context = CreateContext(evaluator);

        var query = context.Contacts.OrderBy(c => c.LastName).Select(c => new
        {
            Length = (int?)c.Title!.Length,
            Index = (int?)c.Title!.IndexOf(""),
            Upper = c.Title!.ToUpperInvariant(),
            Trimmed = (int?)c.Title!.Trim().Length,
            HasTitle = c.Title != null,
        });

        Assert.Equal("SELECT Title FROM Contact ORDER BY LastName ASC", query.ToQueryString());
        Assert.Equal(
            [(7, 0, "MANAGER", 7, true), (null, null, null, null, false)],
            (await query.ToListAsync()).Select(r => (r.Length, r.Index, r.Upper, r.Trimmed, r.HasTitle)));
    }

    [Theory]
    [MemberData(nameof(Evaluators))]
    public async Task A_non_nullable_member_of_a_null_field_throws_as_relational_providers_do(string evaluator)
    {
        await using var context = CreateContext(evaluator);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => context.Contacts.Select(c => new { c.Title!.Length }).ToListAsync());
        // "Nullable object must have a value." (.NET 11: "Cannot read the Value property of a Nullable object ...").
        Assert.Contains("Nullable object", error.Message);
    }

    [Theory]
    [MemberData(nameof(Evaluators))]
    public async Task A_member_of_a_missing_child_s_value_is_null(string evaluator)
    {
        await using var context = CreateContext(evaluator);

        var query = context.Accounts.OrderBy(a => a.Name)
            .Select(a => (int?)a.Contacts.OrderBy(c => c.LastName).Select(c => c.Title).FirstOrDefault()!.Length);

        Assert.Equal([7, null], await query.ToListAsync());
    }

    [Fact]
    public async Task Members_evaluated_after_AsEnumerable_keep_LINQ_s_semantics()
    {
        await using var context = CreateContext("org");

        Assert.Throws<NullReferenceException>(() => context.Contacts.AsEnumerable().Select(c => c.Title!.Length).ToList());
    }

    private sealed class SpecExecutor() : InMemorySoqlExecutor(new SpecData());

    private sealed class SpecData : ISetSource
    {
        public static readonly Account[] Accounts =
        [
            new() { Id = "001000000000001AAA", Name = "Acme" },
            new() { Id = "001000000000002AAA", Name = "Beta" },
        ];

        public static readonly Contact[] Contacts =
        [
            new() { Id = "003000000000001AAA", LastName = "Doe", Title = "Manager", AccountId = Accounts[0].Id },
            new() { Id = "003000000000002AAA", LastName = "Moe", AccountId = Accounts[0].Id },
        ];

        public IQueryable<TEntity> Set<TEntity>()
            where TEntity : class
            => (typeof(TEntity) == typeof(Account) ? Accounts.Cast<TEntity>() : Contacts.Cast<TEntity>()).AsQueryable();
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
        public string? LastName { get; set; }
        public string? Title { get; set; }
        public string? AccountId { get; set; }
        public Account? Account { get; set; }
    }
}
