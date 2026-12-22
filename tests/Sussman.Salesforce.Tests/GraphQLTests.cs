using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Sussman.Salesforce.Configuration;
using Sussman.Salesforce.GraphQL;

namespace Sussman.Salesforce.Tests;

/// <summary>The GraphQL API client: requests, errors, and the flattened records.</summary>
public class GraphQLTests
{
    private string? _body;

    private ServiceProvider BuildServices(string response)
        => new ServiceCollection()
            .AddSalesforce(c =>
            {
                c.DomainUrl = "https://example.my.salesforce.com";
                c.Authentication = new SalesforceAuthenticationConfig { ClientId = "id", ClientSecret = "secret" };
            })
            .AddGraphQLClient()
            .Services
            .ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => new StubHandler(request =>
            {
                if (request.RequestUri!.AbsolutePath == "/services/oauth2/token")
                {
                    return Json("""{"access_token":"t","instance_url":"https://example.my.salesforce.com","id":"i","token_type":"Bearer","issued_at":"0","signature":"s"}""");
                }

                Assert.Equal("/services/data/v67.0/graphql", request.RequestUri.AbsolutePath);
                _body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return Json(response);
            })))
            .BuildServiceProvider();

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task Records_are_flattened_with_parents_children_count_and_cursor()
    {
        // As Salesforce answers (verified against an org): fields as { value }, connections as edges/node.
        await using var services = BuildServices("""
            {"data":{"uiapi":{"query":{"Account":{"edges":[{"node":{"Id":"001A","Name":{"value":"Acme"},"AnnualRevenue":{"value":5000,"displayValue":"$5,000"},
              "Owner":{"Name":{"value":"Ada"}},"Contacts":{"edges":[null,{"node":{"Id":"003A","LastName":{"value":"Doe"}}}]}}},null],
              "totalCount":3,"pageInfo":{"hasNextPage":true,"endCursor":"djE6MQ=="}}}}},"errors":[],"extensions":{}}
            """);
        var graphql = services.GetRequiredService<ISalesforceGraphQLClient>();

        var response = await graphql.ExecuteAsync("query accounts($First: Int) { uiapi { query { Account(first: $First) { ... } } } }", new Dictionary<string, object?> { ["First"] = 1 });

        using (var sent = JsonDocument.Parse(_body!))
        {
            Assert.StartsWith("query accounts", sent.RootElement.GetProperty("query").GetString());
            // GraphQL variable names are case-sensitive: sent as written.
            Assert.Equal(1, sent.RootElement.GetProperty("variables").GetProperty("First").GetInt32());
        }

        var account = Assert.Single(response.Records("Account"));
        Assert.Equal("001A", account.GetProperty("Id").GetString());
        Assert.Equal("Acme", account.GetProperty("Name").GetString());
        Assert.Equal(5000, account.GetProperty("AnnualRevenue").GetInt32());
        Assert.Equal("Ada", account.GetProperty("Owner").GetProperty("Name").GetString());
        Assert.Equal("Doe", account.GetProperty("Contacts")[0].GetProperty("LastName").GetString());
        Assert.Equal(3, response.TotalCount("Account"));
        Assert.Equal("djE6MQ==", response.NextCursor("Account"));
        Assert.Empty(response.Records("Contact"));
    }

    [ReflectionFact]
    public async Task An_app_s_own_types_as_variables_are_serialized_after_many_requests()
    {
        // See SalesforceClientTests.An_app_s_own_types_are_serialized_after_many_requests.
        await using var services = BuildServices("""{"data":{},"errors":[]}""");
        var graphql = services.GetRequiredService<ISalesforceGraphQLClient>();

        for (var i = 0; i < 40; i++)
        {
            await graphql.ExecuteAsync("query q", new { First = i });
            Assert.Equal($$$"""{"query":"query q","variables":{"First":{{{i}}}}}""", _body);
            await graphql.ExecuteAsync("query q", new Dictionary<string, object?> { ["Where"] = new List<Dictionary<string, object?>> { new() { ["Name"] = new { eq = i } } } });
            Assert.Equal($$$"""{"query":"query q","variables":{"Where":[{"Name":{"eq":{{{i}}}}}]}}""", _body);
        }
    }

    [Fact]
    public async Task Errors_throw_with_their_decoded_messages()
    {
        await using var services = BuildServices("""
            {"data":{},"errors":[{"extensions":{"ErrorType":"ValidationError"},"locations":[{"column":50,"line":1}],
              "message":"Validation error (FieldUndefined@[uiapi/query/Account/edges/node/Nope]) : Field &#39;Nope&#39; in type &#39;Account&#39; is undefined","paths":[]},
              {"extensions":{"ErrorType":null},"message":"Another"}],"extensions":{}}
            """);

        var exception = await Assert.ThrowsAsync<SalesforceGraphQLException>(() =>
            services.GetRequiredService<ISalesforceGraphQLClient>().ExecuteAsync("query { uiapi { query { Account { edges { node { Nope { value } } } } } } }"));

        Assert.Equal(2, exception.Errors.Count);
        Assert.Null(exception.Errors[1].ErrorType);
        var error = exception.Errors[0];
        Assert.Equal(("ValidationError", 1, 50), (error.ErrorType, error.Locations[0].Line, error.Locations[0].Column));
        Assert.Contains("Field 'Nope' in type 'Account' is undefined", exception.Message);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }
}
