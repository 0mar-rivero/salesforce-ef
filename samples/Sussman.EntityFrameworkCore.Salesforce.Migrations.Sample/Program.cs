using Demo;
using Microsoft.EntityFrameworkCore;

// dotnet run -- check-guard: what the guard of real orgs lets through, without a network.
if (args is ["check-guard"])
{
    using var http = new HttpClient(new DemoContextFactory.ReadOnlyOrgHandler(isFake: false) { InnerHandler = new Reached() }) { BaseAddress = new("https://org.invalid") };
    foreach (var (name, request) in new (string, HttpRequestMessage)[]
             {
                 ("GET query", new(HttpMethod.Get, "/services/data/v67.0/query")),
                 ("deployment, checkOnly", Deployment("""{"deployOptions":{"checkOnly":true}}""")),
                 ("deployment, for real", Deployment("""{"deployOptions":{"checkOnly":false}}""")),
                 ("PATCH deployment", new(HttpMethod.Patch, "/services/data/v67.0/metadata/deployRequest/0Af")),
                 ("POST record", new(HttpMethod.Post, "/services/data/v67.0/sobjects/PermissionSet"))
             })
    {
        try
        {
            await http.SendAsync(request);
            Console.WriteLine($"{name}: allowed");
        }
        catch (InvalidOperationException e)
        {
            Console.WriteLine($"{name}: {e.Message}");
        }
    }

    return;

    static HttpRequestMessage Deployment(string json)
        => new(HttpMethod.Post, "/services/data/v67.0/metadata/deployRequest") { Content = new MultipartFormDataContent { { new StringContent(json), "json" } } };
}

// dotnet run -- migrate: context.Database.Migrate() at run time. Without an argument it only says what's applied.
using var context = new DemoContextFactory().CreateDbContext(args);
if (args is ["migrate"])
{
    context.Database.Migrate();
}

Console.WriteLine("Applied: " + string.Join(", ", context.Database.GetAppliedMigrations()));
Console.WriteLine("Pending: " + string.Join(", ", context.Database.GetPendingMigrations()));

sealed class Reached : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(new HttpResponseMessage());
}
