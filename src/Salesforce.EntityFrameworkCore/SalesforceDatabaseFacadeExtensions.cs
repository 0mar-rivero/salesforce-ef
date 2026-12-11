using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Salesforce.Rest;

namespace Salesforce.EntityFrameworkCore;

/// <summary>The Salesforce connection behind a context.</summary>
public static partial class SalesforceDatabaseFacadeExtensions
{
    /// <summary>
    /// The REST client the context uses (same org, same user), for what LINQ doesn't cover: Apex REST
    /// (<c>CallApexAsync</c>), Flows and other invocable actions (<c>InvokeFlowAsync</c>), limits, describes.
    /// </summary>
    public static ISalesforceClient GetSalesforceClient(this DatabaseFacade database)
    {
        ArgumentNullException.ThrowIfNull(database);
        return ((IInfrastructure<IServiceProvider>)database).Instance.GetService<ISalesforceClient>()
               ?? throw new InvalidOperationException(
                   "This context doesn't use the Salesforce provider: configure it with UseSalesforce(...) to get its Salesforce client.");
    }
}
