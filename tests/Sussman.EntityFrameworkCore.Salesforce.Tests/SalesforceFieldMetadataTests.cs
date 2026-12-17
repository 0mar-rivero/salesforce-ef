using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>
/// Field facts the model carries from the org's describe: fields Salesforce can't group by (<c>IsSalesforceGroupable(false)</c>,
/// <c>[SalesforceGroupable(false)]</c>), lookups their names don't tell (<c>IsSalesforceReference</c>), and enums mapped to
/// text fields (<c>IsSalesforcePicklist(false)</c>).
/// </summary>
public class SalesforceFieldMetadataTests
{
    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();

    private CrmContext CreateContext() => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(_client).Options);

    [Fact]
    public async Task A_GROUP_BY_of_a_field_Salesforce_can_t_group_by_is_refused_before_it_s_sent()
    {
        await using var context = CreateContext();

        // Salesforce: "field 'TotalOpportunityQuantity' can not be grouped in a query call" (MALFORMED_QUERY, checked in an org).
        var grouped = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            context.Opportunities.GroupBy(o => o.Quantity).Select(g => new { g.Key, Count = g.Count() }).ToListAsync());
        Assert.Contains("Salesforce can't group by the field 'TotalOpportunityQuantity'", grouped.Message);
        Assert.Contains("GroupBy by it is sent as SOQL's GROUP BY TotalOpportunityQuantity", grouped.Message);
        Assert.Contains("group on the client after AsEnumerable()", grouped.Message);
        Assert.DoesNotContain(".Date", grouped.Message);

        var distinct = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Opportunities.Select(o => o.Amount).Distinct().ToListAsync());
        Assert.Contains("Salesforce can't group by the field 'Amount'", distinct.Message);
        Assert.Contains("Call Distinct on the client after AsEnumerable()", distinct.Message);

        // Also in a composite key, a parent's field, ROLLUP, and the distinct values a page counts.
        Assert.Contains("'Amount'", Assert.Throws<InvalidOperationException>(() =>
            context.Opportunities.GroupBy(o => new { o.Name, o.Amount }).Select(g => g.Count()).ToQueryString()).Message);
        Assert.Contains("'Account.AnnualRevenue'", Assert.Throws<InvalidOperationException>(() =>
            context.Opportunities.GroupBy(o => o.Account!.AnnualRevenue).Select(g => g.Count()).ToQueryString()).Message);
        Assert.Contains("'Amount'", Assert.Throws<InvalidOperationException>(() =>
            context.Opportunities.GroupBy(o => EF.Functions.Rollup(o.Amount)).Select(g => g.Count()).ToQueryString()).Message);
        Assert.Contains("'Amount'", Assert.Throws<InvalidOperationException>(() =>
            context.Opportunities.Select(o => o.Amount).Distinct().Count()).Message);

        await _client.DidNotReceiveWithAnyArgs().ExecuteSoqlAsync(default!, default);
    }

    [Fact]
    public void A_date_time_s_parts_and_groupable_fields_still_group_and_a_final_GroupBy_groups_on_the_client()
    {
        using var context = CreateContext();

        // CreatedDate is marked by convention (a date/time, as LastModifiedDate and SystemModstamp): its parts group.
        var createdDate = Assert.Throws<InvalidOperationException>(() =>
            context.Opportunities.GroupBy(o => o.CreatedDate).Select(g => g.Count()).ToQueryString()).Message;
        Assert.Contains("'CreatedDate'", createdDate);
        Assert.Contains("Group by a part of it (.Date, sent as DAY_ONLY, or .Year), return the groups", createdDate);
        Assert.Equal("SELECT CALENDAR_YEAR(CreatedDate) g0, COUNT(Id) a1 FROM Opportunity GROUP BY CALENDAR_YEAR(CreatedDate)",
            context.Opportunities.GroupBy(o => o.CreatedDate.Year).Select(g => new { g.Key, Count = g.Count() }).ToQueryString());
        Assert.Equal("SELECT DAY_ONLY(CreatedDate) g0, COUNT(Id) a1 FROM Opportunity GROUP BY DAY_ONLY(CreatedDate)",
            context.Opportunities.GroupBy(o => o.CreatedDate.Date).Select(g => new { g.Key, Count = g.Count() }).ToQueryString());

        // Unmarked fields, and fields marked as groupable over the convention.
        Assert.Equal("SELECT Name g0 FROM Opportunity GROUP BY Name", context.Opportunities.Select(o => o.Name).Distinct().ToQueryString());
        Assert.Equal("SELECT LastModifiedDate g0 FROM Opportunity GROUP BY LastModifiedDate",
            context.Opportunities.Select(o => o.LastModifiedDate).Distinct().ToQueryString());

        // A final GroupBy reads the rows and groups them on the client: no GROUP BY.
        Assert.DoesNotContain("GROUP BY", context.Opportunities.GroupBy(o => o.Amount).ToQueryString());

        // Aggregates of such a field are fine: only GROUP BY isn't.
        Assert.Equal("SELECT Name g0, SUM(Amount) a1 FROM Opportunity GROUP BY Name",
            context.Opportunities.GroupBy(o => o.Name).Select(g => new { g.Key, Total = g.Sum(o => o.Amount) }).ToQueryString());
    }

    [Fact]
    public void Markers_have_attribute_forms_and_fluent_configuration_wins()
    {
        using var context = CreateContext();
        var opportunity = context.Model.FindEntityType(typeof(Opportunity))!;

        Assert.False(opportunity.FindProperty(nameof(Opportunity.Quantity))!.IsSalesforceGroupable());
        Assert.False(opportunity.FindProperty(nameof(Opportunity.Amount))!.IsSalesforceGroupable());
        Assert.False(opportunity.FindProperty(nameof(Opportunity.CreatedDate))!.IsSalesforceGroupable());
        Assert.False(opportunity.FindProperty(nameof(Opportunity.OwnerCreatedDate))!.IsSalesforceGroupable());
        Assert.True(opportunity.FindProperty(nameof(Opportunity.LastModifiedDate))!.IsSalesforceGroupable());
        Assert.True(opportunity.FindProperty(nameof(Opportunity.Name))!.IsSalesforceGroupable());

        // Lookups: the key, foreign keys, marked properties, and unmarked ones named as lookups are.
        Assert.True(opportunity.FindProperty(nameof(Opportunity.Id))!.IsSalesforceReference());
        Assert.True(opportunity.FindProperty(nameof(Opportunity.AccountId))!.IsSalesforceReference());
        Assert.True(opportunity.FindProperty(nameof(Opportunity.Partner))!.IsSalesforceReference());
        Assert.True(opportunity.FindProperty(nameof(Opportunity.OwnerId))!.IsSalesforceReference());
        Assert.False(opportunity.FindProperty(nameof(Opportunity.LegacyId))!.IsSalesforceReference());
        Assert.False(opportunity.FindProperty(nameof(Opportunity.Name))!.IsSalesforceReference());
        Assert.False(opportunity.FindProperty(nameof(Opportunity.Quantity))!.IsSalesforceReference());
    }

    [Fact]
    public void Markers_where_they_mean_nothing_fail_model_validation()
    {
        var exception = Assert.Throws<InvalidOperationException>(() => ModelOf<ReferenceNumberContext>());
        Assert.Contains("'Item.Score' is marked as a lookup ([SalesforceReference] or IsSalesforceReference()), but it isn't stored as text", exception.Message);

        exception = Assert.Throws<InvalidOperationException>(() => ModelOf<ReferenceComplexMemberContext>());
        Assert.Contains("'WithCode.Coded.Code' is marked as a lookup", exception.Message);

        exception = Assert.Throws<InvalidOperationException>(() => ModelOf<UnmarkedForeignKeyContext>());
        Assert.Contains("'Item.AccountId' is marked as not a lookup", exception.Message);
        Assert.Contains("it's a foreign key", exception.Message);

        exception = Assert.Throws<InvalidOperationException>(() => ModelOf<MisplacedContext>());
        Assert.Contains("[SalesforceGroupable] and [SalesforceReference] on 'Misplaced.Account' have no effect: it's a navigation", exception.Message);
    }

    [Fact]
    public void Ranges_of_an_enum_mapped_to_a_text_field_are_refused_as_not_in_the_enum_s_order()
    {
        using var context = CreateContext();

        var text = Assert.Throws<InvalidOperationException>(() => context.Opportunities.Where(o => o.Priority > Level.Low).ToQueryString()).Message;
        Assert.Contains("SOQL compares the text field 'Priority__c' as text ('High' < 'Low'), not in the enum's order: list the values", text);
        var picklist = Assert.Throws<InvalidOperationException>(() => context.Opportunities.Where(o => o.Stage > Level.Low).ToQueryString()).Message;
        Assert.Contains("SOQL compares the picklist 'StageName' as text", picklist);
        Assert.Contains("not consistently for nulls", picklist);

        // Equality is the same for both.
        Assert.EndsWith("WHERE (Priority__c = 'High')", context.Opportunities.Where(o => o.Priority == Level.High).ToQueryString());
    }

    private static Microsoft.EntityFrameworkCore.Metadata.IModel ModelOf<TContext>()
        where TContext : DbContext
    {
        using var context = (TContext)Activator.CreateInstance(typeof(TContext),
            new DbContextOptionsBuilder<TContext>().UseSalesforce(Substitute.For<ISalesforceClient>()).Options)!;
        return context.Model;
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Opportunity> Opportunities => Set<Opportunity>();
        public DbSet<Account> Accounts => Set<Account>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Opportunity>(b =>
            {
                b.Property(o => o.Quantity).HasSalesforceFieldName("TotalOpportunityQuantity").IsSalesforceGroupable(false);
                b.Property(o => o.LastModifiedDate).IsSalesforceGroupable();
                b.Property(o => o.OwnerCreatedDate).HasSalesforceFieldName("Owner.CreatedDate");
                b.Property(o => o.Partner).HasSalesforceFieldName("Partner__c");
                b.Property(o => o.LegacyId).IsSalesforceReference(false);
                b.Property(o => o.Stage).HasSalesforceFieldName("StageName");
                b.Property(o => o.Priority).HasSalesforceFieldName("Priority__c").IsSalesforcePicklist(false);
            });
            modelBuilder.Entity<Account>().Property(a => a.AnnualRevenue).IsSalesforceGroupable(false);
        }
    }

    private class Opportunity
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public DateTime CreatedDate { get; set; }
        public DateTime LastModifiedDate { get; set; }
        public DateTime? OwnerCreatedDate { get; set; }

        [SalesforceGroupable(false)]
        public decimal? Amount { get; set; }

        [SalesforceGroupable(false)]
        public double? Quantity { get; set; }

        public string? AccountId { get; set; }
        public Account? Account { get; set; }

        [SalesforceReference]
        public string? Partner { get; set; }

        [SalesforceReference]
        public string? LegacyId { get; set; }

        public string? OwnerId { get; set; }
        public Level? Stage { get; set; }
        public Level? Priority { get; set; }
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public decimal? AnnualRevenue { get; set; }
    }

    private enum Level
    {
        Low,
        High
    }

    private class ReferenceNumberContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Item> Items => Set<Item>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<Item>().Property(i => i.Score).IsSalesforceReference();
    }

    private class ReferenceComplexMemberContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<WithCode> Items => Set<WithCode>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<WithCode>().ComplexProperty(i => i.Coded);
    }

    private class WithCode
    {
        public string Id { get; set; } = null!;
        public Coded Coded { get; set; } = new();
    }

    private class Coded
    {
        [SalesforceReference]
        public int? Code { get; set; }
    }

    private class UnmarkedForeignKeyContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Item> Items => Set<Item>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Item>(b =>
            {
                b.HasOne<Account>().WithMany().HasForeignKey(i => i.AccountId);
                b.Property(i => i.AccountId).IsSalesforceReference(false);
            });
    }

    private class Item
    {
        public string Id { get; set; } = null!;
        public int? Score { get; set; }
        public string? AccountId { get; set; }
    }

    private class MisplacedContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Misplaced> Items => Set<Misplaced>();
    }

    private class Misplaced
    {
        public string Id { get; set; } = null!;
        public string? AccountId { get; set; }

        [SalesforceGroupable(false), SalesforceReference]
        public Account? Account { get; set; }
    }
}
