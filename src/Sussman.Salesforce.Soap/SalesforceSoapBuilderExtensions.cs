using Microsoft.Extensions.Options;
using Sussman.Salesforce;
using Sussman.Salesforce.Authentication;
using Sussman.Salesforce.Configuration;
using Sussman.Salesforce.Soap;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers <see cref="ISalesforceSoapClient"/>.</summary>
public static class SalesforceSoapBuilderExtensions
{
    /// <summary>
    /// Adds <see cref="ISalesforceSoapClient"/> (the SOAP API's lead conversion, merges, restores and duplicate checks) to
    /// the Salesforce connection: it signs in as the connection's other clients do.
    /// </summary>
    public static SalesforceBuilder AddSoapClient(this SalesforceBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.AddApiClient<ISalesforceSoapClient>((http, sp) => new SalesforceSoapClient(
            http, sp.GetRequiredService<ISalesforceTokenProvider>(), sp.GetRequiredService<IOptions<SalesforceConfig>>().Value.ApiVersion)
        {
            UserContext = sp.GetService<ISalesforceUserContext>()
        });
        return builder;
    }
}
