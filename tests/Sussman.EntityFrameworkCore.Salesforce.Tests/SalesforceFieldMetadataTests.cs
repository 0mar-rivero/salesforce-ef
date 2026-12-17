using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>
/// Field facts the model carries from the org's describe: fields Salesforce can't group by (<c>IsSalesforceGroupable(false)</c>,
/// <c>[SalesforceGroupable(false)]</c>), filter on or sort by (<c>IsSalesforceFilterable(false)</c>,
/// <c>IsSalesforceSortable(false)</c>), lookups their names don't tell (<c>IsSalesforceReference</c>), and enums mapped to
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
    public async Task A_condition_on_a_field_Salesforce_can_t_filter_on_is_refused_before_it_s_sent()
    {
        await using var context = CreateContext();

        // Salesforce: "field 'Description' can not be filtered in a query call" (INVALID_FIELD, checked in an org).
        var where = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Opportunities.Where(o => o.Description == "x").ToListAsync());
        Assert.Contains("Salesforce can't filter on the field 'Description' (marked with IsSalesforceFilterable(false)", where.Message);
        Assert.Contains("the condition is sent in SOQL's WHERE, which fails with \"field 'Description' can not be filtered in a query call\"", where.Message);
        Assert.Contains("Filter on the client after the query, e.g. .AsEnumerable().Where(...)", where.Message);

        // Any condition on it: null checks, LIKE, a computed checkbox, a parent's field (named in Salesforce's error by its
        // name alone), a negation, an OR.
        foreach (var (query, field) in new (Func<string>, string)[]
                 {
                     (() => context.Opportunities.Where(o => o.Description != null).ToQueryString(), "Description"),
                     (() => context.Opportunities.Where(o => o.Description!.StartsWith("x")).ToQueryString(), "Description"),
                     (() => context.Opportunities.Where(o => o.Description!.Contains("x")).ToQueryString(), "Description"),
                     (() => context.Opportunities.Where(o => o.HasOpenActivity).ToQueryString(), "HasOpenActivity"),
                     (() => context.Opportunities.Where(o => !(o.Name == "a" || o.HasOpenActivity)).ToQueryString(), "HasOpenActivity"),
                     (() => context.Opportunities.Where(o => o.Account!.Description == "x").ToQueryString(), "Account.Description"),
                     // A sortable field Salesforce can't filter on (as Case.Comments).
                     (() => context.Opportunities.Where(o => o.Comments == "x").ToQueryString(), "Comments__c")
                 })
        {
            Assert.Contains($"Salesforce can't filter on the field '{field}'", Assert.Throws<InvalidOperationException>(query).Message);
        }

        Assert.Contains("fails with \"field 'Description' can not be filtered",
            Assert.Throws<InvalidOperationException>(() => context.Opportunities.Where(o => o.Account!.Description == "x").ToQueryString()).Message);

        // Operators with a condition: Count, Any, First, All, and a page's Count (its COUNT() query filters).
        Assert.Contains("'HasOpenActivity'", (await Assert.ThrowsAsync<InvalidOperationException>(() => context.Opportunities.CountAsync(o => o.HasOpenActivity))).Message);
        Assert.Contains("'Description'", (await Assert.ThrowsAsync<InvalidOperationException>(() => context.Opportunities.AnyAsync(o => o.Description == "x"))).Message);
        Assert.Contains("'Description'", (await Assert.ThrowsAsync<InvalidOperationException>(() => context.Opportunities.FirstOrDefaultAsync(o => o.Description == "x"))).Message);
        Assert.Contains("'Description'", (await Assert.ThrowsAsync<InvalidOperationException>(() => context.Opportunities.AllAsync(o => o.Description == "x"))).Message);
        Assert.Contains("'HasOpenActivity'", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            context.Opportunities.OrderBy(o => o.Name).Take(5).CountAsync(o => o.HasOpenActivity))).Message);

        // Children: a semi-join (Any), a child subquery's filter, a count of children; Salesforce rejects a child subquery's
        // only when there are parent records (checked in an org), so it's refused whatever the data.
        Assert.Contains("'Description'", Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.Where(a => a.Opportunities.Any(o => o.Description == "x")).ToQueryString()).Message);
        Assert.Contains("'Description'", Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.Select(a => a.Opportunities.Where(o => o.Description != null).ToList()).ToQueryString()).Message);
        Assert.Contains("'HasOpenActivity'", Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.Select(a => new { a.Name, Open = a.Opportunities.Count(o => o.HasOpenActivity) }).ToQueryString()).Message);
        Assert.Contains("'Description'", Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.Include(a => a.Opportunities.Where(o => o.Description == "x")).ToQueryString()).Message);

        // A date function of such a field: CALENDAR_YEAR(CreatedDate) of a CreatedDate that can't be filtered fails as the
        // field does (checked in an org, on ActivityFieldHistory).
        var year = Assert.Throws<InvalidOperationException>(() => context.Opportunities.Where(o => o.ArchivedAt!.Value.Year == 2024).ToQueryString()).Message;
        Assert.Contains("Salesforce can't filter on the field 'Archived_At__c'", year);
        Assert.Contains("the condition on CALENDAR_YEAR(Archived_At__c) is sent in SOQL's WHERE", year);

        // HAVING: HasOpenActivity groups, but can't be filtered there either (checked in an org).
        var having = Assert.Throws<InvalidOperationException>(() => context.Opportunities.GroupBy(o => o.HasOpenActivity)
            .Select(g => new { g.Key, Count = g.Count() }).Where(g => g.Key).ToQueryString()).Message;
        Assert.Contains("Salesforce can't filter on the field 'HasOpenActivity'", having);
        Assert.Contains("SOQL's HAVING", having);

        await _client.DidNotReceiveWithAnyArgs().ExecuteSoqlAsync(default!, default);
    }

    [Fact]
    public async Task An_ordering_by_a_field_Salesforce_can_t_sort_by_is_refused_before_it_s_sent()
    {
        await using var context = CreateContext();

        // Salesforce: "field 'Description' can not be sorted in a query call" (MALFORMED_QUERY, checked in an org).
        var orderBy = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Opportunities.OrderBy(o => o.Description).ToListAsync());
        Assert.Contains("Salesforce can't sort by the field 'Description' (marked with IsSalesforceSortable(false)", orderBy.Message);
        Assert.Contains("sent as SOQL's ORDER BY Description, which fails with \"field 'Description' can not be sorted in a query call\"", orderBy.Message);
        Assert.Contains("Sort on the client after the query, e.g. .AsEnumerable().OrderBy(...)", orderBy.Message);

        foreach (var (query, field) in new (Func<string>, string)[]
                 {
                     (() => context.Opportunities.OrderByDescending(o => o.HasOpenActivity).ToQueryString(), "HasOpenActivity"),
                     (() => context.Opportunities.OrderBy(o => o.Name).ThenBy(o => o.Description).ToQueryString(), "Description"),
                     (() => context.Opportunities.OrderBy(o => o.Account!.Description).ToQueryString(), "Account.Description"),
                     // Last reverses the ordering, which is refused already.
                     (() => context.Opportunities.OrderBy(o => o.Description).Select(o => o.Name).Last()!, "Description"),
                     // Of children (Salesforce rejects it once there are parent records), and of the groups of a GROUP BY.
                     (() => context.Accounts.Select(a => a.Opportunities.OrderBy(o => o.Description).Select(o => o.Name).ToList()).ToQueryString(), "Description"),
                     (() => context.Opportunities.GroupBy(o => o.HasOpenActivity).Select(g => new { g.Key, Count = g.Count() }).OrderBy(g => g.Key).ToQueryString(),
                         "HasOpenActivity"),
                     (() => context.Opportunities.GroupBy(o => o.HasOpenActivity).OrderBy(g => g.Key).Select(g => new { g.Key, Count = g.Count() }).ToQueryString(),
                         "HasOpenActivity")
                 })
        {
            Assert.Contains($"Salesforce can't sort by the field '{field}'", Assert.Throws<InvalidOperationException>(query).Message);
        }

        await _client.DidNotReceiveWithAnyArgs().ExecuteSoqlAsync(default!, default);
    }

    [Fact]
    public void What_Salesforce_can_do_with_such_fields_still_translates()
    {
        using var context = CreateContext();

        // Selected, grouped (HasOpenActivity groups), and a sortable field that can't be filtered sorts (as Case.Comments).
        Assert.Equal("SELECT Description FROM Opportunity", context.Opportunities.Select(o => o.Description).ToQueryString());
        Assert.Equal("SELECT HasOpenActivity g0, COUNT(Id) a1 FROM Opportunity GROUP BY HasOpenActivity",
            context.Opportunities.GroupBy(o => o.HasOpenActivity).Select(g => new { g.Key, Count = g.Count() }).ToQueryString());
        Assert.EndsWith("ORDER BY Comments__c ASC", context.Opportunities.OrderBy(o => o.Comments).ToQueryString());

        // A filter of a final GroupBy's groups on such a key is applied to the groups on the client, not sent as a WHERE.
        var groups = context.Opportunities.GroupBy(o => o.HasOpenActivity).Where(g => g.Key).ToQueryString();
        Assert.DoesNotContain("WHERE", groups);
        Assert.EndsWith("WHERE (Name = 'a')", context.Opportunities.GroupBy(o => o.Name).Where(g => g.Key == "a").ToQueryString());

        // Fields marked as filterable and sortable (over an attribute) are sent.
        Assert.EndsWith("WHERE (Account.Name = 'x') ORDER BY Account.Name ASC",
            context.Opportunities.Where(o => o.Account!.Name == "x").OrderBy(o => o.Account!.Name).ToQueryString());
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

        // Filterable and sortable: attributes, fluent calls, fluent configuration over an attribute.
        Assert.False(opportunity.FindProperty(nameof(Opportunity.Description))!.IsSalesforceFilterable());
        Assert.False(opportunity.FindProperty(nameof(Opportunity.Description))!.IsSalesforceSortable());
        Assert.False(opportunity.FindProperty(nameof(Opportunity.HasOpenActivity))!.IsSalesforceFilterable());
        Assert.False(opportunity.FindProperty(nameof(Opportunity.HasOpenActivity))!.IsSalesforceSortable());
        Assert.False(opportunity.FindProperty(nameof(Opportunity.Comments))!.IsSalesforceFilterable());
        Assert.True(opportunity.FindProperty(nameof(Opportunity.Comments))!.IsSalesforceSortable());
        var account = context.Model.FindEntityType(typeof(Account))!;
        Assert.True(account.FindProperty(nameof(Account.Name))!.IsSalesforceFilterable());
        Assert.True(account.FindProperty(nameof(Account.Name))!.IsSalesforceSortable());
        Assert.False(account.FindProperty(nameof(Account.Description))!.IsSalesforceFilterable());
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
        Assert.Contains("[SalesforceGroupable], [SalesforceFilterable], [SalesforceSortable] and [SalesforceReference] on 'Misplaced.Account' have no effect: it's a navigation", exception.Message);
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
                b.Property(o => o.HasOpenActivity).IsSalesforceFilterable(false).IsSalesforceSortable(false);
                b.Property(o => o.Comments).HasSalesforceFieldName("Comments__c").IsSalesforceFilterable(false);
                b.Property(o => o.ArchivedAt).HasSalesforceFieldName("Archived_At__c").IsSalesforceFilterable(false).IsSalesforceSortable(false);
            });
            modelBuilder.Entity<Account>(b =>
            {
                b.Property(a => a.AnnualRevenue).IsSalesforceGroupable(false);
                b.Property(a => a.Description).IsSalesforceFilterable(false).IsSalesforceSortable(false);
                b.Property(a => a.Name).IsSalesforceFilterable().IsSalesforceSortable();
            });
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

        [SalesforceFilterable(false), SalesforceSortable(false)]
        public string? Description { get; set; }

        public bool HasOpenActivity { get; set; }

        [SalesforceSortable]
        public string? Comments { get; set; }

        public DateTime? ArchivedAt { get; set; }
    }

    private class Account
    {
        public string Id { get; set; } = null!;

        [SalesforceFilterable(false), SalesforceSortable(false)]
        public string? Name { get; set; }

        public decimal? AnnualRevenue { get; set; }
        public string? Description { get; set; }
        public List<Opportunity> Opportunities { get; set; } = [];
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

        [SalesforceGroupable(false), SalesforceFilterable(false), SalesforceSortable(false), SalesforceReference]
        public Account? Account { get; set; }
    }
}
