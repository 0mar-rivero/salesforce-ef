using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Sussman.Salesforce.Rest;
using Sussman.Salesforce.Soap;

namespace Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;

/// <summary>
/// The SOAP API client of a context's connection, found as its Bulk API client is (see <see cref="SalesforceBulkClientAccessor"/>):
/// the one given with <c>UseSoapClient</c>, the configured client if it implements <see cref="ISalesforceSoapClient"/>, the
/// one <c>UseSalesforce(config)</c> registers, the connection's (<c>UseConnection</c>), or the application's.
/// </summary>
public sealed class SalesforceSoapClientAccessor(ISalesforceClient client, IServiceProvider services, IDbContextOptions options)
{
    public ISalesforceSoapClient Client
    {
        get
        {
            var extension = options.FindExtension<Infrastructure.Internal.SalesforceOptionsExtension>();
            return extension?.SoapClient
                   ?? client as ISalesforceSoapClient
                   ?? (extension?.Client == null
                       ? extension?.FindConnectionKey(options) is { } key
                           ? options.FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider?.GetKeyedService<ISalesforceSoapClient>(key)
                           : services.GetService<ISalesforceSoapClient>()
                             ?? options.FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider?.GetService<ISalesforceSoapClient>()
                       : null)
                   ?? throw new NotSupportedException(extension?.Client != null
                       ? "This needs the SOAP API client of the connection passed to UseSalesforce(client): pass it with UseSoapClient(...)."
                       : extension?.FindConnectionKey(options) is { } connection
                       ? $"This needs the connection's ISalesforceSoapClient: register it with services.AddKeyedSalesforce(\"{connection}\", ...).AddSoapClient()."
                       : "This needs an ISalesforceSoapClient: register it with services.AddSalesforce().AddRestClient().AddSoapClient(), "
                         + "or configure the context with UseSalesforce(config => ...), which includes it.");
        }
    }
}
