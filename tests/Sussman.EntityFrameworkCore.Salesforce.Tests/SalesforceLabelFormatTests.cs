using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>EF.Functions.ToLabel (picklist labels, toLabel()) and EF.Functions.Format (FORMAT()).</summary>
public class SalesforceLabelFormatTests
{
    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();
    private readonly List<string> _soql = [];

    public SalesforceLabelFormatTests()
    {
        _client.When(c => c.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())).Do(call => _soql.Add(call.Arg<string>()));
        _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ => JsonSerializer.Deserialize<SalesforceQueryResult>("""
            {"totalSize":1,"done":true,"records":[{"Id":"001","Industry":"Energy","tl0":"Énergie","tl1":"Client direct","fm0":"$1,234,568","fm1":"12/13/2026, 6:51 PM","Owner":{"Name":"Ada"}}]}
            """)!);
    }

    private CrmContext CreateContext() => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(_client).Options);

    [Fact]
    public async Task Labels_and_formatted_values_are_projected_as_text()
    {
        await using var context = CreateContext();

        var row = await context.Accounts.Select(a => new
        {
            a.Industry,
            Label = EF.Functions.ToLabel(a.Industry),
            TypeLabel = EF.Functions.ToLabel(a.Type),
            Revenue = EF.Functions.Format(a.AnnualRevenue),
            Created = EF.Functions.Format(a.CreatedDate)
        }).SingleAsync();

        Assert.Equal(
            "SELECT Industry, toLabel(Industry) tl0, toLabel(Type) tl1, FORMAT(AnnualRevenue) fm0, FORMAT(CreatedDate) fm1 FROM Account LIMIT 2",
            _soql.Single());
        Assert.Equal(("Energy", "Énergie", "Client direct", "$1,234,568", "12/13/2026, 6:51 PM"), (row.Industry, row.Label, row.TypeLabel, row.Revenue, row.Created));
    }

    [Fact]
    public async Task Labels_filter_by_the_user_s_language()
    {
        await using var context = CreateContext();

        await context.Accounts.Where(a => EF.Functions.ToLabel(a.Industry) == "Énergie").Select(a => a.Id).ToListAsync();

        Assert.Equal("SELECT Id FROM Account WHERE (toLabel(Industry) = 'Énergie')", _soql.Single());
    }

    [Fact]
    public void A_parent_s_and_a_child_s_picklist_can_be_labeled()
    {
        using var context = CreateContext();

        Assert.Equal("SELECT toLabel(Owner.LanguageLocaleKey) tl0 FROM Account",
            context.Accounts.Select(a => EF.Functions.ToLabel(a.Owner!.LanguageLocaleKey)).ToQueryString());

        // Aliases are taken in child relationship subqueries too (verified against an org).
        Assert.Equal("SELECT (SELECT toLabel(LeadSource) tl0, FORMAT(CreatedDate) fm0 FROM Contacts) FROM Account",
            context.Accounts.Select(a => a.Contacts.Select(c => new { L = EF.Functions.ToLabel(c.LeadSource), C = EF.Functions.Format(c.CreatedDate) }).ToList()).ToQueryString());
    }

    [Fact]
    public void Where_Salesforce_doesn_t_take_them_they_fail_clearly()
    {
        using var context = CreateContext();

        Assert.Contains("can't sort by toLabel", Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.OrderBy(a => EF.Functions.ToLabel(a.Industry)).ToQueryString()).Message);
        Assert.Contains("(FORMAT) can only be selected", Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.Where(a => EF.Functions.Format(a.AnnualRevenue) == "$1").ToQueryString()).Message);
        Assert.Contains("(FORMAT) can only be selected", Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.Where(a => EF.Functions.Format(a.AnnualRevenue)!.StartsWith("$1")).ToQueryString()).Message);
        Assert.Contains("(FORMAT) can only be selected", Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.Where(a => string.IsNullOrEmpty(EF.Functions.Format(a.CreatedDate))).ToQueryString()).Message);
        Assert.Contains("can't group by toLabel(Industry)", Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.GroupBy(a => EF.Functions.ToLabel(a.Industry)).Select(g => new { g.Key, Count = g.Count() }).ToQueryString()).Message);
        Assert.Contains("needs a field", Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.Select(a => new { L = EF.Functions.ToLabel(a.Industry + "x") }).ToQueryString()).Message);
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Industry { get; set; }
        public string? Type { get; set; }
        public decimal? AnnualRevenue { get; set; }
        public DateTime CreatedDate { get; set; }
        public string? OwnerId { get; set; }
        public User? Owner { get; set; }
        public List<Contact> Contacts { get; set; } = [];
    }

    private class Contact
    {
        public string Id { get; set; } = null!;
        public string? LeadSource { get; set; }
        public DateTime CreatedDate { get; set; }
        public string? AccountId { get; set; }
        public Account? Account { get; set; }
    }

    private class User
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? LanguageLocaleKey { get; set; }
    }
}
