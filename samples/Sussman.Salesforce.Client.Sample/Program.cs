using Sussman.Salesforce.Rest;
using Sussman.Salesforce.Client.Sample;
using Sussman.Salesforce;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddHostedService<Worker>();

builder.Services.AddSalesforceClient();

var host = builder.Build();
host.Run();