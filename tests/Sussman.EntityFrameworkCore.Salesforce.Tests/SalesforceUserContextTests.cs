using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;
using Sussman.Salesforce.Authentication;
using Sussman.Salesforce.Configuration;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>Contexts registered with AddDbContext call Salesforce as the scope's user (ISalesforceUserContext).</summary>
public class SalesforceUserContextTests
{
    private readonly List<string?> _authorizations = [];

    private StubHandler Handler() => new(request =>
    {
        lock (_authorizations)
        {
            _authorizations.Add(request.Headers.Authorization?.Parameter);
        }

        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(request.RequestUri!.AbsolutePath == "/services/oauth2/token"
                ? """{"access_token":"integration","instance_url":"https://acme.my.salesforce.com"}"""
                : """{"totalSize":0,"done":true,"records":[]}""", Encoding.UTF8, "application/json")
        };
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Contexts_query_as_the_requests_user(bool pooled)
    {
        var user = new SignedInUser();
        var services = new ServiceCollection()
            .AddSalesforceClient(c =>
            {
                c.DomainUrl = "https://acme.my.salesforce.com";
                c.Authentication = new SalesforceAuthenticationConfig { ClientId = "key", ClientSecret = "secret" };
            }).Services
            .ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(Handler))
            .AddSingleton<ISalesforceUserContext>(user);
        if (pooled)
        {
            services.AddDbContextPool<CrmContext>(o => o.UseSalesforce());
        }
        else
        {
            services.AddDbContext<CrmContext>(o => o.UseSalesforce());
        }

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        foreach (var session in new[] { "session-jane", "session-bob", null })
        {
            user.Session = session;
            await using var scope = provider.CreateAsyncScope();
            _ = await scope.ServiceProvider.GetRequiredService<CrmContext>().Accounts.ToListAsync();
        }

        Assert.Equal(["session-jane", "session-bob", "integration"], _authorizations.Where(a => a != null));
    }

    [Fact]
    public async Task UseSalesforce_with_a_config_forwards_the_applications_user_context()
    {
        var user = new SignedInUser { Session = "session-jane" };
        await using var provider = new ServiceCollection()
            .AddSingleton<ISalesforceUserContext>(user)
            .AddDbContext<CrmContext>(o => o.UseSalesforce(c =>
            {
                c.DomainUrl = "https://acme.my.salesforce.com";
                c.Authentication = new SalesforceAuthenticationConfig { ClientId = "key", ClientSecret = "secret" };
            }))
            .BuildServiceProvider();

        await using var scope = provider.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CrmContext>();

        // The client EF Core's service provider creates acts as the application's user context.
        var client = Assert.IsType<SalesforceClient>(Microsoft.EntityFrameworkCore.Infrastructure.AccessorExtensions.GetService<ISalesforceClient>(context));
        Assert.Same(user, client.UserContext);
        await Task.CompletedTask;
    }

    private sealed class SignedInUser : ISalesforceUserContext
    {
        private readonly AsyncLocal<string?> _session = new();

        public string? Session { get => _session.Value; set => _session.Value = value; }

        public string? Username => null;

        public ValueTask<SalesforceToken?> GetAccessTokenAsync(CancellationToken cancellationToken)
            => ValueTask.FromResult(Session == null ? null : new SalesforceToken { AccessToken = Session, InstanceUrl = "https://acme.my.salesforce.com" });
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
