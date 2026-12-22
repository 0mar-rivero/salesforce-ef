using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Sussman.Salesforce.Authentication;
using Sussman.Salesforce.Configuration;
using Sussman.Salesforce.PubSub;
using Sussman.Salesforce;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers <see cref="ISalesforcePubSubClient"/>.</summary>
public static class SalesforcePubSubBuilderExtensions
{
    /// <summary>Adds <see cref="ISalesforcePubSubClient"/> (the Pub/Sub API) to the Salesforce connection.</summary>
    public static SalesforceBuilder AddPubSubClient(this SalesforceBuilder builder, Action<SalesforcePubSubOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var options = builder.Services.AddOptions<SalesforcePubSubOptions>();
        if (configure != null)
        {
            options.Configure(configure);
        }

        builder.Services.TryAddSingleton<SalesforcePubSubChannel>();
        builder.Services.TryAddScoped<ISalesforcePubSubClient>(sp => new SalesforcePubSubClient(
            sp.GetRequiredService<SalesforcePubSubChannel>(),
            sp.GetRequiredService<ISalesforceTokenProvider>(),
            sp.GetRequiredService<IOptions<SalesforceConfig>>(),
            sp.GetRequiredService<IOptions<SalesforcePubSubOptions>>(),
            sp.GetService<ISalesforceUserContext>()));
        builder.Expose<ISalesforcePubSubClient>();
        return builder;
    }
}
