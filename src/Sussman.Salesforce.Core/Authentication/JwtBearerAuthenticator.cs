using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Sussman.Salesforce.Configuration;

namespace Sussman.Salesforce.Authentication;

/// <summary>
/// OAuth 2.0 JWT bearer flow: signs a short-lived JWT with the connected app's private key and exchanges it for an
/// access token for <see cref="SalesforceAuthenticationConfig.Username"/>. The user must be pre-authorized for the app.
/// </summary>
internal sealed class JwtBearerAuthenticator(
    [FromKeyedServices(SalesforceTokenEndpoint.HttpClientName)] HttpClient httpClient,
    IOptions<SalesforceConfig> options,
    TimeProvider? timeProvider = null)
    : ISalesforceAuthenticator
{
    public const string GrantType = "urn:ietf:params:oauth:grant-type:jwt-bearer";

    /// <summary>Salesforce rejects assertions valid for more than 3 minutes.</summary>
    private static readonly TimeSpan AssertionLifetime = TimeSpan.FromMinutes(3);

    public Task<SalesforceToken> GetTokenAsync(CancellationToken cancellationToken = default)
        => GetTokenAsync(options.Value.Authentication?.Username, cancellationToken);

    /// <summary>A token for the given user (who must be pre-authorized for the connected app).</summary>
    public async Task<SalesforceToken> GetTokenAsync(string? username, CancellationToken cancellationToken = default)
    {
        var config = options.Value;
        var auth = config.Authentication
                   ?? throw new InvalidOperationException("Salesforce:Authentication is not configured.");

        if (string.IsNullOrEmpty(auth.ClientId) || string.IsNullOrEmpty(username))
        {
            throw new InvalidOperationException("The JWT bearer flow requires Salesforce:Authentication:ClientId and Username.");
        }

        var privateKey = !string.IsNullOrWhiteSpace(auth.PrivateKey)
            ? auth.PrivateKey
            : !string.IsNullOrWhiteSpace(auth.PrivateKeyFile)
                ? await ReadPrivateKeyFileAsync(auth.PrivateKeyFile, cancellationToken).ConfigureAwait(false)
                : throw new InvalidOperationException("The JWT bearer flow requires Salesforce:Authentication:PrivateKey or PrivateKeyFile.");

        var assertion = CreateAssertion(
            auth.ClientId,
            username,
            auth.Audience ?? GetDefaultAudience(config.DomainUrl),
            (timeProvider ?? TimeProvider.System).GetUtcNow(),
            privateKey);

        return await SalesforceTokenEndpoint.RequestTokenAsync(httpClient,
        [
            new("grant_type", GrantType),
            new("assertion", assertion)
        ], cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string> ReadPrivateKeyFileAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            return await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                $"The JWT bearer flow's private key file (Salesforce:Authentication:PrivateKeyFile) can't be read: {e.Message}", e);
        }
    }

    /// <summary>Sandboxes authenticate against test.salesforce.com, everything else against login.salesforce.com.</summary>
    public static string GetDefaultAudience(string domainUrl)
        => Uri.TryCreate(domainUrl, UriKind.Absolute, out var uri)
           && (uri.Host.Equals("test.salesforce.com", StringComparison.OrdinalIgnoreCase)
               || uri.Host.EndsWith(".sandbox.my.salesforce.com", StringComparison.OrdinalIgnoreCase))
            ? "https://test.salesforce.com"
            : "https://login.salesforce.com";

    /// <summary>Creates the RS256-signed JWT assertion.</summary>
    public static string CreateAssertion(string clientId, string username, string audience, DateTimeOffset now, string privateKeyPem)
    {
        var header = Base64Url.EncodeToString("""{"alg":"RS256"}"""u8);
        var payload = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["iss"] = clientId,
            ["sub"] = username,
            ["aud"] = audience,
            ["exp"] = now.Add(AssertionLifetime).ToUnixTimeSeconds()
        }, SalesforceJson.Write.Info<Dictionary<string, object>>()));

        using var rsa = RSA.Create();
        try
        {
            rsa.ImportFromPem(privateKeyPem);
        }
        catch (ArgumentException e)
        {
            throw new InvalidOperationException(
                "The JWT bearer private key is not a valid PEM-encoded RSA private key (expected '-----BEGIN PRIVATE KEY-----' or '-----BEGIN RSA PRIVATE KEY-----').",
                e);
        }

        var signingInput = header + "." + payload;
        var signature = rsa.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        return signingInput + "." + Base64Url.EncodeToString(signature);
    }
}
