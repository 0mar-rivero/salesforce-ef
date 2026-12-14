using Microsoft.Extensions.DependencyInjection;
using Sussman.Salesforce.Analytics;
using Sussman.Salesforce.Authentication;
using System.Globalization;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json.Serialization;
using System.Text.Json;
using Sussman.Salesforce;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers <see cref="ISalesforceReportsClient"/>.</summary>
public static class SalesforceAnalyticsBuilderExtensions
{
    /// <summary>Adds <see cref="ISalesforceReportsClient"/> (the Reports and Dashboards API) to the Salesforce connection.</summary>
    public static SalesforceBuilder AddReportsClient(this SalesforceBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.AddApiClient<ISalesforceReportsClient>((http, sp) => new SalesforceReportsClient(http) { UserContext = sp.GetService<ISalesforceUserContext>() });
        return builder;
    }
}
