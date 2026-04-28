using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Salesforce.EntityFrameworkCore.Infrastructure.Internal;

namespace Salesforce.EntityFrameworkCore.Extensions;

public static class SalesforceServiceCollectionExtensions
{
    public static IServiceCollection AddEntityFrameworkSalesforce(this IServiceCollection serviceCollection)
    {
        new SalesforceOptionsExtension().ApplyServices(serviceCollection);
        
        return serviceCollection;
    }
}
