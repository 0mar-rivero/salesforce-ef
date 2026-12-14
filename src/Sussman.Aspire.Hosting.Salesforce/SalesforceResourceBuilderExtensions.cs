using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Sussman.Aspire.Hosting.Salesforce;

namespace Aspire.Hosting;

/// <summary>Adds a Salesforce org to an Aspire AppHost.</summary>
public static class SalesforceResourceBuilderExtensions
{
    /// <summary>
    /// Adds the Salesforce org <paramref name="name"/>, for projects to reference
    /// (<c>.WithReference(salesforce)</c>) and read with <c>AddSalesforceClient(name)</c> or <c>AddSalesforceDbContext(name)</c>.
    /// The domain, the connected app's key and its secret are parameters: <c>{name}-domain-url</c>, <c>{name}-client-id</c>
    /// and the secret <c>{name}-client-secret</c> (in <c>Parameters</c> configuration or user secrets; the dashboard asks
    /// for missing ones), unless given.
    /// </summary>
    public static IResourceBuilder<SalesforceResource> AddSalesforce(
        this IDistributedApplicationBuilder builder,
        [ResourceName] string name,
        IResourceBuilder<ParameterResource>? domainUrl = null,
        IResourceBuilder<ParameterResource>? clientId = null,
        IResourceBuilder<ParameterResource>? clientSecret = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        domainUrl ??= builder.AddParameter($"{name}-domain-url");
        clientId ??= builder.AddParameter($"{name}-client-id");
        clientSecret ??= builder.AddParameter($"{name}-client-secret", secret: true);

        return builder.AddResource(new SalesforceResource(name, domainUrl.Resource, clientId.Resource, clientSecret.Resource))
            .WithInitialState(new CustomResourceSnapshot
            {
                ResourceType = "Salesforce",
                State = KnownResourceStates.Running,
                Properties = []
            });
    }
}
