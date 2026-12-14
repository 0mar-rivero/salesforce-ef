using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Sussman.Salesforce.Authentication;
using Sussman.Salesforce.Configuration;
using Sussman.Salesforce.Tooling;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using System.Text.Json;
using Sussman.Salesforce;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers <see cref="ISalesforceToolingClient"/>.</summary>
public static class SalesforceToolingBuilderExtensions
{
    /// <summary>Adds <see cref="ISalesforceToolingClient"/> (the Tooling API) to the Salesforce connection.</summary>
    public static SalesforceBuilder AddToolingClient(this SalesforceBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.AddApiClient<ISalesforceToolingClient>((http, sp) => new SalesforceToolingClient(http)
        {
            UserContext = sp.GetService<ISalesforceUserContext>(),
            Tokens = sp.GetService<ISalesforceTokenProvider>(),
            ApiVersion = sp.GetService<IOptions<SalesforceConfig>>()?.Value.ApiVersion
        });
        return builder;
    }
}
