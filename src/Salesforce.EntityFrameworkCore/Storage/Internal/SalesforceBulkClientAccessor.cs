using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Salesforce.Bulk;
using Salesforce.Rest;

namespace Salesforce.EntityFrameworkCore.Storage.Internal;

/// <summary>
/// The Bulk API client of a context: the configured client if it implements <see cref="ISalesforceBulkClient"/>, the one
/// <c>UseSalesforce(config)</c> registers, or the application's (<c>AddSalesforce().AddBulkClient()</c>).
/// </summary>
public sealed class SalesforceBulkClientAccessor(ISalesforceClient client, IServiceProvider services, IDbContextOptions options)
{
    public ISalesforceBulkClient Client
        => client as ISalesforceBulkClient
           ?? services.GetService<ISalesforceBulkClient>()
           ?? options.FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider?.GetService<ISalesforceBulkClient>()
           ?? throw new NotSupportedException(
               "The Bulk API needs an ISalesforceBulkClient: register it with services.AddSalesforce().AddRestClient().AddBulkClient(), "
               + "or configure the context with UseSalesforce(config => ...), which includes it.");
}
