using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Sussman.Salesforce;
using Sussman.Salesforce.Rest;
#if !NET11_0_OR_GREATER
using Xunit.Abstractions; // xunit v3 (EF Core 11) has ITestOutputHelper in Xunit
#endif

namespace Sussman.EntityFrameworkCore.Salesforce.Tests.Live;

/// <summary>
/// Read-only checks that SOQL compares a field only with a literal: not with another field of the row, its parent's,
/// nor (in a child subquery or a semi-join) the enclosing row's.
/// </summary>
[Trait("Category", "Live")]
public class LiveFieldComparisonTests(ITestOutputHelper output)
{
    private static readonly string[] FieldComparisons =
    [
        "SELECT Id FROM Contact WHERE OwnerId = OwnerId LIMIT 1",
        "SELECT Id FROM Contact WHERE LastName = Account.Name LIMIT 1",
        "SELECT Id FROM Contact WHERE CreatedDate > Account.CreatedDate LIMIT 1",
        "SELECT Id FROM Contact WHERE AccountId = Account.Id LIMIT 1",
        "SELECT Id, (SELECT Id FROM Contacts WHERE OwnerId = Account.OwnerId) FROM Account LIMIT 1",
        "SELECT Id, (SELECT Id FROM Contacts WHERE CreatedDate > Account.CreatedDate) FROM Account LIMIT 1",
        "SELECT a.Id, (SELECT Id FROM a.Contacts WHERE LastName = a.Name) FROM Account a LIMIT 1",
        "SELECT Id FROM Account WHERE Id IN (SELECT AccountId FROM Contact WHERE OwnerId = Account.OwnerId) LIMIT 1",
    ];

    [LiveFact]
    public async Task Fields_are_compared_with_literals_only()
    {
        using var services = LiveSettings.CreateServices();
        var client = services.GetRequiredService<ISalesforceClient>();

        var codes = new List<string?>();
        foreach (var soql in FieldComparisons)
        {
            try
            {
                await client.ExecuteSoqlAsync(soql);
                output.WriteLine($"{soql} => accepted");
                codes.Add("accepted");
            }
            catch (SalesforceApiException error)
            {
                output.WriteLine($"{soql} => {error.ErrorCode}: {error.Message}");
                codes.Add(error.ErrorCode);
            }
        }

        Assert.All(codes, code => Assert.Equal("MALFORMED_QUERY", code));
    }

    [LiveFact]
    public async Task A_child_subquery_reads_the_childs_parent_fields()
    {
        using var services = LiveSettings.CreateServices();
        var client = services.GetRequiredService<ISalesforceClient>();

        // The parent path of the child (Account.Name) is the enclosing row's field read through the child.
        var result = await client.ExecuteSoqlAsync("SELECT Id, (SELECT Id, Account.Name FROM Contacts WHERE Account.Name != null) FROM Account LIMIT 1");

        Assert.True(result.TotalSize >= 0);
    }

    [LiveFact]
    public async Task Children_compared_with_their_parents_fields_are_compared_on_the_client()
    {
        await using var context = new CrmContext(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(LiveSettings.CreateConfig()).Options);
        var client = context.GetInfrastructure().GetRequiredService<ISalesforceClient>();

        // An account of this run's, with a contact created with it and one a second later (dates are to the second).
        var account = new Account { Name = LiveSettings.RecordPrefix + Guid.NewGuid().ToString("N")[..12] };
        context.Add(account);
        await context.SaveChangesAsync();
        try
        {
            context.Add(new Contact { LastName = account.Name, AccountId = account.Id });
            await context.SaveChangesAsync();
            await Task.Delay(TimeSpan.FromSeconds(1.5));
            context.Add(new Contact { LastName = account.Name, AccountId = account.Id });
            await context.SaveChangesAsync();
            context.ChangeTracker.Clear();

            // Compared in LINQ to objects, after reading them plainly.
            var plain = await context.Accounts.AsNoTracking().Where(a => a.Id == account.Id)
                .Select(a => new { a.OwnerId, a.CreatedDate, Contacts = a.Contacts.ToList() }).SingleAsync();
            var expected = (
                SameOwner: plain.Contacts.Count(c => c.OwnerId == plain.OwnerId),
                Later: plain.Contacts.Where(c => c.CreatedDate > plain.CreatedDate).Select(c => c.Id).Order().ToList());

            var row = await context.Accounts.Where(a => a.Id == account.Id)
                .Select(a => new
                {
                    SameOwner = a.Contacts.Count(c => c.OwnerId == a.OwnerId),
                    Later = a.Contacts.Where(c => c.CreatedDate > a.CreatedDate).Select(c => c.Id).ToList()
                })
                .SingleAsync();

            output.WriteLine($"{row.SameOwner} contacts with the account's owner, {row.Later.Count} created after it.");
            Assert.Equal(2, expected.SameOwner);
            Assert.NotEmpty(expected.Later);
            Assert.Equal(expected.SameOwner, row.SameOwner);
            Assert.Equal(expected.Later, row.Later.Order());
        }
        finally
        {
            // Deleting the account deletes its contacts.
            await client.DeleteAsync("Account", account.Id);
        }
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Account>().HasOne<User>().WithMany().HasForeignKey(a => a.OwnerId);
            modelBuilder.Entity<Contact>().HasOne<User>().WithMany().HasForeignKey(c => c.OwnerId);
        }
    }

    private class User
    {
        public string Id { get; set; } = null!;
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? OwnerId { get; set; }
        public DateTime CreatedDate { get; set; }
        public List<Contact> Contacts { get; set; } = [];
    }

    private class Contact
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public string? OwnerId { get; set; }
        public string? AccountId { get; set; }
        public DateTime CreatedDate { get; set; }
    }
}
