using Microsoft.EntityFrameworkCore.TestUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore.TestModels.Northwind;
using Salesforce.Bulk;
using Salesforce.Rest;
using Salesforce.EntityFrameworkCore.Query.Internal;
using Salesforce.EntityFrameworkCore.Extensions;
using NSubstitute;
using System.Text.Json;

namespace Salesforce.EntityFrameworkCore.TestUtilities;

public class SalesforceTestStoreFactory : ITestStoreFactory
{
    public static SalesforceTestStoreFactory Instance { get; } = new();

    protected SalesforceTestStoreFactory()
    {
    }

    public IServiceCollection AddProviderServices(IServiceCollection serviceCollection)
    {
        serviceCollection.AddEntityFrameworkSalesforce();
        
        // Mock client for specification tests
        var mockClient = Substitute.For<ISalesforceClient>();
        mockClient.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new SalesforceQueryResult(0, true, null, new List<JsonElement>()));
        mockClient.GetNextRecordsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new SalesforceQueryResult(0, true, null, new List<JsonElement>()));

        serviceCollection.AddScoped(_ => mockClient);

        // Answer queries from the Northwind data that the specification tests compare results against.
        serviceCollection.AddSingleton<ISalesforceQueryExecutor>(new InMemorySoqlExecutor(new NorthwindData()));
        
        return serviceCollection;
    }

    public TestStore Create(string storeName)
        => SalesforceTestStore.Create(storeName);

    public TestStore GetOrCreate(string storeName)
        => SalesforceTestStore.GetOrCreate(storeName);

    public ListLoggerFactory CreateListLoggerFactory(Func<string, bool> shouldLogCategory)
        => new ListLoggerFactory(shouldLogCategory);
}
