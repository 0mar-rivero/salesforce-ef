using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

public class SalesforceComplexTypeTests
{
    private const string AcmeRecord = """
        {"Id":"001","Name":"Acme","BillingStreet":"1 Main St","BillingCity":"Paris","BillingPostalCode":"75001","BillingCountry":"France",
         "ShippingStreet":null,"ShippingCity":"Lyon","ShippingPostalCode":null,"ShippingCountry":"France"}
        """;

    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();
    private readonly List<string> _executedSoql = [];
    private readonly List<IReadOnlyList<SalesforceCompositeSubrequest>> _saves = [];

    public SalesforceComplexTypeTests()
    {
        _client.When(c => c.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call => _executedSoql.Add(call.Arg<string>()));
        _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => JsonSerializer.Deserialize<SalesforceQueryResult>($$"""{"totalSize":1,"done":true,"records":[{{AcmeRecord}}]}""")!);

        _client.ExecuteCompositeAsync(Arg.Any<IReadOnlyList<SalesforceCompositeSubrequest>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var subrequests = call.Arg<IReadOnlyList<SalesforceCompositeSubrequest>>();
                _saves.Add(subrequests);
                return subrequests
                    .Select(r => new SalesforceCompositeSubresponse(r.ReferenceId, r.Method == "POST" ? 201 : 204,
                        JsonDocument.Parse(r.Method == "POST" ? """{"id":"001NEW","success":true}""" : "null").RootElement.Clone()))
                    .ToList();
            });
    }

    private CrmContext CreateContext() => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(_client).Options);

    [Fact]
    public async Task Complex_properties_are_read_from_their_component_fields()
    {
        await using var context = CreateContext();

        var account = await context.Accounts.SingleAsync();

        Assert.Equal(
            "SELECT Id, Name, BillingCity, BillingCountry, BillingPostalCode, BillingStreet, "
            + "ShippingCity, ShippingCountry, ShippingPostalCode, ShippingStreet FROM Account LIMIT 2",
            _executedSoql.Single());
        Assert.Equal(new Address { Street = "1 Main St", City = "Paris", PostalCode = "75001", Country = "France" }, account.BillingAddress);
        Assert.Equal("Lyon", account.ShippingAddress.City);
        Assert.Null(account.ShippingAddress.Street);
    }

    [Fact]
    public void Complex_members_can_be_filtered_ordered_and_projected()
    {
        using var context = CreateContext();

        Assert.Equal(
            "SELECT Name, ShippingCity FROM Account WHERE (BillingCity = 'Paris') ORDER BY BillingPostalCode ASC",
            context.Accounts
                .Where(a => a.BillingAddress.City == "Paris")
                .OrderBy(a => a.BillingAddress.PostalCode)
                .Select(a => new { a.Name, a.ShippingAddress.City })
                .ToQueryString());
    }

    [Fact]
    public async Task Inserts_send_complex_members_as_fields()
    {
        await using var context = CreateContext();
        context.Accounts.Add(new Account
        {
            Name = "New",
            BillingAddress = new Address { City = "Madrid", Country = "Spain" },
            ShippingAddress = new Address()
        });

        await context.SaveChangesAsync();

        Assert.Equal(
            new Dictionary<string, object?> { ["Name"] = "New", ["BillingCity"] = "Madrid", ["BillingCountry"] = "Spain" },
            _saves.Single().Single().Body);
    }

    [Fact]
    public async Task Changing_a_complex_member_updates_only_that_field()
    {
        await using var context = CreateContext();
        var account = await context.Accounts.SingleAsync();

        account.BillingAddress.City = "Marseille";
        await context.SaveChangesAsync();

        var request = _saves.Single().Single();
        Assert.Equal(("PATCH", "sobjects/Account/001"), (request.Method, request.Url));
        Assert.Equal(new Dictionary<string, object?> { ["BillingCity"] = "Marseille" }, request.Body);
    }

    [Fact]
    public void Translation_errors_do_not_blame_complex_properties()
    {
        using var context = CreateContext();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.Where(a => a.BillingAddress.City!.Normalize() == "x").ToList());

        Assert.DoesNotContain("'BillingAddress'", exception.Message);
    }

    [Fact]
    public void Optional_complex_properties_are_rejected()
    {
        using var context = new OptionalContext(new DbContextOptionsBuilder<OptionalContext>().UseSalesforce(_client).Options);

        var exception = Assert.Throws<InvalidOperationException>(() => context.Model);
        Assert.Contains("optional", exception.Message);
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Account>(b =>
            {
                b.ComplexProperty(a => a.BillingAddress).HasSalesforceFieldPrefix("Billing");
                b.ComplexProperty(a => a.ShippingAddress).HasSalesforceFieldPrefix("Shipping");
            });
    }

    private class OptionalContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<OptionalAccount> Accounts => Set<OptionalAccount>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<OptionalAccount>().ComplexProperty(a => a.BillingAddress);
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public Address BillingAddress { get; set; } = new();
        public Address ShippingAddress { get; set; } = new();
    }

    private class OptionalAccount
    {
        public string Id { get; set; } = null!;
        public Address? BillingAddress { get; set; }
    }

    private record Address
    {
        public string? Street { get; set; }
        public string? City { get; set; }
        public string? PostalCode { get; set; }
        public string? Country { get; set; }
    }
}
