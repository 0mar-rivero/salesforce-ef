using Microsoft.EntityFrameworkCore;

namespace Sussman.EntityFrameworkCore.Salesforce.WebApi.Sample;

/// <summary>Accounts and their contacts.</summary>
public class CrmContext(DbContextOptions<CrmContext> options) : DbContext(options)
{
    public DbSet<Account> Accounts => Set<Account>();
    public DbSet<Contact> Contacts => Set<Contact>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Account>(b =>
        {
            // Saves fail with DbUpdateConcurrencyException if someone changed the record since it was read (see PUT /accounts).
            b.Property(a => a.LastModifiedDate).IsConcurrencyToken();

            // A picklist as a string: its text ranges (string.Compare), which Salesforce evaluates inconsistently, are refused.
            b.Property(a => a.Industry).IsSalesforcePicklist();
        });
    }
}

public class Account
{
    public string Id { get; set; } = null!;
    public string? Name { get; set; }
    public string? Industry { get; set; }
    public string? Phone { get; set; }
    public DateTime LastModifiedDate { get; set; }
    public List<Contact> Contacts { get; set; } = [];
}

public class Contact
{
    public string Id { get; set; } = null!;
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Email { get; set; }
    public string? AccountId { get; set; }
    public Account? Account { get; set; }
}
