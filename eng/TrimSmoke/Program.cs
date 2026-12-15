using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Sussman.Salesforce.Analytics;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.GraphQL;
using Sussman.Salesforce.Rest;
using Sussman.Salesforce.Tooling;

// A trimmed (and Native AOT) app over the clients, against a stub org: signs in, queries, saves, runs a composite request,
// reads the limits, queries the Tooling and GraphQL APIs and lists reports, with reflection-based JSON off (as in trimmed
// and Native AOT apps). Prints OK, or fails.
var services = new ServiceCollection();
services.AddSalesforce(c =>
    {
        c.DomainUrl = "https://example.my.salesforce.com";
        c.Authentication = new Sussman.Salesforce.Configuration.SalesforceAuthenticationConfig { ClientId = "id", ClientSecret = "secret" };
    })
    .AddRestClient()
    .AddBulkClient()
    .AddPubSubClient()
    .AddSoapClient()
    .AddToolingClient()
    .AddGraphQLClient()
    .AddReportsClient()
    .Services.ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => new Stub()));
await using var provider = services.BuildServiceProvider();
await using var scope = provider.CreateAsyncScope();
var client = scope.ServiceProvider.GetRequiredService<ISalesforceClient>();
var result = await client.ExecuteSoqlAsync("SELECT Id, Name FROM Account");
var id = await client.CreateAsync("Account", new Dictionary<string, object?> { ["Name"] = "Acme", ["NumberOfEmployees"] = 12, ["AnnualRevenue"] = 1.5m });
var composite = await client.ExecuteCompositeAsync([new SalesforceCompositeSubrequest("PATCH", "sobjects/Account/" + id, "u", new Dictionary<string, object?> { ["Name"] = "Acme 2" })]);
var limits = await client.GetLimitsAsync();
var toolingRecords = await scope.ServiceProvider.GetRequiredService<ISalesforceToolingClient>().QueryAsync("SELECT Id FROM ApexClass");
var graphQL = await scope.ServiceProvider.GetRequiredService<ISalesforceGraphQLClient>().ExecuteAsync(
    "query($n: Int) { uiapi { query { Account(first: $n) { edges { node { Id } } } } } }", new Dictionary<string, object?> { ["n"] = 1 });
var reports = await scope.ServiceProvider.GetRequiredService<ISalesforceReportsClient>().ListReportsAsync();
_ = scope.ServiceProvider.GetRequiredService<Sussman.Salesforce.PubSub.ISalesforcePubSubClient>();
_ = scope.ServiceProvider.GetRequiredService<Sussman.Salesforce.Soap.ISalesforceSoapClient>();
_ = scope.ServiceProvider.GetRequiredService<ISalesforceBulkClient>();
Console.WriteLine($"{result.Records[0].GetProperty("Name").GetString()} {id} {composite[0].HttpStatusCode} {limits["DailyApiRequests"].Remaining}"
    + $" {toolingRecords.Count} {graphQL.Data.GetProperty("uiapi").ValueKind} {reports[0].Name} OK");

sealed class Stub : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath.TrimEnd('/');
        var json = path switch
        {
            "/services/oauth2/token" => """{"access_token":"t","instance_url":"https://example.my.salesforce.com","id":"i","token_type":"Bearer","issued_at":"0","signature":"s"}""",
            _ when path.EndsWith("/query") => """{"totalSize":1,"done":true,"records":[{"Id":"001A","Name":"Acme"}]}""",
            _ when path.EndsWith("/sobjects/Account") => """{"id":"001B","success":true,"errors":[]}""",
            _ when path.EndsWith("/graphql") => """{"data":{"uiapi":{"query":{"Account":{"edges":[{"node":{"Id":"001A"}}]}}}},"errors":[]}""",
            _ when path.EndsWith("/analytics/reports") => """[{"id":"00O1","name":"Pipeline","url":"/services/data/v66.0/analytics/reports/00O1"}]""",
            _ when path.EndsWith("/composite") => """{"compositeResponse":[{"referenceId":"u","httpStatusCode":204,"body":null}]}""",
            _ => """{"DailyApiRequests":{"Max":15000,"Remaining":14999}}"""
        };
        return Task.FromResult(new HttpResponseMessage(path.EndsWith("/sobjects/Account") ? HttpStatusCode.Created : HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
    }
}
