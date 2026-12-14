using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Sussman.EntityFrameworkCore.Salesforce.Infrastructure.Internal;
using Sussman.Salesforce;

namespace Microsoft.Extensions.DependencyInjection;

public static class SalesforceServiceCollectionExtensions
{
    public static IServiceCollection AddEntityFrameworkSalesforce(this IServiceCollection serviceCollection)
    {
        new SalesforceOptionsExtension().ApplyServices(serviceCollection);
        
        return serviceCollection;
    }
}
