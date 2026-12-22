using System.Data.Common;
using Sussman.Salesforce.Configuration;

namespace Sussman.Aspire.Salesforce;

/// <summary>Reads a Salesforce connection string (<c>DomainUrl=...;ClientId=...;ClientSecret=...</c>) onto the configuration.</summary>
internal static class SalesforceConnectionString
{
    private static readonly HashSet<string> Keys = new(StringComparer.OrdinalIgnoreCase)
    {
        "DomainUrl", "Endpoint", "ApiVersion", "Flow", "ClientId", "ClientSecret", "Username", "PrivateKey", "PrivateKeyFile", "Audience"
    };

    public static void Apply(string connectionString, SalesforceConfig config)
    {
        DbConnectionStringBuilder settings;
        try
        {
            settings = new DbConnectionStringBuilder { ConnectionString = connectionString };
        }
        catch (ArgumentException e)
        {
            throw new InvalidOperationException($"The Salesforce connection string isn't valid ({e.Message}): use DomainUrl=...;ClientId=...;ClientSecret=...", e);
        }

        var unknown = settings.Keys.Cast<string>().Where(k => !Keys.Contains(k)).ToList();
        if (unknown.Count > 0)
        {
            throw new InvalidOperationException(
                $"The Salesforce connection string has unknown keys ({string.Join(", ", unknown)}): use {string.Join(", ", Keys.Where(k => k != "Endpoint"))}.");
        }

        string? Setting(string key) => settings.TryGetValue(key, out var value) && value?.ToString() is { Length: > 0 } text ? text : null;

        if ((Setting("DomainUrl") ?? Setting("Endpoint")) is { } domainUrl)
        {
            config.DomainUrl = domainUrl;
        }

        if (Setting("ApiVersion") is { } apiVersion)
        {
            config.ApiVersion = apiVersion;
        }

        var authentication = config.Authentication ?? new SalesforceAuthenticationConfig();
        if (Setting("Flow") is { } flow)
        {
            authentication.Flow = Enum.GetNames<SalesforceAuthenticationFlow>().FirstOrDefault(n => string.Equals(n, flow, StringComparison.OrdinalIgnoreCase)) is { } name
                ? Enum.Parse<SalesforceAuthenticationFlow>(name)
                : throw new InvalidOperationException($"Flow={flow} in the Salesforce connection string must be ClientCredentials or JwtBearer.");
        }
        else if (Setting("ClientSecret") != null)
        {
            // A key and secret are the client credentials flow, whatever the section says.
            authentication.Flow = SalesforceAuthenticationFlow.ClientCredentials;
        }

        authentication.ClientId = Setting("ClientId") ?? authentication.ClientId;
        authentication.ClientSecret = Setting("ClientSecret") ?? authentication.ClientSecret;
        authentication.Username = Setting("Username") ?? authentication.Username;
        authentication.PrivateKey = Setting("PrivateKey") ?? authentication.PrivateKey;
        authentication.PrivateKeyFile = Setting("PrivateKeyFile") ?? authentication.PrivateKeyFile;
        authentication.Audience = Setting("Audience") ?? authentication.Audience;
        config.Authentication = authentication;
    }
}
