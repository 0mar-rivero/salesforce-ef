using Microsoft.EntityFrameworkCore;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests.Live.Differential;

/// <summary>
/// The model of the save differential tests: writable fields of every kind the provider maps (text, long text, picklists,
/// whole and fractional numbers, currency, dates, date/times as <see cref="DateTime"/> and <see cref="DateTimeOffset"/>,
/// checkboxes, a multi-select picklist, lookups), a store-generated <c>LastModifiedDate</c>, and an account checked for
/// concurrency.
/// </summary>
public class SaveContext(DbContextOptions options) : DbContext(options)
{
    public DbSet<SaveAccount> Accounts => Set<SaveAccount>();
    public DbSet<SaveContact> Contacts => Set<SaveContact>();
    public DbSet<SaveContactTime> ContactTimes => Set<SaveContactTime>();
    public DbSet<SaveOpportunity> Opportunities => Set<SaveOpportunity>();
    public DbSet<SaveQuickText> QuickTexts => Set<SaveQuickText>();
    public DbSet<SaveVersionedAccount> VersionedAccounts => Set<SaveVersionedAccount>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<SaveAccount>(b =>
        {
            b.ToSalesforceObject("Account");
            b.Property(a => a.Industry).IsSalesforcePicklist();
        });
        modelBuilder.Entity<SaveContact>(b =>
        {
            b.ToSalesforceObject("Contact");
            // Salesforce deletes an account's contacts and opportunities with it (as scaffolded).
            b.HasOne(c => c.Account).WithMany(a => a.Contacts).HasForeignKey(c => c.AccountId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<SaveContactTime>().ToSalesforceObject("Contact");
        modelBuilder.Entity<SaveOpportunity>(b =>
        {
            b.ToSalesforceObject("Opportunity");
            b.Property(o => o.StageName).IsSalesforcePicklist();
            b.Property(o => o.Quantity).HasSalesforceFieldName("TotalOpportunityQuantity");
            b.HasOne(o => o.Account).WithMany(a => a.Opportunities).HasForeignKey(o => o.AccountId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<SaveQuickText>().ToSalesforceObject("QuickText");
        modelBuilder.Entity<SaveVersionedAccount>(b =>
        {
            b.ToSalesforceObject("Account");
            b.Property(a => a.LastModifiedDate).IsConcurrencyToken();
        });
    }
}

/// <summary>Accounts by an External ID field (<see cref="LiveSettings.ExternalIdField"/>), for upserts, with their contacts.</summary>
public class SaveUpsertContext(DbContextOptions options) : DbContext(options)
{
    public DbSet<SaveUpsertAccount> Accounts => Set<SaveUpsertAccount>();
    public DbSet<SaveUpsertContact> Contacts => Set<SaveUpsertContact>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<SaveUpsertAccount>(b =>
        {
            b.ToSalesforceObject("Account");
            b.Property(a => a.Code).HasSalesforceFieldName(LiveSettings.ExternalIdField).IsSalesforceExternalId();
        });
        modelBuilder.Entity<SaveUpsertContact>(b =>
        {
            b.ToSalesforceObject("Contact");
            b.HasOne(c => c.Account).WithMany(a => a.Contacts).HasForeignKey(c => c.AccountId);
        });
    }
}

public class SaveAccount
{
    public string Id { get; set; } = null!;
    public string Name { get; set; } = null!;
    public string? Site { get; set; }
    public string? Description { get; set; }
    public string? Industry { get; set; }
    public int? NumberOfEmployees { get; set; }
    public decimal? AnnualRevenue { get; set; }
    public DateTime LastModifiedDate { get; set; }
    public List<SaveContact> Contacts { get; set; } = [];
    public List<SaveOpportunity> Opportunities { get; set; } = [];
}

public class SaveContact
{
    public string Id { get; set; } = null!;
    public string LastName { get; set; } = null!;
    public string? FirstName { get; set; }
    public string? Title { get; set; }
    public string? Department { get; set; }
    public DateOnly? Birthdate { get; set; }
    public DateTimeOffset? EmailBouncedDate { get; set; }
    public string? AccountId { get; set; }
    public SaveAccount? Account { get; set; }
}

/// <summary>A contact's date/time field as a <see cref="DateTime"/>, of any <see cref="DateTimeKind"/>.</summary>
public class SaveContactTime
{
    public string Id { get; set; } = null!;
    public string LastName { get; set; } = null!;
    public DateTime? EmailBouncedDate { get; set; }
}

public class SaveOpportunity
{
    public string Id { get; set; } = null!;
    public string Name { get; set; } = null!;
    public string StageName { get; set; } = null!;
    public DateOnly CloseDate { get; set; }
    public decimal? Amount { get; set; }
    public double? Quantity { get; set; }
    public string? NextStep { get; set; }
    public bool IsPrivate { get; set; }
    public string? AccountId { get; set; }
    public SaveAccount? Account { get; set; }
}

/// <summary>A quick text: its <c>Channel</c> is a multi-select picklist (the only one on the objects the test org's API user can write).</summary>
public class SaveQuickText
{
    public string Id { get; set; } = null!;
    public string Name { get; set; } = null!;
    public string Message { get; set; } = null!;
    public List<string> Channel { get; set; } = [];
}

public class SaveVersionedAccount
{
    public string Id { get; set; } = null!;
    public string Name { get; set; } = null!;
    public string? Site { get; set; }
    public DateTime LastModifiedDate { get; set; }
}

public class SaveUpsertAccount
{
    public string Id { get; set; } = null!;
    public string? Code { get; set; }
    public string Name { get; set; } = null!;
    public string? Site { get; set; }
    public int? NumberOfEmployees { get; set; }
    public List<SaveUpsertContact> Contacts { get; set; } = [];
}

public class SaveUpsertContact
{
    public string Id { get; set; } = null!;
    public string LastName { get; set; } = null!;
    public string? AccountId { get; set; }
    public SaveUpsertAccount? Account { get; set; }
}
