using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Sussman.Salesforce.Configuration;

/// <summary>
/// Validates <see cref="SalesforceConfig"/> when options are first used, reporting every problem at once.
/// </summary>
internal sealed partial class SalesforceConfigValidator : IValidateOptions<SalesforceConfig>
{
    public ValidateOptionsResult Validate(string? name, SalesforceConfig options)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.DomainUrl))
        {
            failures.Add("Salesforce:DomainUrl is required, e.g. https://yourdomain.my.salesforce.com.");
        }
        else if (!Uri.TryCreate(options.DomainUrl, UriKind.Absolute, out var domain) || domain.Scheme != Uri.UriSchemeHttps)
        {
            failures.Add($"Salesforce:DomainUrl '{options.DomainUrl}' must be an absolute https URL, e.g. https://yourdomain.my.salesforce.com.");
        }

        if (string.IsNullOrWhiteSpace(options.ApiVersion) || !ApiVersionPattern().IsMatch(options.ApiVersion))
        {
            failures.Add($"Salesforce:ApiVersion '{options.ApiVersion}' must look like '67.0'.");
        }

        if (options.Authentication is { } auth)
        {
            if (string.IsNullOrWhiteSpace(auth.ClientId))
            {
                failures.Add("Salesforce:Authentication:ClientId (the connected app's consumer key) is required.");
            }

            switch (auth.Flow)
            {
                case SalesforceAuthenticationFlow.ClientCredentials when string.IsNullOrWhiteSpace(auth.ClientSecret):
                    failures.Add("Salesforce:Authentication:ClientSecret is required for the ClientCredentials flow.");
                    break;

                case SalesforceAuthenticationFlow.JwtBearer:
                    if (string.IsNullOrWhiteSpace(auth.Username))
                    {
                        failures.Add("Salesforce:Authentication:Username is required for the JwtBearer flow.");
                    }

                    if (string.IsNullOrWhiteSpace(auth.PrivateKey) == string.IsNullOrWhiteSpace(auth.PrivateKeyFile))
                    {
                        failures.Add("Set exactly one of Salesforce:Authentication:PrivateKey or PrivateKeyFile for the JwtBearer flow.");
                    }

                    if (auth.Audience != null && !Uri.TryCreate(auth.Audience, UriKind.Absolute, out _))
                    {
                        failures.Add($"Salesforce:Authentication:Audience '{auth.Audience}' must be an absolute URL.");
                    }

                    break;
            }
        }

        var resilience = options.Resilience;
        if (resilience.MaxRetryAttempts < 0)
        {
            failures.Add("Salesforce:Resilience:MaxRetryAttempts must not be negative.");
        }

        if (resilience.AttemptTimeout <= TimeSpan.Zero || resilience.TotalTimeout <= TimeSpan.Zero)
        {
            failures.Add("Salesforce:Resilience timeouts must be positive.");
        }

        if (resilience.ApiUsageLimit is { } limit && (double.IsNaN(limit) || limit <= 0 || limit > 1))
        {
            failures.Add($"Salesforce:Resilience:ApiUsageLimit '{limit}' must be a fraction of the daily limit above 0 and at most 1, e.g. 0.95.");
        }

        if (resilience.ApiUsageRecheckInterval <= TimeSpan.Zero)
        {
            failures.Add("Salesforce:Resilience:ApiUsageRecheckInterval must be positive.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    [GeneratedRegex(@"^\d+\.\d+$")]
    private static partial Regex ApiVersionPattern();
}
