using Salesforce.Client;
using Salesforce.Client.Configuration;
using Salesforce.Client.Sample;

var x = AuthenticationFlowType.ClientCredentials.ToString();

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddHostedService<Worker>();

builder.Services.AddSalesforceClient();

var host = builder.Build();
host.Run();