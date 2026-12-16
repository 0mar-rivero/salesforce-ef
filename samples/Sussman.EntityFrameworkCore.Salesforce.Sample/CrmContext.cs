using Microsoft.EntityFrameworkCore;
using Sussman.EntityFrameworkCore.Salesforce;
using Sussman.Salesforce;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Sample;

/// <summary>Standard Salesforce objects: Account, Contact and Opportunity.</summary>
public class CrmContext(DbContextOptions<CrmContext> options) : DbContext(options)
{
    public DbSet<Account> Accounts => Set<Account>();
    public DbSet<Contact> Contacts => Set<Contact>();
    public DbSet<Opportunity> Opportunities => Set<Opportunity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Account>(b =>
        {
            // Compound address field, mapped to BillingStreet, BillingCity, ...
            b.ComplexProperty(a => a.BillingAddress).HasSalesforceFieldPrefix("Billing");

            // Saves fail with DbUpdateConcurrencyException if someone else changed the record meanwhile.
            b.Property(a => a.LastModifiedDate).IsConcurrencyToken();

            // A picklist as a string: its text ranges (string.Compare), which Salesforce evaluates inconsistently, are refused.
            b.Property(a => a.Industry).IsSalesforcePicklist();
        });
        modelBuilder.Entity<Opportunity>().Property(o => o.StageName).IsSalesforcePicklist();
    }
}

public class Account
{
    public string Id { get; set; } = null!;
    public string? Name { get; set; }
    public string? Industry { get; set; }
    public decimal? AnnualRevenue { get; set; }
    public int? NumberOfEmployees { get; set; }
    public Address BillingAddress { get; set; } = new();
    public DateTime CreatedDate { get; set; }
    public DateTime LastModifiedDate { get; set; }
    public List<Contact> Contacts { get; set; } = [];
    public List<Opportunity> Opportunities { get; set; } = [];
}

public record Address
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? Country { get; set; }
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

public class Opportunity
{
    public string Id { get; set; } = null!;
    public string? Name { get; set; }
    public decimal? Amount { get; set; }
    public string? StageName { get; set; }
    public DateOnly CloseDate { get; set; }
    public bool IsWon { get; set; }
    public string? AccountId { get; set; }
    public Account? Account { get; set; }
}
