using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sussman.Salesforce.Configuration;
using Sussman.EntityFrameworkCore.Salesforce.Testing;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>GetPicklistAsync: a property's picklist values, for its entity type's record type (here against an in-memory org).</summary>
public class SalesforcePicklistTests
{
    private readonly InMemorySalesforceOrg _org = new();
    private readonly string _partnerType;

    public SalesforcePicklistTests()
    {
        _partnerType = _org.AddRecordType("Account", "Partner");
        _org.SetPicklist("Account", new SalesforcePicklistField("Industry",
            [new("Agriculture", "Agriculture", []), new("Banking", "Banking", []), new("Retail", "Retail", [])], null, new Dictionary<string, int>()));
        _org.SetPicklist("Account", new SalesforcePicklistField("Industry",
            [new("Retail", "Retail (partners)", [])], "Retail", new Dictionary<string, int>()), _partnerType);
        _org.SetPicklist("Account", new SalesforcePicklistField("Rating",
            [new("Hot", "Hot", [])], null, new Dictionary<string, int>()));
    }

    private CrmContext CreateContext() => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforceInMemory(_org).Options);

    [Fact]
    public async Task A_property_s_values_are_those_of_its_record_type()
    {
        await using var context = CreateContext();

        var all = await context.Accounts.GetPicklistAsync(a => a.Industry);
        var partners = await context.Partners.GetPicklistAsync(p => p.Industry);
        var explicitType = await context.Accounts.GetPicklistAsync(a => a.Industry, _partnerType);

        Assert.Equal(["Agriculture", "Banking", "Retail"], all.Values.Select(v => v.Value));
        Assert.Equal(("Retail (partners)", "Retail"), (partners.LabelOf("Retail"), partners.DefaultValue));
        Assert.Equal(partners, explicitType);

        // Either length of the record type's Id; a record type the org doesn't have fails, as in Salesforce.
        Assert.Equal(partners, await context.Accounts.GetPicklistAsync(a => a.Industry, _partnerType[..15]));
        await Assert.ThrowsAsync<Sussman.Salesforce.SalesforceApiException>(() => context.Accounts.GetPicklistAsync(a => a.Industry, "012000000000999AAA"));
        await Assert.ThrowsAsync<ArgumentException>(() => context.Accounts.GetPicklistAsync(a => a.Industry, " "));
    }

    [Fact]
    public async Task All_picklists_of_an_object_are_read_at_once()
    {
        await using var context = CreateContext();

        var picklists = await context.Partners.GetPicklistsAsync();

        Assert.Equal(["Industry", "Rating"], picklists.Keys.Order());
        Assert.Equal("Retail (partners)", picklists["Industry"].Values.Single().Label);
    }

    [Fact]
    public async Task Plain_values_set_a_picklist_of_the_master_record_type()
    {
        await using var context = CreateContext();

        _org.SetPicklist("Account", "Industry", "Energy", "Banking");

        var industry = await context.Accounts.GetPicklistAsync(a => a.Industry);
        Assert.Equal([("Energy", "Energy"), ("Banking", "Banking")], industry.Values.Select(v => (v.Value, v.Label)));
        Assert.Null(industry.DefaultValue);
        Assert.False(industry.IsDependent);
        // The record type's own values stay; those it doesn't have are the master's.
        Assert.Equal(["Retail"], (await context.Partners.GetPicklistAsync(p => p.Industry)).Values.Select(v => v.Value));

        _org.SetPicklist("Account", "Rating", ["Warm", "Cold"]);
        Assert.Equal(["Warm", "Cold"], (await context.Partners.GetPicklistsAsync())["Rating"].Values.Select(v => v.Value));

        _org.SetPicklist("Account", "Rating");
        Assert.Empty((await context.Partners.GetPicklistsAsync())["Rating"].Values);
    }

    /// <summary>That these compile is most of the test: the overloads aren't ambiguous.</summary>
    [Fact]
    public async Task The_overloads_of_SetPicklist_are_told_apart()
    {
        _org.SetPicklist("Account", new("Industry", [new("Energy", "Energy", [])], null, new Dictionary<string, int>()));
        _org.SetPicklist("Account", new("Industry", [new("Mining", "Mining", [])], null, new Dictionary<string, int>()), _partnerType);
        _org.SetPicklist("Account", new("Rating", [new("Hot", "Hot", [])], null, new Dictionary<string, int>()), null);

        await using var context = CreateContext();
        Assert.Equal("Energy", (await context.Accounts.GetPicklistAsync(a => a.Industry)).Values.Single().Value);
        Assert.Equal("Mining", (await context.Partners.GetPicklistAsync(p => p.Industry)).Values.Single().Value);

        Assert.Equal("picklist", Assert.Throws<ArgumentNullException>(() => _org.SetPicklist("Account", null!)).ParamName);
        Assert.Equal("picklist", Assert.Throws<ArgumentNullException>(() => _org.SetPicklist("Account", null!, _partnerType)).ParamName);
        Assert.Equal("values", Assert.Throws<ArgumentNullException>(() => _org.SetPicklist("Account", "Industry", null!)).ParamName);
        Assert.Equal("values", Assert.Throws<ArgumentException>(() => _org.SetPicklist("Account", "Industry", "Energy", null!)).ParamName);
        Assert.Throws<ArgumentException>(() => _org.SetPicklist("Account", " ", "Energy"));
        Assert.Throws<ArgumentException>(() => _org.SetPicklist(" ", "Industry", "Energy"));
    }

    [Fact]
    public async Task Fields_that_aren_t_picklists_fail_clearly()
    {
        await using var context = CreateContext();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Accounts.GetPicklistAsync(a => a.Name));
        Assert.Contains("'Account.Name'", exception.Message);
        Assert.Contains("isn't a picklist field", exception.Message);
        await Assert.ThrowsAsync<ArgumentException>(() => context.Accounts.GetPicklistAsync(a => a.Name!.Length));
    }

    [Fact]
    public async Task The_in_memory_org_reads_its_picklists_with_the_cache_on()
    {
        await using var context = new CrmContext(new DbContextOptionsBuilder<CrmContext>()
            .UseSalesforceInMemory(_org, s => s.CachePicklists(TimeSpan.FromMinutes(10))).Options);

        Assert.Equal("Retail (partners)", (await context.Partners.GetPicklistAsync(p => p.Industry)).Values.Single().Label);

        // The in-memory org doesn't cache: a change shows at once.
        _org.SetPicklist("Account", "Industry", "Energy");
        Assert.Equal(["Energy"], (await context.Accounts.GetPicklistAsync(a => a.Industry)).Values.Select(v => v.Value));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DbContextOptionsBuilder<CrmContext>().UseSalesforceInMemory(_org, s => s.CachePicklists(TimeSpan.Zero)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Contexts_that_cache_picklists_share_the_connection_s_values(bool cache)
    {
        var requests = new List<string>();
        var services = new ServiceCollection();
        foreach (var tenant in new[] { "acme", "globex" })
        {
            services.AddKeyedSalesforce(tenant, c =>
                {
                    c.DomainUrl = $"https://{tenant}.my.salesforce.com";
                    c.Authentication = new SalesforceAuthenticationConfig { ClientId = "id", ClientSecret = "secret" };
                })
                .AddRestClient()
                .Services.ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => new StubHandler(request =>
                {
                    var path = request.RequestUri!.AbsolutePath;
                    if (path == "/services/oauth2/token")
                    {
                        return Json($$"""{"access_token":"t","instance_url":"https://{{request.RequestUri.Host}}","id":"i","token_type":"Bearer","issued_at":"0","signature":"s"}""");
                    }

                    lock (requests)
                    {
                        requests.Add($"{request.RequestUri.Host} {path}");
                    }

                    return path.EndsWith("/query")
                        ? Json("""{"totalSize":1,"done":true,"records":[{"attributes":{"type":"RecordType"},"Id":"012P","DeveloperName":"Partner"}]}""")
                        : Json($$$$"""{"picklistFieldValues":{"Industry":{"controllerValues":{},"defaultValue":null,"values":[{"label":"{{{{request.RequestUri.Host}}}}","validFor":[],"value":"Retail"}]}}}""");
                })));
        }

        services.AddScoped<Tenant>();
        services.AddDbContext<CrmContext>(o => o.UseSalesforce(s =>
        {
            s.UseConnection(sp => sp.GetRequiredService<Tenant>().Id!);
            if (cache)
            {
                s.CachePicklists(TimeSpan.FromMinutes(10));
            }
        }));
        await using var provider = services.BuildServiceProvider();

        // A context per request, as a web app's forms would.
        foreach (var _ in Enumerable.Range(0, 2))
        {
            foreach (var tenant in new[] { "acme", "globex" })
            {
                await using var scope = provider.CreateAsyncScope();
                scope.ServiceProvider.GetRequiredService<Tenant>().Id = tenant;
                var context = scope.ServiceProvider.GetRequiredService<CrmContext>();

                Assert.Equal($"{tenant}.my.salesforce.com", (await context.Accounts.GetPicklistAsync(a => a.Industry)).LabelOf("Retail"));
                Assert.Equal($"{tenant}.my.salesforce.com", (await context.Partners.GetPicklistsAsync())["Industry"].LabelOf("Retail"));
            }
        }

        // Per org and record type (the master's, the partners'); the record type's Id is looked up once per context.
        var picklistReads = requests.Where(r => r.Contains("/picklist-values/")).ToList();
        Assert.Equal(cache ? 4 : 8, picklistReads.Count);
        Assert.Equal(cache ? 1 : 2, picklistReads.Count(r => r == "globex.my.salesforce.com /services/data/v67.0/ui-api/object-info/Account/picklist-values/012P"));
        Assert.Equal(cache ? 1 : 2, picklistReads.Count(r => r == "acme.my.salesforce.com /services/data/v67.0/ui-api/object-info/Account/picklist-values/012000000000000AAA"));
    }

    private sealed class Tenant
    {
        public string? Id { get; set; }
    }

    private static HttpResponseMessage Json(string json)
        => new(System.Net.HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
        public DbSet<PartnerAccount> Partners => Set<PartnerAccount>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Account>().Property(a => a.Industry).HasSalesforceFieldName("Industry");
            modelBuilder.Entity<PartnerAccount>().HasSalesforceRecordType("Partner");
        }
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? Industry { get; set; }
    }

    private class PartnerAccount : Account;
}
