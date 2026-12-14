using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sussman.EntityFrameworkCore.Salesforce.Query.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Testing;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>UseConnection(sp =&gt; key): each context over its scope's connection, e.g. the tenant's (here in-memory orgs).</summary>
public class SalesforceTenantConnectionTests
{
    private readonly InMemorySalesforceOrg _acme = new();
    private readonly InMemorySalesforceOrg _globex = new();

    private ServiceProvider BuildServices(Func<IServiceProvider, object>? selectKey = null)
    {
        var services = new ServiceCollection();
        services.AddKeyedSingleton("acme", _acme.Client);
        services.AddKeyedSingleton("globex", _globex.Client);
        services.AddScoped<Tenant>();
        services.AddDbContext<CrmContext>(o => o
            .UseSalesforce(s => s.UseConnection(selectKey ?? (sp => sp.GetRequiredService<Tenant>().Id!)))
            .ReplaceService<ISalesforceQueryExecutor, InMemoryQueryExecutor>());
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private sealed class Tenant
    {
        public string? Id { get; set; }
    }

    [Fact]
    public async Task Each_scope_s_context_uses_its_tenant_s_org()
    {
        _acme.Add("Account", new Dictionary<string, object?> { ["Name"] = "Acme's" });
        _globex.Add("Account", new Dictionary<string, object?> { ["Name"] = "Globex's" });
        await using var services = BuildServices();

        foreach (var (tenant, expected) in new[] { ("acme", "Acme's"), ("globex", "Globex's") })
        {
            await using var scope = services.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<Tenant>().Id = tenant;
            var context = scope.ServiceProvider.GetRequiredService<CrmContext>();

            Assert.Equal([expected], await context.Accounts.Select(a => a.Name).ToListAsync());
            context.Accounts.Add(new Account { Name = $"New for {tenant}" });
            await context.SaveChangesAsync();
            Assert.Same(scope.ServiceProvider.GetRequiredKeyedService<ISalesforceClient>(tenant), context.Database.GetSalesforceClient());
        }

        Assert.Equal(["Acme's", "New for acme"], _acme.Records("Account").Select(r => (string)r["Name"]!).Order());
        Assert.Equal(["Globex's", "New for globex"], _globex.Records("Account").Select(r => (string)r["Name"]!).Order());
    }

    [Fact]
    public async Task A_missing_tenant_fails_clearly()
    {
        await using var services = BuildServices(_ => null!);
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CrmContext>();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Accounts.ToListAsync());
        Assert.Contains("selector returned null", exception.Message);

        // A tenant without a connection.
        await using var other = BuildServices(_ => "initech");
        await using var otherScope = other.CreateAsyncScope();
        var unknown = await Assert.ThrowsAsync<InvalidOperationException>(() => otherScope.ServiceProvider.GetRequiredService<CrmContext>().Accounts.ToListAsync());
        Assert.Contains("'initech'", unknown.Message);
    }

    [Fact]
    public async Task A_context_without_application_services_can_t_pick_one()
    {
        await using var context = new CrmContext(new DbContextOptionsBuilder<CrmContext>()
            .UseSalesforce(s => s.UseConnection(_ => "acme")).Options);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Accounts.ToListAsync());
        Assert.Contains("register the context with AddDbContext", exception.Message);
    }

    [Fact]
    public async Task Connections_created_on_first_use_are_picked_by_key()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped<Tenant>();
        services.AddSalesforceConnections((_, tenant) => new Sussman.Salesforce.Configuration.SalesforceConfig
            {
                DomainUrl = $"https://{tenant}.my.salesforce.com",
                Authentication = new Sussman.Salesforce.Configuration.SalesforceAuthenticationConfig { ClientId = "id", ClientSecret = "secret" }
            })
            .AddRestClient()
            .AddBulkClient();
        services.AddDbContext<CrmContext>(o => o.UseSalesforce(s => s.UseConnection(sp => sp.GetRequiredService<Tenant>().Id!).UseBulkApi()));
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        await using var scope = provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<Tenant>().Id = "acme";
        var context = scope.ServiceProvider.GetRequiredService<CrmContext>();

        Assert.Same(scope.ServiceProvider.GetRequiredKeyedService<ISalesforceClient>("acme"), context.Database.GetSalesforceClient());
        Assert.NotSame(scope.ServiceProvider.GetRequiredKeyedService<ISalesforceClient>("globex"), context.Database.GetSalesforceClient());
        Assert.Equal("https://acme.my.salesforce.com", provider.GetRequiredKeyedService<Sussman.Salesforce.Configuration.SalesforceConfig>("acme").DomainUrl);
    }

    [Fact]
    public async Task The_key_is_picked_once_per_scope()
    {
        var picks = 0;
        await using var services = BuildServices(sp =>
        {
            picks++;
            return sp.GetRequiredService<Tenant>().Id!;
        });
        await using var scope = services.CreateAsyncScope();
        var tenant = scope.ServiceProvider.GetRequiredService<Tenant>();
        tenant.Id = "acme";
        var context = scope.ServiceProvider.GetRequiredService<CrmContext>();

        await context.Accounts.ToListAsync();
        tenant.Id = "globex";   // changed mid-scope: the context keeps its connection
        context.Accounts.Add(new Account { Name = "Still Acme's" });
        await context.SaveChangesAsync();

        Assert.Equal(1, picks);
        Assert.Single(_acme.Records("Account"));
        Assert.Empty(_globex.Records("Account"));
    }

    [Fact]
    public async Task Options_built_from_the_root_services_are_refused()
    {
        var services = new ServiceCollection();
        services.AddKeyedSingleton("acme", _acme.Client);
        services.AddDbContextFactory<CrmContext>(o => o
            .UseSalesforce(s => s.UseConnection(_ => "acme"))
            .ReplaceService<ISalesforceQueryExecutor, InMemoryQueryExecutor>());
        await using var provider = services.BuildServiceProvider();

        await using var context = await provider.GetRequiredService<IDbContextFactory<CrmContext>>().CreateDbContextAsync();
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Accounts.ToListAsync());
        Assert.Contains("built from the root services", exception.Message);
    }

    private class CrmContext(DbContextOptions<CrmContext> options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
    }
}
