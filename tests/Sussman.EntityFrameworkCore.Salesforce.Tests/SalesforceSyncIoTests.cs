using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;
using Sussman.Salesforce;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>Synchronous EF Core calls send requests with HttpClient.Send instead of blocking on async I/O.</summary>
public class SalesforceSyncIoTests
{
    private readonly RecordingHandler _handler = new();

    private CrmContext CreateContext(bool synchronousIO = true)
    {
        var client = new SalesforceClient(new HttpClient(_handler) { BaseAddress = new Uri("https://example.my.salesforce.com/services/data/v67.0/") })
        {
            SupportsSynchronousIO = synchronousIO
        };
        return new CrmContext(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(client).Options);
    }

    [Fact]
    public void Synchronous_queries_and_saves_use_synchronous_IO()
    {
        using var context = CreateContext();

        var account = context.Accounts.Single();
        account.Name = "Renamed";
        context.SaveChanges();
        Assert.Equal(1, context.Accounts.Where(a => a.Name != null).ExecuteUpdate(s => s.SetProperty(a => a.Name, "Bulk")));

        Assert.Equal(0, _handler.AsyncSends);
        Assert.Equal(["GET query", "POST composite", "GET query", "PATCH composite/sobjects"], _handler.SyncSends);
    }

    [Fact]
    public async Task Asynchronous_calls_use_asynchronous_IO()
    {
        await using var context = CreateContext();

        var account = await context.Accounts.SingleAsync();
        account.Name = "Renamed";
        await context.SaveChangesAsync();

        Assert.Empty(_handler.SyncSends);
        Assert.Equal(2, _handler.AsyncSends);
    }

    [Fact]
    public void Without_opting_in_synchronous_calls_use_the_asynchronous_pipeline()
    {
        // A handler chain that may only implement SendAsync stays safe unless the client says otherwise.
        using var context = CreateContext(synchronousIO: false);

        _ = context.Accounts.ToList();

        Assert.Empty(_handler.SyncSends);
        Assert.Equal(1, _handler.AsyncSends);
    }

    [Fact]
    public void Synchronous_errors_are_mapped()
    {
        using var context = CreateContext();
        _handler.Fail = true;

        var exception = Assert.Throws<SalesforceApiException>(() => context.Accounts.ToList());

        Assert.Equal("INVALID_FIELD", exception.ErrorCode);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<string> SyncSends { get; } = [];
        public int AsyncSends { get; private set; }
        public bool Fail { get; set; }

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            SyncSends.Add($"{request.Method} {request.RequestUri!.AbsolutePath.Replace("/services/data/v67.0/", "")}");
            return Respond(request);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            AsyncSends++;
            return Task.FromResult(Respond(request));
        }

        private HttpResponseMessage Respond(HttpRequestMessage request)
        {
            if (Fail)
            {
                return Json(HttpStatusCode.BadRequest, """[{"errorCode":"INVALID_FIELD","message":"No such column"}]""");
            }

            var path = request.RequestUri!.AbsolutePath;
            return path.EndsWith("/query")
                ? Json(HttpStatusCode.OK, """{"totalSize":1,"done":true,"records":[{"Id":"001","Name":"Acme"}]}""")
                : path.EndsWith("/composite")
                    ? Json(HttpStatusCode.OK, """{"compositeResponse":[{"referenceId":"op0","httpStatusCode":204,"body":null}]}""")
                    : Json(HttpStatusCode.OK, """[{"id":"001","success":true,"errors":[]}]""");
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string json)
            => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
    }
}
