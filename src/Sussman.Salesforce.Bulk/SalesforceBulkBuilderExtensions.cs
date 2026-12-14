using Microsoft.Extensions.DependencyInjection;
using Sussman.Salesforce.Authentication;
using Sussman.Salesforce.Bulk;
using System.Globalization;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Text;
using Sussman.Salesforce;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers <see cref="ISalesforceBulkClient"/>.</summary>
public static class SalesforceBulkBuilderExtensions
{
    /// <summary>Adds <see cref="ISalesforceBulkClient"/> (Bulk API 2.0) to the Salesforce connection.</summary>
    public static SalesforceBuilder AddBulkClient(this SalesforceBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.AddApiClient<ISalesforceBulkClient>((http, sp) => new SalesforceBulkClient(http) { UserContext = sp.GetService<ISalesforceUserContext>() });
        return builder;
    }
}
