using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;

/// <summary>
/// The Bulk API client of a context's connection: the one given with <c>UseBulkClient</c>, the configured client if it
/// implements <see cref="ISalesforceBulkClient"/>, and otherwise (without an explicit client) the one
/// <c>UseSalesforce(config)</c> registers or the application's (<c>AddSalesforce().AddBulkClient()</c>). An explicit client's
/// connection never falls back to an application-wide bulk client, which may be another org's.
/// </summary>
public sealed class SalesforceBulkClientAccessor(ISalesforceClient client, IServiceProvider services, IDbContextOptions options)
{
    public ISalesforceBulkClient Client
    {
        get
        {
            var extension = options.FindExtension<Infrastructure.Internal.SalesforceOptionsExtension>();
            return extension?.BulkClient
                   ?? client as ISalesforceBulkClient
                   ?? (extension?.Client == null
                       ? extension?.FindConnectionKey(options) is { } key
                           ? options.FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider?.GetKeyedService<ISalesforceBulkClient>(key)
                           : services.GetService<ISalesforceBulkClient>()
                             ?? options.FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider?.GetService<ISalesforceBulkClient>()
                       : null)
                   ?? throw new NotSupportedException(client is ISalesforceClientWithoutBulkApi { BulkApiUnavailable: var unavailable }
                       ? unavailable
                       : extension?.Client != null
                       ? "The Bulk API needs the Bulk API client of the connection passed to UseSalesforce(client): pass it with UseBulkClient(...)."
                       : extension?.FindConnectionKey(options) is { } connection
                       ? $"The Bulk API needs the connection's ISalesforceBulkClient: register it with services.AddKeyedSalesforce(\"{connection}\", ...).AddBulkClient()."
                       : "The Bulk API needs an ISalesforceBulkClient: register it with services.AddSalesforce().AddRestClient().AddBulkClient(), "
                         + "or configure the context with UseSalesforce(config => ...), which includes it.");
        }
    }
}
