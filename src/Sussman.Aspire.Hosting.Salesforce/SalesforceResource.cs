using Aspire.Hosting.ApplicationModel;

namespace Sussman.Aspire.Hosting.Salesforce;

/// <summary>
/// A Salesforce org, reached through a connected app: its connection string is
/// <c>Flow=ClientCredentials;DomainUrl="{domain}";ClientId="{key}";ClientSecret="{secret}"</c> (quoted, so a value may hold
/// <c>;</c> or spaces, though not <c>"</c>), which <c>AddSalesforceClient</c> and
/// <c>AddSalesforceDbContext</c> read in the referencing projects.
/// </summary>
public sealed class SalesforceResource(string name, ParameterResource domainUrl, ParameterResource clientId, ParameterResource clientSecret)
    : Resource(name), IResourceWithConnectionString
{
    /// <summary>The org's My Domain URL, e.g. <c>https://acme.my.salesforce.com</c>.</summary>
    public ParameterResource DomainUrl { get; } = domainUrl;

    /// <summary>The connected app's consumer key.</summary>
    public ParameterResource ClientId { get; } = clientId;

    /// <summary>The connected app's consumer secret (client credentials flow).</summary>
    public ParameterResource ClientSecret { get; } = clientSecret;

    public ReferenceExpression ConnectionStringExpression
        => ReferenceExpression.Create($"Flow=ClientCredentials;DomainUrl=\"{DomainUrl}\";ClientId=\"{ClientId}\";ClientSecret=\"{ClientSecret}\"");
}
