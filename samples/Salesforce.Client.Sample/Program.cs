using Salesforce.Rest;
using Salesforce.Configuration;
using Salesforce.Client.Sample;
using Salesforce;

var x = AuthenticationFlowType.ClientCredentials.ToString();

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddHostedService<Worker>();

builder.Services.AddSalesforceClient();

var host = builder.Build();
host.Run();