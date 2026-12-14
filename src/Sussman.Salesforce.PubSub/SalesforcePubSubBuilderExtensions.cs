using Avro;
using Eventbus.V1;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Sussman.Salesforce.Authentication;
using Sussman.Salesforce.Configuration;
using Sussman.Salesforce.PubSub;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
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
        builder.Services.TryAddScoped<ISalesforcePubSubClient>(sp => ActivatorUtilities.CreateInstance<SalesforcePubSubClient>(sp));
        builder.Expose<ISalesforcePubSubClient>();
        return builder;
    }
}
