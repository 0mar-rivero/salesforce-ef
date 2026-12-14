using Microsoft.EntityFrameworkCore;

namespace Sussman.EntityFrameworkCore.Salesforce.Events.Sample;

public class EventsContext(DbContextOptions<EventsContext> options) : DbContext(options)
{
    public DbSet<Account> Accounts => Set<Account>();

    /// <summary>The sample's Platform Event (deployed with <c>--setup</c>).</summary>
    public DbSet<SampleMessage> Messages => Set<SampleMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<SampleMessage>(b =>
        {
            b.ToSalesforceObject(SampleMessage.EventName);
            b.Property(m => m.Text).HasSalesforceFieldName("Text__c");
            b.Property(m => m.Count).HasSalesforceFieldName("Count__c");
        });
    }
}

public class Account
{
    public string Id { get; set; } = null!;
    public string? Name { get; set; }
    public string? Industry { get; set; }
    public decimal? AnnualRevenue { get; set; }
}

/// <summary>A Platform Event: received and published like an entity.</summary>
public class SampleMessage
{
    public const string EventName = "EfSample_Message__e";

    public string? Id { get; set; }
    public string? Text { get; set; }
    public decimal? Count { get; set; }
}
