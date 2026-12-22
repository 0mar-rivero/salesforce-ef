using Microsoft.EntityFrameworkCore;

namespace Demo;

public class DemoContext(DbContextOptions<DemoContext> options) : DbContext(options)
{
    public DbSet<Account> Accounts => Set<Account>();
    public DbSet<Project> Projects => Set<Project>();
    public DbSet<WorkItem> WorkItems => Set<WorkItem>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Account>(b =>
        {
            b.ToSalesforceObject("Account");
            b.Property(a => a.Tier).HasSalesforceFieldName("EfDemoTier__c").HasMaxLength(20);
        });
        modelBuilder.Entity<Project>(b =>
        {
            b.ToSalesforceObject("EfDemoProject__c");
            b.Property(p => p.Code).HasSalesforceFieldName("Code__c").HasMaxLength(80);
            b.Property(p => p.Budget).HasSalesforceFieldName("Budget__c").HasPrecision(16, 2);
            b.Property(p => p.StartsOn).HasSalesforceFieldName("StartsOn__c");
            b.Property(p => p.IsActive).HasSalesforceFieldName("IsActive__c");
            b.Property(p => p.Status).HasSalesforceFieldName("Status__c").HasConversion<string>();
        });
        modelBuilder.Entity<WorkItem>(b =>
        {
            b.ToSalesforceObject("EfDemoWorkItem__c");
            b.Property(w => w.Notes).HasSalesforceFieldName("Notes__c").HasMaxLength(2000);
            b.Property(w => w.Estimate).HasSalesforceFieldName("Estimate__c").HasPrecision(6, 1);
            b.Property(w => w.ProjectId).HasSalesforceFieldName("Project__c");
            b.HasOne(w => w.Project).WithMany(p => p.WorkItems).HasForeignKey(w => w.ProjectId);
        });
    }
}

public class Account
{
    public string? Id { get; set; }
    public string? Name { get; set; }
    public string? Tier { get; set; }
}

public enum ProjectStatus { Planned, Running, Done }

public class Project
{
    public string? Id { get; set; }
    public string? Name { get; set; }
    public string? Code { get; set; }
    public decimal? Budget { get; set; }
    public DateOnly? StartsOn { get; set; }
    public bool IsActive { get; set; }
    public ProjectStatus? Status { get; set; }
    public List<WorkItem> WorkItems { get; } = [];
}

public class WorkItem
{
    public string? Id { get; set; }
    public string? Name { get; set; }
    public string? Notes { get; set; }
    public decimal? Estimate { get; set; }
    public string? ProjectId { get; set; }
    public Project? Project { get; set; }
}
