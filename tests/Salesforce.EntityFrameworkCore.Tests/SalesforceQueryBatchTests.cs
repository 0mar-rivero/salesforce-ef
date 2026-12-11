using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Salesforce.Rest;

namespace Salesforce.EntityFrameworkCore.Tests;

/// <summary>Several queries run as one Composite request (context.QueryBatchAsync).</summary>
public class SalesforceQueryBatchTests
{
    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();
    private readonly List<IReadOnlyList<SalesforceCompositeSubrequest>> _composites = [];
    private Func<SalesforceCompositeSubrequest, (int Status, string Body)> _respond = _ => (200, """{"totalSize":0,"done":true,"records":[]}""");

    public SalesforceQueryBatchTests()
    {
        _client.ExecuteCompositeAsync(Arg.Any<IReadOnlyList<SalesforceCompositeSubrequest>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var subrequests = call.Arg<IReadOnlyList<SalesforceCompositeSubrequest>>();
                _composites.Add(subrequests);
                return (IReadOnlyList<SalesforceCompositeSubresponse>)subrequests.Select(r =>
                {
                    var (status, body) = _respond(r);
                    return new SalesforceCompositeSubresponse(r.ReferenceId, status, JsonDocument.Parse(body).RootElement.Clone());
                }).ToList();
            });
    }

    private CrmContext CreateContext() => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(_client).Options);

    private static string Soql(SalesforceCompositeSubrequest request) => Uri.UnescapeDataString(request.Url[(request.Url.IndexOf("?q=") + 3)..]);

    [Fact]
    public async Task Several_queries_are_one_Composite_request()
    {
        _respond = r => Soql(r).Contains("FROM Account")
            ? (200, """
                {"totalSize":1,"done":true,"records":[{"attributes":{"type":"Account"},"Id":"001A","Name":"Acme",
                  "Contacts":{"totalSize":1,"done":true,"records":[{"attributes":{"type":"Contact"},"Id":"003A","LastName":"Smith","AccountId":"001A"}]}}]}
                """)
            // More than a page: the rest is fetched as usual.
            : (200, """{"totalSize":2,"done":false,"nextRecordsUrl":"/services/data/v67.0/query/01g-2000","records":[{"attributes":{"type":"Contact"},"Id":"003B","LastName":"Jones"}]}""");
        _client.GetNextRecordsAsync("/services/data/v67.0/query/01g-2000", Arg.Any<CancellationToken>()).Returns(
            JsonSerializer.Deserialize<SalesforceQueryResult>("""{"totalSize":2,"done":true,"records":[{"attributes":{"type":"Contact"},"Id":"003C","LastName":"Lee"}]}""")!);
        await using var context = CreateContext();

        var results = await context.QueryBatchAsync(
            context.Accounts.Include(a => a.Contacts).Where(a => a.Name == "Acme"),
            context.Contacts.Where(c => c.AccountId == null).IncludeDeleted().Select(c => new ContactName(c.Id, c.LastName)));

        var composite = Assert.Single(_composites);
        Assert.Equal(2, composite.Count);
        Assert.All(composite, r => Assert.Equal("GET", r.Method));
        Assert.StartsWith("query?q=", composite[0].Url);
        Assert.StartsWith("queryAll?q=", composite[1].Url);
        Assert.Equal("Smith", Assert.Single(results.Of<Account>()).Contacts.Single().LastName);
        Assert.Equal(["Jones", "Lee"], results.Of<ContactName>().Select(c => c.LastName));
        Assert.Equal(2, context.ChangeTracker.Entries().Count());
        await _client.DidNotReceiveWithAnyArgs().ExecuteSoqlAsync(default!, default);

        // The context is back to normal afterwards.
        _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(JsonSerializer.Deserialize<SalesforceQueryResult>("""{"totalSize":0,"done":true,"records":[]}""")!);
        _ = await context.Accounts.ToListAsync();
        await _client.ReceivedWithAnyArgs(1).ExecuteSoqlAsync(default!, default);
    }

    [Fact]
    public async Task More_than_25_queries_take_several_requests()
    {
        await using var context = CreateContext();

        var results = await context.QueryBatchAsync(Enumerable.Range(0, 30).Select(i => (IQueryable)context.Accounts.Where(a => a.Name == "a" + i)).ToList());

        Assert.Equal([25, 5], _composites.Select(c => c.Count));
        Assert.Equal(30, results.Count);
        Assert.Contains("'a29'", Soql(_composites[1][4]));
    }

    [Fact]
    public async Task A_failed_query_fails_the_batch()
    {
        _respond = r => Soql(r).Contains("Contact")
            ? (400, """[{"message":"No such column 'Nope'","errorCode":"INVALID_FIELD"}]""")
            : (200, """{"totalSize":0,"done":true,"records":[]}""");
        await using var context = CreateContext();

        var exception = await Assert.ThrowsAsync<SalesforceApiException>(() => context.QueryBatchAsync(context.Accounts, context.Contacts));

        Assert.Equal("INVALID_FIELD", exception.ErrorCode);
    }

    [Fact]
    public async Task Bulk_queries_cant_be_batched()
    {
        await using var context = CreateContext();

        var exception = await Assert.ThrowsAsync<NotSupportedException>(() => context.QueryBatchAsync(context.Accounts, context.Contacts.WithBulkApi()));

        Assert.Contains("batch of queries", exception.Message);
        Assert.Empty(_composites);
    }

    private record ContactName(string Id, string? LastName);

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
        public DbSet<Contact> Contacts => Set<Contact>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Account>().HasMany(a => a.Contacts).WithOne().HasForeignKey(c => c.AccountId);
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public List<Contact> Contacts { get; set; } = [];
    }

    private class Contact
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public string? AccountId { get; set; }
    }
}
