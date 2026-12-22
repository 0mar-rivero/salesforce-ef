using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.DependencyInjection;

namespace Demo;

/// <summary>
/// The context for <c>dotnet ef</c>: against the fake org of fake_org.py, or the org in SALESFORCE_DOMAIN_URL if it's set,
/// which gets reads and check-only deployments only: there's no setting to change that.
/// </summary>
public class DemoContextFactory : IDesignTimeDbContextFactory<DemoContext>
{
    public DemoContext CreateDbContext(string[] args)
    {
        var url = Environment.GetEnvironmentVariable("SALESFORCE_DOMAIN_URL");
        var isFake = url == null;
        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureHttpClientDefaults(http => http.AddHttpMessageHandler(() => new ReadOnlyOrgHandler(isFake)));
        services.AddSalesforce(o =>
        {
            o.DomainUrl = url ?? "https://fake-org.invalid";
            o.Authentication = new()
            {
                ClientId = Environment.GetEnvironmentVariable("SALESFORCE_CLIENT_ID") ?? "fake",
                ClientSecret = Environment.GetEnvironmentVariable("SALESFORCE_CLIENT_SECRET") ?? "fake"
            };
        }).AddRestClient().AddToolingClient();
        services.AddDbContext<DemoContext>(o => o.UseSalesforce().UseSalesforceMigrations(m => m.ValidateOnly = !isFake));
        return services.BuildServiceProvider().CreateScope().ServiceProvider.GetRequiredService<DemoContext>();
    }

    /// <summary>Refuses, for a real org, every request that could change something, whatever the code above it asks for.</summary>
    internal sealed class ReadOnlyOrgHandler(bool isFake) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (!isFake && request.Method != HttpMethod.Get && !path.EndsWith("/services/oauth2/token", StringComparison.Ordinal))
            {
                var isDeployment = request.Method == HttpMethod.Post && path.EndsWith("/metadata/deployRequest", StringComparison.Ordinal);
                if (!isDeployment || !await IsCheckOnlyAsync(request.Content!, cancellationToken))
                {
                    throw new InvalidOperationException($"BLOCKED: {request.Method} {path} isn't a read or a check-only deployment.");
                }

                Console.Error.WriteLine("[guard] check-only deployment allowed");
            }

            if (isFake)
            {
                request.RequestUri = new Uri("http://localhost:5987" + request.RequestUri.PathAndQuery);
            }

            return await base.SendAsync(request, cancellationToken);
        }

        private static async Task<bool> IsCheckOnlyAsync(HttpContent content, CancellationToken cancellationToken)
        {
            await content.LoadIntoBufferAsync(cancellationToken);
            foreach (var part in (MultipartFormDataContent)content)
            {
                if (part.Headers.ContentDisposition?.Name?.Trim('"') == "json")
                {
                    using var json = JsonDocument.Parse(await part.ReadAsStringAsync(cancellationToken));
                    return json.RootElement.GetProperty("deployOptions").GetProperty("checkOnly").ValueKind == JsonValueKind.True;
                }
            }

            return false;
        }
    }
}
