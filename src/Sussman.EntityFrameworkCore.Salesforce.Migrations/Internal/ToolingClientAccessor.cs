#pragma warning disable EF1001 // The provider's own internals (its options), not EF Core's.
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Sussman.EntityFrameworkCore.Salesforce.Infrastructure.Internal;
using Sussman.Salesforce.Tooling;

namespace Sussman.EntityFrameworkCore.Salesforce.Migrations.Internal;

/// <summary>The tooling client of the context's connection.</summary>
public sealed class ToolingClientAccessor(IDbContextOptions options)
{
    public ISalesforceToolingClient Client
    {
        get
        {
            if (options.FindExtension<SalesforceMigrationsOptionsExtension>()?.Options.ToolingClient is { } client)
            {
                return client;
            }

            var provider = options.FindExtension<SalesforceOptionsExtension>();
            var application = options.FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider;
            var found = provider?.FindConnectionKey(options) is { } key
                ? application?.GetKeyedService<ISalesforceToolingClient>(key)
                : application?.GetService<ISalesforceToolingClient>();
            return found ?? throw new InvalidOperationException(
                "Migrations deploy through the Metadata API and need the connection's tooling client: register it with "
                + "services.AddSalesforce(...).AddRestClient().AddToolingClient(), or pass it with UseSalesforceMigrations(m => m.ToolingClient = ...).");
        }
    }
}
