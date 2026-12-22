using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>
/// A <c>string</c> picklist's values listed in the model (<c>IsSalesforcePicklist("Hot", ...)</c>,
/// <c>[SalesforcePicklist("Hot", ...)]</c>), which order it as Salesforce orders a picklist: in the field's order.
/// </summary>
public class SalesforcePicklistOrderTests
{
    [Fact]
    public void The_values_are_carried_by_the_model_from_the_attribute_and_the_fluent_call()
    {
        using var context = new OrderContext(Options<OrderContext>());
        var lead = context.Model.FindEntityType(typeof(Lead))!;

        Assert.Equal(["Hot", "Warm", "Cold"], lead.FindProperty(nameof(Lead.Rating))!.GetSalesforcePicklistValues());
        Assert.Equal(["Web", "Other"], lead.FindProperty(nameof(Lead.LeadSource))!.GetSalesforcePicklistValues());
        Assert.True(lead.FindProperty(nameof(Lead.LeadSource))!.IsSalesforcePicklist());
        // [SalesforcePicklist] without values, and a fluent call without them over the attribute's: marked, not listed.
        Assert.True(lead.FindProperty(nameof(Lead.Status))!.IsSalesforcePicklist());
        Assert.Null(lead.FindProperty(nameof(Lead.Status))!.GetSalesforcePicklistValues());
        // IsSalesforcePicklist(false) unmarks it, values and all.
        Assert.False(lead.FindProperty(nameof(Lead.Industry))!.IsSalesforcePicklist());
        Assert.Null(lead.FindProperty(nameof(Lead.Industry))!.GetSalesforcePicklistValues());
        // A complex type's member.
        var city = lead.FindComplexProperty(nameof(Lead.Address))!.ComplexType.FindProperty(nameof(Address.CountryCode))!;
        Assert.Equal(["US", "CA"], city.GetSalesforcePicklistValues());
    }

    [Fact]
    public void Values_where_they_can_t_order_fail_model_validation()
    {
        // A number is refused as any picklist marker is; an enum's members give its order.
        Assert.Contains("'Item.Score' is marked as a picklist",
            Assert.Throws<InvalidOperationException>(() => new BadContext(Options<BadContext>(), b => b.Property(i => i.Score).IsSalesforcePicklist("1", "2")).Model).Message);
        Assert.Contains("'Item.Level' lists picklist values ([SalesforcePicklist(...)] or IsSalesforcePicklist(...)), but only a string property", Assert.Throws<InvalidOperationException>(
            () => new BadContext(Options<BadContext>(), b => b.Property(i => i.Level).IsSalesforcePicklist("Low", "High")).Model).Message);
        Assert.Contains("'Hot' is listed twice", Assert.Throws<InvalidOperationException>(
            () => new BadContext(Options<BadContext>(), b => b.Property(i => i.Name).IsSalesforcePicklist("Hot", "Cold", "HOT")).Model).Message);
        // Equal as SOQL's = compares text: full case mapping.
        Assert.Contains("'Straße' is listed twice", Assert.Throws<InvalidOperationException>(
            () => new BadContext(Options<BadContext>(), b => b.Property(i => i.Name).IsSalesforcePicklist("Straße", "Weg", "STRASSE")).Model).Message);
        Assert.Contains("one of them is null or empty", Assert.Throws<InvalidOperationException>(
            () => new BadContext(Options<BadContext>(), b => b.Property(i => i.Name).IsSalesforcePicklist("Hot", "")).Model).Message);
    }

    [Fact]
    public void The_order_puts_the_listed_values_first_in_their_order_then_the_others_as_text()
    {
        var order = new SalesforcePicklistOrder(["Hot", "Warm", "Cold"]);
        string?[] values = ["Zesty", "cold", null, "Hot", "lukewarm", "Warm"];

        Assert.Equal([null, "Hot", "Warm", "cold", "lukewarm", "Zesty"], values.Order(order));
        Assert.Equal(["Zesty", "lukewarm", "cold", "Warm", "Hot", null], values.OrderDescending(order));
        Assert.Equal(1, order.Position("WARM"));
        Assert.Null(order.Position("Mild"));
        // The others as Salesforce orders text (SalesforceCollation): punctuation before letters, ASCII letters' case alike.
        Assert.Equal(["Hot", "_x", "mild", "MILDER"], new[] { "MILDER", "mild", "_x", "Hot" }.Order(order));

        // A value equal to a listed one as SOQL's = compares text (full case mapping) sorts as that one.
        var streets = new SalesforcePicklistOrder(["Weg", "Straße"]);
        Assert.Equal(1, streets.Position("STRASSE"));
        Assert.Equal(["Weg", "STRASSE", "Allee"], new[] { "Allee", "STRASSE", "Weg" }.Order(streets));
    }

    [Fact]
    public async Task Listed_values_other_than_the_org_s_active_ones_in_its_order_are_warnings()
    {
        var client = Substitute.For<ISalesforceClient>();
        client.DescribeAsync("Lead", Arg.Any<CancellationToken>()).Returns(new SalesforceObjectDescription
        {
            Name = "Lead",
            Fields = [
                new SalesforceFieldDescription { Name = "Id", Type = "id", Nillable = false, Createable = false, Updateable = false },
                new SalesforceFieldDescription
                {
                    Name = "Rating",
                    Type = "picklist",
                    PicklistValues = [new("Hot"), new("Warm"), new("Old", Active: false), new("Cold")]
                },
                new SalesforceFieldDescription { Name = "LeadSource", Type = "picklist", PicklistValues = [new("Web"), new("Phone"), new("Other")] },
                new SalesforceFieldDescription { Name = "Status", Type = "picklist", PicklistValues = [new("Open"), new("Closed")] },
                new SalesforceFieldDescription { Name = "Industry", Type = "string" },
                new SalesforceFieldDescription { Name = "Company", Type = "string" },
                new SalesforceFieldDescription { Name = "MailingCountryCode", Type = "picklist", PicklistValues = [new("CA"), new("US")] }
            ]
        });
        await using var context = new OrderContext(new DbContextOptionsBuilder<OrderContext>().UseSalesforce(client).Options);

        var issues = (await context.Database.ValidateSalesforceModelAsync()).Issues.Select(i => i.ToString()).ToList();

        // Rating lists the active values (the inactive one, which records may still have, sorts after them as unlisted);
        // Status lists none, so the model doesn't order it. LeadSource misses one, and the address's CountryCode is out of order.
        Assert.Equal(2, issues.Count);
        Assert.Contains(issues, i => i.StartsWith("Warning: Lead.LeadSource:") && i.Contains("missing 'Phone'") && !i.Contains("another order")
                                     && i.Contains("list the active values in the field's order"));
        Assert.Contains(issues, i => i.StartsWith("Warning: Lead.Address.CountryCode:") && i.Contains("another order (the org's is 'CA', 'US')"));
    }

    [Fact]
    public async Task Listed_values_the_org_doesn_t_have_are_warnings()
    {
        var client = Substitute.For<ISalesforceClient>();
        client.DescribeAsync("Lead", Arg.Any<CancellationToken>()).Returns(new SalesforceObjectDescription
        {
            Name = "Lead",
            Fields = [
                new SalesforceFieldDescription { Name = "Id", Type = "id", Nillable = false, Createable = false, Updateable = false },
                new SalesforceFieldDescription { Name = "Rating", Type = "picklist", PicklistValues = [new("Hot"), new("Cold", Active: false)] },
                new SalesforceFieldDescription { Name = "LeadSource", Type = "picklist", PicklistValues = [new("Web"), new("Other")] },
                new SalesforceFieldDescription { Name = "Status", Type = "picklist" },
                new SalesforceFieldDescription { Name = "Industry", Type = "string" },
                new SalesforceFieldDescription { Name = "Company", Type = "string" },
                new SalesforceFieldDescription { Name = "MailingCountryCode", Type = "picklist", PicklistValues = [new("US"), new("CA")] }
            ]
        });
        await using var context = new OrderContext(new DbContextOptionsBuilder<OrderContext>().UseSalesforce(client).Options);

        var issue = Assert.Single((await context.Database.ValidateSalesforceModelAsync()).Issues).ToString();

        Assert.StartsWith("Warning: Lead.Rating:", issue);
        Assert.Contains("'Warm', 'Cold' aren't active values", issue);
    }

    // A model per context (BadContext's differ).
    private static DbContextOptions<TContext> Options<TContext>() where TContext : DbContext
        => new DbContextOptionsBuilder<TContext>().UseSalesforce(Substitute.For<ISalesforceClient>())
            .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, UncachedModels>().Options;

    private sealed class UncachedModels : Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) => new object();
    }

    private class OrderContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Lead> Leads => Set<Lead>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Lead>(b =>
            {
                b.Property(l => l.LeadSource).IsSalesforcePicklist("Web", "Other");
                b.Property(l => l.Status).IsSalesforcePicklist();
                b.Property(l => l.Industry).IsSalesforcePicklist(false);
                b.ComplexProperty(l => l.Address, c =>
                {
                    c.HasSalesforceFieldPrefix("Mailing");
                    c.Property(a => a.CountryCode).IsSalesforcePicklist("US", "CA");
                });
            });
    }

    private class Lead
    {
        public string Id { get; set; } = null!;

        [SalesforcePicklist("Hot", "Warm", "Cold")]
        public string? Rating { get; set; }

        public string? LeadSource { get; set; }

        [SalesforcePicklist]
        public string? Status { get; set; }

        [SalesforcePicklist("Energy")]
        public string? Industry { get; set; }

        public Address Address { get; set; } = new();
    }

    private class Address
    {
        public string? CountryCode { get; set; }
    }

    private class BadContext(DbContextOptions options, Action<Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<Item>> configure) : DbContext(options)
    {
        public DbSet<Item> Items => Set<Item>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<Item>(configure);
    }

    private class Item
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public int? Score { get; set; }
        public Level? Level { get; set; }
    }

    private enum Level { Low, High }
}
