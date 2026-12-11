using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Design.Internal;
using Microsoft.Extensions.DependencyInjection;
using Salesforce.EntityFrameworkCore.Extensions;

[assembly: DesignTimeProviderServices("Salesforce.EntityFrameworkCore.Design.Internal.SalesforceDesignTimeServices")]

namespace Salesforce.EntityFrameworkCore.Design.Internal;

/// <summary>
/// Design-time services of the provider, used by the EF Core tools, e.g. to generate a compiled model
/// (<c>dotnet ef dbcontext optimize</c>).
/// </summary>
public class SalesforceDesignTimeServices : IDesignTimeServices
{
    public virtual void ConfigureDesignTimeServices(IServiceCollection serviceCollection)
    {
        // The provider's services (type mappings, conventions), which code generation uses.
        serviceCollection.AddEntityFrameworkSalesforce();

#pragma warning disable EF1001 // Internal EF Core API: the generator of compiled models' annotations, as providers register it.
        new EntityFrameworkDesignServicesBuilder(serviceCollection)
            .TryAdd<ICSharpRuntimeAnnotationCodeGenerator, CSharpRuntimeAnnotationCodeGenerator>()
            .TryAddCoreServices();
#pragma warning restore EF1001
    }
}
