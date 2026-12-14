using Microsoft.Extensions.DependencyInjection;
using Sussman.Salesforce.Authentication;
using Sussman.Salesforce.GraphQL;
using System.Net.Http.Json;
using System.Net;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json;
using Sussman.Salesforce;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers <see cref="ISalesforceGraphQLClient"/>.</summary>
public static class SalesforceGraphQLBuilderExtensions
{
    /// <summary>Adds <see cref="ISalesforceGraphQLClient"/> (the GraphQL API) to the Salesforce connection.</summary>
    public static SalesforceBuilder AddGraphQLClient(this SalesforceBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.AddApiClient<ISalesforceGraphQLClient>((http, sp) => new SalesforceGraphQLClient(http)
        {
            UserContext = sp.GetService<ISalesforceUserContext>()
        });
        return builder;
    }
}
