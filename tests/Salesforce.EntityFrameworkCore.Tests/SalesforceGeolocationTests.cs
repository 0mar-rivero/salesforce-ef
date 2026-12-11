using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Salesforce.Rest;

namespace Salesforce.EntityFrameworkCore.Tests;

/// <summary>Geolocation fields as <see cref="SalesforceGeolocation"/> complex properties, and EF.Functions.Distance.</summary>
public class SalesforceGeolocationTests
{
    private const string StoreRecord = """
        {"Id":"a01","Name":"Paris","Location__Latitude__s":48.8566,"Location__Longitude__s":2.3522,
         "ns__Depot__Latitude__s":null,"ns__Depot__Longitude__s":null,"d0":343.5}
        """;

    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();
    private readonly List<string> _executedSoql = [];
    private readonly List<IReadOnlyList<SalesforceCompositeSubrequest>> _saves = [];

    public SalesforceGeolocationTests()
    {
        _client.When(c => c.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call => _executedSoql.Add(call.Arg<string>()));
        _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => JsonSerializer.Deserialize<SalesforceQueryResult>($$"""{"totalSize":1,"done":true,"records":[{{StoreRecord}}]}""")!);
        _client.ExecuteCompositeAsync(Arg.Any<IReadOnlyList<SalesforceCompositeSubrequest>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var subrequests = call.Arg<IReadOnlyList<SalesforceCompositeSubrequest>>();
                _saves.Add(subrequests);
                return subrequests
                    .Select(r => new SalesforceCompositeSubresponse(r.ReferenceId, 201, JsonDocument.Parse("""{"id":"a0NEW","success":true}""").RootElement.Clone()))
                    .ToList();
            });
    }

    private StoreContext CreateContext() => new(new DbContextOptionsBuilder<StoreContext>().UseSalesforce(_client).Options);

    [Fact]
    public async Task Geolocations_map_to_their_component_fields_by_convention_or_by_name()
    {
        await using var context = CreateContext();

        var store = await context.Stores.SingleAsync();

        Assert.Equal(
            "SELECT Id, Name, ns__Depot__Latitude__s, ns__Depot__Longitude__s, Location__Latitude__s, Location__Longitude__s FROM Store__c LIMIT 2",
            _executedSoql.Single());
        Assert.Equal(48.8566, store.Location.Latitude);
        Assert.Equal(2.3522, store.Location.Longitude);
        Assert.Null(store.Depot.Latitude);
        Assert.Equal("Location__c", context.Model.FindEntityType(typeof(Store))!.FindComplexProperty(nameof(Store.Location))!.GetSalesforceCompoundFieldName());
    }

    [Fact]
    public async Task Distances_filter_order_and_project_with_the_query_s_variables()
    {
        await using var context = CreateContext();
        var (latitude, longitude, km) = (51.5072, -0.1276, 400.0);

        var nearby = await context.Stores
            .Where(s => EF.Functions.Distance(s.Location, latitude, longitude, SalesforceDistanceUnit.Kilometers) < km)
            .OrderBy(s => EF.Functions.Distance(s.Location, latitude, longitude, SalesforceDistanceUnit.Kilometers))
            .Select(s => new { s.Name, Miles = EF.Functions.Distance(s.Location, latitude, longitude, SalesforceDistanceUnit.Miles) })
            .ToListAsync();

        Assert.Equal(
            "SELECT Name, DISTANCE(Location__c, GEOLOCATION(51.5072, -0.1276), 'mi') d0 FROM Store__c "
            + "WHERE (DISTANCE(Location__c, GEOLOCATION(51.5072, -0.1276), 'km') < 400) "
            + "ORDER BY DISTANCE(Location__c, GEOLOCATION(51.5072, -0.1276), 'km') ASC",
            _executedSoql.Single());
        Assert.Equal(343.5, nearby.Single().Miles);
    }

    [Fact]
    public async Task Addresses_are_locations_too()
    {
        await using var context = CreateContext();

        await context.Accounts.Where(a => EF.Functions.Distance(a.BillingAddress, 48.85, 2.35, SalesforceDistanceUnit.Miles) > 10).ToListAsync();

        Assert.Contains("WHERE (DISTANCE(BillingAddress, GEOLOCATION(48.85, 2.35), 'mi') > 10)", _executedSoql.Single());
    }

    [Fact]
    public void Comparisons_SOQL_doesn_t_allow_and_plain_members_fail_clearly()
    {
        using var context = CreateContext();

        var orEqual = Assert.Throws<InvalidOperationException>(() =>
            context.Stores.Where(s => EF.Functions.Distance(s.Location, 1.0, 2.0, SalesforceDistanceUnit.Kilometers) <= 5).ToList());
        Assert.Contains("only with < or >", orEqual.ToString());

        var notLocation = Assert.Throws<InvalidOperationException>(() =>
            context.Stores.Where(s => EF.Functions.Distance(s.Name, 1.0, 2.0, SalesforceDistanceUnit.Kilometers) < 5).ToList());
        Assert.Contains("needs a geolocation", notLocation.ToString());
        Assert.Empty(_executedSoql);
    }

    [Fact]
    public async Task Geolocations_are_saved_as_their_components()
    {
        await using var context = CreateContext();
        context.Stores.Add(new Store { Name = "Lyon", Location = new SalesforceGeolocation(45.764, 4.8357) });

        await context.SaveChangesAsync();

        var body = JsonSerializer.Serialize(_saves.Single().Single().Body);
        Assert.Contains("\"Location__Latitude__s\":45.764", body);
        Assert.Contains("\"Location__Longitude__s\":4.8357", body);
    }

    private class StoreContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Store> Stores => Set<Store>();

        public DbSet<Account> Accounts => Set<Account>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Store>(b =>
            {
                b.ToSalesforceObject("Store__c");
                b.ComplexProperty(s => s.Depot).HasSalesforceGeolocation("ns__Depot__c");
            });
            modelBuilder.Entity<Account>().ComplexProperty(a => a.BillingAddress).HasSalesforceFieldPrefix("Billing");
        }
    }

    private class Store
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public SalesforceGeolocation Location { get; set; } = new();
        public SalesforceGeolocation Depot { get; set; } = new();
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public BillingAddress BillingAddress { get; set; } = new();
    }

    private class BillingAddress
    {
        public string? City { get; set; }
        public double? Latitude { get; set; }
        public double? Longitude { get; set; }
    }
}
