namespace Sussman.Aspire.Salesforce;

/// <summary>
/// Settings of the Salesforce client integration, bound from <c>Aspire:Salesforce</c> (and
/// <c>Aspire:Salesforce:{connectionName}</c>), then the <c>configureSettings</c> callback.
/// </summary>
public sealed class SalesforceClientSettings
{
    /// <summary>
    /// The connection: <c>DomainUrl=https://acme.my.salesforce.com;ClientId=...;ClientSecret=...</c> for the client
    /// credentials flow, or <c>DomainUrl=...;ClientId=...;Flow=JwtBearer;Username=...;PrivateKeyFile=...</c>. Read from
    /// <c>ConnectionStrings:{connectionName}</c> (an AppHost's <c>AddSalesforce(...)</c> reference sets it) when not set
    /// here. Other connection settings (resilience, API version) come from the <c>Salesforce</c> section, as without Aspire.
    /// </summary>
    public string? ConnectionString { get; set; }

    /// <summary>Don't register the Salesforce health check (<c>salesforce</c>, which signs in and reads the org's limits).</summary>
    public bool DisableHealthChecks { get; set; }

    /// <summary>Don't add the clients' traces (the <c>Sussman.Salesforce</c> activity source) to OpenTelemetry.</summary>
    public bool DisableTracing { get; set; }

    /// <summary>Don't add the clients' metrics (the <c>Sussman.Salesforce</c> meter) to OpenTelemetry.</summary>
    public bool DisableMetrics { get; set; }
}
