using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Sussman.Salesforce.Configuration;
using Sussman.EntityFrameworkCore.Salesforce.Infrastructure.Internal;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>AddSalesforceDbContext: the context over the Aspire connection.</summary>
public class SalesforceAspireTests
{
    [Fact]
    public void The_context_uses_the_Aspire_connection_with_its_options()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:salesforce"] = "DomainUrl=https://acme.my.salesforce.com;ClientId=key;ClientSecret=secret"
        });

        builder.AddSalesforceDbContext<CrmContext>("salesforce", configureSalesforce: s => s.UseBulkApi(5000), configureDbContextOptions: TestContextOptions.IgnoreManyServiceProviders);
        using var host = builder.Build();
        using var scope = host.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<CrmContext>();

        Assert.Equal("https://acme.my.salesforce.com", scope.ServiceProvider.GetRequiredService<IOptions<SalesforceConfig>>().Value.DomainUrl);
        Assert.Equal(5000, ((IInfrastructure<IServiceProvider>)context).Instance.GetRequiredService<IDbContextOptions>().FindExtension<SalesforceOptionsExtension>()!.BulkApiThreshold);
        Assert.Equal("SELECT Id, Name FROM Account", context.Accounts.ToQueryString());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<Sussman.Salesforce.Bulk.ISalesforceBulkClient>());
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
