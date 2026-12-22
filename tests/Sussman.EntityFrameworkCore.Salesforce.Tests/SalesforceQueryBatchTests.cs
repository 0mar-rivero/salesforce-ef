using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.Salesforce.Rest;
using Sussman.Salesforce;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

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
    public async Task More_than_5_queries_take_several_requests()
    {
        await using var context = CreateContext();

        var results = await context.QueryBatchAsync(Enumerable.Range(0, 12).Select(i => (IQueryable)context.Accounts.Where(a => a.Name == "a" + i)).ToList());

        // Salesforce allows 5 query subrequests per Composite request.
        Assert.Equal([5, 5, 2], _composites.Select(c => c.Count));
        Assert.Equal(12, results.Count);
        Assert.Contains("'a11'", Soql(_composites[2][1]));
    }

    [Theory]
    [InlineData(503, "SERVER_UNAVAILABLE")]
    [InlineData(429, "TOO_MANY_REQUESTS")]
    public async Task A_query_that_fails_transiently_is_sent_again_on_its_own(int status, string code)
    {
        _respond = r => Soql(r).Contains("'b'")
            ? (status, $$"""[{"errorCode":"{{code}}","message":"try later"}]""")
            : (200, """{"totalSize":1,"done":true,"records":[{"attributes":{"type":"Account"},"Id":"001A","Name":"other"}]}""");
        _client.ExecuteSoqlAsync(Arg.Is<string>(s => s.Contains("'b'")), Arg.Any<CancellationToken>()).Returns(
            JsonSerializer.Deserialize<SalesforceQueryResult>("""{"totalSize":1,"done":true,"records":[{"attributes":{"type":"Account"},"Id":"001B","Name":"b"}]}""")!);
        await using var context = CreateContext();

        var results = await context.QueryBatchAsync(new[] { "a", "b", "c" }.Select(n => (IQueryable)context.Accounts.AsNoTracking().Where(a => a.Name == n)).ToList());

        Assert.Equal(["001A", "001B", "001A"], Enumerable.Range(0, 3).Select(i => ((Account)results[i][0]!).Id));
        Assert.Single(_composites);
        await _client.ReceivedWithAnyArgs(1).ExecuteSoqlAsync(default!, default);
    }

    [Fact]
    public async Task A_query_that_s_rejected_isn_t_sent_again()
    {
        _respond = _ => (400, """[{"errorCode":"MALFORMED_QUERY","message":"no"}]""");
        await using var context = CreateContext();

        await Assert.ThrowsAsync<SalesforceApiException>(() => context.QueryBatchAsync(context.Accounts, context.Contacts));

        await _client.DidNotReceiveWithAnyArgs().ExecuteSoqlAsync(default!, default);
    }

    [Fact]
    public async Task Results_are_replayed_in_order_even_when_the_text_changes()
    {
        _respond = _ => (200, """{"totalSize":1,"done":true,"records":[{"attributes":{"type":"Account"},"Id":"001A","Name":"Acme"}]}""");
        await using var context = CreateContext();

        // The query's text differs on each run (as with DateTime.UtcNow).
        var counter = new Counter();
        var results = await context.QueryBatchAsync(context.Accounts.Where(a => a.Name != counter.Next));

        Assert.Equal("Acme", results.Of<Account>().Single().Name);
        Assert.Single(_composites);
        await _client.DidNotReceiveWithAnyArgs().ExecuteSoqlAsync(default!, default);
    }

    [Fact]
    public async Task Queries_of_another_context_are_rejected_before_anything_is_sent()
    {
        await using var context = CreateContext();
        await using var other = CreateContext();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => context.QueryBatchAsync(context.Accounts, other.Contacts));

        Assert.Contains("another DbContext", exception.Message);
        Assert.Empty(_composites);
        await _client.DidNotReceiveWithAnyArgs().ExecuteSoqlAsync(default!, default);

        // Both contexts work normally afterwards.
        _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(JsonSerializer.Deserialize<SalesforceQueryResult>("""{"totalSize":0,"done":true,"records":[]}""")!);
        Assert.Empty(await other.Contacts.ToListAsync());
        Assert.Equal(0, (await context.QueryBatchAsync(context.Accounts))[0].Count);
    }

    [Fact]
    public async Task A_replaced_query_executor_runs_the_batch()
    {
        var executor = new RecordingExecutor();
        await using var context = new CrmContext(new DbContextOptionsBuilder<CrmContext>()
            .UseSalesforce(_client)
            .ReplaceService<Query.Internal.ISalesforceQueryExecutor, RecordingExecutor>()
            .Options);
        RecordingExecutor.Texts.Clear();

        await context.QueryBatchAsync(context.Accounts, context.Contacts);

        Assert.Equal(2, RecordingExecutor.Texts.Count);
        Assert.Empty(_composites);
    }

    [Fact]
    public async Task The_contexts_client_is_available_for_other_calls()
    {
        await using var context = CreateContext();

        Assert.Same(_client, context.Database.GetSalesforceClient());

        // Another provider: a clear error.
        var inMemory = new DbContextOptionsBuilder().UseInMemoryDatabase("x");
        TestContextOptions.IgnoreManyServiceProviders(inMemory);
        await using var other = new DbContext(inMemory.Options);
        var exception = Assert.Throws<InvalidOperationException>(() => other.Database.GetSalesforceClient());
        Assert.Contains("UseSalesforce", exception.Message);
    }

    private sealed class Counter
    {
        private int _value;

        public string Next => "run " + _value++;
    }

    private sealed class RecordingExecutor : Query.Internal.ISalesforceQueryExecutor
    {
        public static readonly List<string> Texts = [];

        public Task<SalesforceQueryResult> ExecuteAsync(
            Query.Internal.SoqlBatch batch, IReadOnlyDictionary<string, object?> parameterValues, CancellationToken cancellationToken)
        {
            Texts.Add(batch.Text);
            return Task.FromResult(new SalesforceQueryResult(0, true, null, []));
        }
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
