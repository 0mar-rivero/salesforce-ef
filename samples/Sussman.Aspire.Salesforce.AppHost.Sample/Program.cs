// An Aspire AppHost: the Salesforce org as a resource, referenced by the web API sample.
//
// Set the parameters with user secrets (never commit them):
//   dotnet user-secrets set "Parameters:salesforce-domain-url" "https://yourdomain.my.salesforce.com"
//   dotnet user-secrets set "Parameters:salesforce-client-id" "<consumer key>"
//   dotnet user-secrets set "Parameters:salesforce-client-secret" "<consumer secret>"
// (or leave them out: the dashboard asks for them). Then `dotnet run`, and open the dashboard: the API's traces show
// each Salesforce request, and its health check signs in to the org.

using Aspire.Hosting;
using Sussman.Aspire.Hosting.Salesforce;

var builder = DistributedApplication.CreateBuilder(args);

var salesforce = builder.AddSalesforce("salesforce");

builder.AddDotnetProject("api", "../Sussman.EntityFrameworkCore.Salesforce.WebApi.Sample/Sussman.EntityFrameworkCore.Salesforce.WebApi.Sample.csproj")
    .WithReference(salesforce)
    .WithHttpHealthCheck("/health");

builder.Build().Run();
