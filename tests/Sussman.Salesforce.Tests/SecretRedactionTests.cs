using System.Reflection;
using Sussman.Salesforce.Authentication;
using Sussman.Salesforce.Configuration;

namespace Sussman.Salesforce.Tests;

/// <summary>Printing or logging a configuration or a token doesn't write its credentials.</summary>
public class SecretRedactionTests
{
    private static SalesforceAuthenticationConfig Authentication() => new()
    {
        Flow = SalesforceAuthenticationFlow.JwtBearer,
        ClientId = "client-id",
        ClientSecret = "s3cret-value",
        Username = "api@acme.com",
        PrivateKey = "-----BEGIN PRIVATE KEY-----",
        PrivateKeyFile = "key.pem",
        Audience = "https://login.salesforce.com"
    };

    [Fact]
    public void Authentication_shows_that_secrets_are_set_and_not_their_values()
        => Assert.Equal(
            "SalesforceAuthenticationConfig { Flow = JwtBearer, ClientId = client-id, ClientSecret = ***, Username = api@acme.com, "
            + "PrivateKey = ***, PrivateKeyFile = key.pem, Audience = https://login.salesforce.com }",
            Authentication().ToString());

    [Fact]
    public void Authentication_shows_that_secrets_are_missing()
        => Assert.Equal(
            "SalesforceAuthenticationConfig { Flow = ClientCredentials, ClientId = client-id, ClientSecret = , Username = , PrivateKey = , PrivateKeyFile = , Audience =  }",
            new SalesforceAuthenticationConfig { ClientId = "client-id", ClientSecret = "" }.ToString());

    [Fact]
    public void Configuration_redacts_its_authentication()
    {
        var text = new SalesforceConfig { DomainUrl = "https://acme.my.salesforce.com", Authentication = Authentication() }.ToString();

        Assert.Contains("DomainUrl = https://acme.my.salesforce.com", text);
        Assert.Contains("ClientSecret = ***", text);
        Assert.Contains("PrivateKey = ***", text);
        Assert.DoesNotContain("s3cret", text);
        Assert.DoesNotContain("BEGIN", text);
    }

    [Fact]
    public void Token_redacts_the_access_token_and_its_signature()
    {
        var token = new SalesforceToken { AccessToken = "00Dxx!token", InstanceUrl = "https://acme.my.salesforce.com", Id = "https://login.salesforce.com/id/00D/005", TokenType = "Bearer", IssuedAt = "1700000000000", Signature = "sig/value=" };

        Assert.Equal(
            "SalesforceToken { AccessToken = ***, InstanceUrl = https://acme.my.salesforce.com, Id = https://login.salesforce.com/id/00D/005, "
            + "TokenType = Bearer, IssuedAt = 1700000000000, Signature = *** }",
            token.ToString());
        Assert.DoesNotContain("00Dxx", new { Token = token }.ToString());
    }

    [Theory]
    [InlineData(typeof(SalesforceAuthenticationConfig))]
    [InlineData(typeof(SalesforceToken))]
    public void Every_property_is_printed(Type type)
    {
        // PrintMembers is written by hand: a new property must be added to it.
        object instance = type == typeof(SalesforceToken) ? new SalesforceToken { AccessToken = "token" } : Authentication();
        var text = instance.ToString()!;

        Assert.All(type.GetProperties(BindingFlags.Public | BindingFlags.Instance), p => Assert.Contains($"{p.Name} = ", text));
    }

    [Fact]
    public void Secrets_still_count_for_equality_and_are_copied()
    {
        var config = new SalesforceConfig { DomainUrl = "https://acme.my.salesforce.com", Authentication = Authentication() };

        Assert.Equal(config, config with { Authentication = Authentication() });
        Assert.NotEqual(config, config with { Authentication = Authentication() with { ClientSecret = "other" } });
        Assert.Equal("s3cret-value", (config.Authentication with { ClientId = "x" }).ClientSecret);
        Assert.NotEqual(new SalesforceToken { AccessToken = "a" }, new SalesforceToken { AccessToken = "b" });
    }
}
