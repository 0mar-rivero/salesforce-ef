using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Salesforce.Client;
using Salesforce.Client.Auth;
using Salesforce.Client.Configuration;

namespace Salesforce.EntityFrameworkCore.Tests;

/// <summary>Contexts registered with AddDbContext call Salesforce as the scope's user (ISalesforceUserContext).</summary>
public class SalesforceUserContextTests
{
    [Fact]
    public async Task Each_request_scope_queries_as_its_user()
    {
        var authorizations = new List<string?>();
        await using var services = new ServiceCollection()
            .AddSalesforceClient(c =>
            {
                c.DomainUrl = "https://acme.my.salesforce.com";
                c.Authentication = new SalesforceAuthenticationConfig { ClientId = "key", ClientSecret = "secret" };
            })
            .ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => new StubHandler(request =>
            {
                lock (authorizations)
                {
                    authorizations.Add(request.Headers.Authorization?.Parameter);
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"totalSize":0,"done":true,"records":[]}""", Encoding.UTF8, "application/json")
                };
            })))
            .AddScoped<SignedInUser>()
            .AddScoped<ISalesforceUserContext>(sp => sp.GetRequiredService<SignedInUser>())
            .AddDbContext<CrmContext>(o => o.UseSalesforce())
            .BuildServiceProvider();

        foreach (var session in new[] { "session-jane", "session-bob" })
        {
            await using var scope = services.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<SignedInUser>().Session = session;
            _ = await scope.ServiceProvider.GetRequiredService<CrmContext>().Accounts.ToListAsync();
        }

        Assert.Equal(["session-jane", "session-bob"], authorizations);
    }

    private sealed class SignedInUser : ISalesforceUserContext
    {
        public string? Session { get; set; }

        public string? Username => null;

        public ValueTask<SalesforceToken?> GetAccessTokenAsync(CancellationToken cancellationToken)
            => ValueTask.FromResult<SalesforceToken?>(new SalesforceToken(Session!, "https://acme.my.salesforce.com"));
    }

    private class CrmContext(DbContextOptions<CrmContext> options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
    }

    private class Account
    {
        public string Id { get; set; } = null!;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
            => respond(request);
    }
}
