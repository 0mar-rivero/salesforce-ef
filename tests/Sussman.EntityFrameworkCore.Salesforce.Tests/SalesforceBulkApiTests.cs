using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>ExecuteUpdate/ExecuteDelete through Bulk API 2.0 jobs, and BulkInsertAsync.</summary>
public class SalesforceBulkApiTests
{
    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient, ISalesforceBulkClient>();
    private readonly List<(SalesforceBulkJob Job, IReadOnlyList<IReadOnlyDictionary<string, object?>> Records)> _jobs = [];
    private Func<SalesforceBulkJob, IReadOnlyList<IReadOnlyDictionary<string, object?>>, SalesforceBulkResult> _respond;

    public SalesforceBulkApiTests()
    {
        _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(
            JsonSerializer.Deserialize<SalesforceQueryResult>("""
                {"totalSize":3,"done":true,"records":[{"attributes":{"type":"Contact"},"Id":"003A"},{"attributes":{"type":"Contact"},"Id":"003B"},{"attributes":{"type":"Contact"},"Id":"003C"}]}
                """)!);
        _respond = (_, records) => new SalesforceBulkResult(["750JOB"],
            records.Select((r, i) => new SalesforceBulkRecord(r.GetValueOrDefault("Id") as string ?? "003NEW" + i, false, null,
                r.ToDictionary(f => f.Key, f => SalesforceBulkFormat.Format(f.Value)))).ToList(), [], 0);
        ((ISalesforceBulkClient)_client).RunBulkJobAsync(Arg.Any<SalesforceBulkJob>(), Arg.Any<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(),
                Arg.Any<SalesforceBulkOptions?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var job = call.Arg<SalesforceBulkJob>();
                var records = call.Arg<IReadOnlyList<IReadOnlyDictionary<string, object?>>>();
                _jobs.Add((job, records));
                return _respond(job, records);
            });
    }

    private CrmContext CreateContext(int? threshold = null)
        => new(new DbContextOptionsBuilder<CrmContext>()
            .UseSalesforce(_client, o =>
            {
                if (threshold is { } minimum)
                {
                    o.UseBulkApi(minimum);
                }
            })
            .Options);

    [Fact]
    public async Task WithBulkApi_runs_ExecuteDelete_and_ExecuteUpdate_as_bulk_jobs()
    {
        await using var context = CreateContext();

        var deleted = await context.Contacts.Where(c => c.LastName == "Old").WithBulkApi().ExecuteDeleteAsync();
        var updated = await context.Contacts.WithBulkApi().ExecuteUpdateAsync(s => s.SetProperty(c => c.LastName, "New").SetProperty(c => c.Email, (string?)null));

        Assert.Equal(3, deleted);
        Assert.Equal(3, updated);
        Assert.Equal(new SalesforceBulkJob("Contact", SalesforceBulkOperation.Delete), _jobs[0].Job);
        Assert.Equal(["003A", "003B", "003C"], _jobs[0].Records.Select(r => r["Id"]));
        Assert.Equal(new SalesforceBulkJob("Contact", SalesforceBulkOperation.Update), _jobs[1].Job);
        Assert.Equal(new Dictionary<string, object?> { ["LastName"] = "New", ["Email"] = null, ["Id"] = "003A" }, _jobs[1].Records[0]);
        _ = _client.DidNotReceiveWithAnyArgs().DeleteRecordsAsync(default!);
    }

    [Theory]
    [InlineData(3, true)]
    [InlineData(4, false)]
    public async Task UseBulkApi_switches_at_its_threshold(int threshold, bool bulk)
    {
        _client.DeleteRecordsAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlyList<SalesforceRecordResult>)call.Arg<IReadOnlyList<string>>().Select(id => new SalesforceRecordResult(id, true, [])).ToList());
        await using var context = CreateContext(threshold);

        Assert.Equal(3, await context.Contacts.ExecuteDeleteAsync());

        Assert.Equal(bulk ? 1 : 0, _jobs.Count);
    }

    [Fact]
    public async Task Partial_failures_report_what_was_changed()
    {
        _respond = (_, records) => new SalesforceBulkResult(["750JOB"],
            [new SalesforceBulkRecord("003A", false, null, new Dictionary<string, string>())],
            [new SalesforceBulkRecord("003B", false, "ENTITY_IS_DELETED:entity is deleted:--", new Dictionary<string, string>())], 1);
        await using var context = CreateContext();

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => context.Contacts.WithBulkApi().ExecuteDeleteAsync());

        Assert.Contains("failed for 2 of 3 records: ENTITY_IS_DELETED", exception.Message);
        Assert.Contains("The other 1 were deleted", exception.Message);
        Assert.Contains("750JOB", exception.Message);
    }

    [Fact]
    public async Task BulkInsertAsync_inserts_and_gives_each_entity_its_Id_whatever_the_result_order()
    {
        _respond = (_, records) => new SalesforceBulkResult(["750JOB"],
            records.Select((r, i) => new SalesforceBulkRecord("003NEW" + i, true, null, r.ToDictionary(f => f.Key, f => SalesforceBulkFormat.Format(f.Value))))
                .Reverse().ToList(), [], 0);
        await using var context = CreateContext();
        var account = new Account { Id = "001A" };
        var contacts = new[]
        {
            new Contact { LastName = "Smith", Account = account },
            new Contact { LastName = "Jones", Email = "j@acme.com" },
            new Contact { LastName = "Smith", Account = account }
        };

        var inserted = await context.Contacts.BulkInsertAsync(contacts);

        Assert.Equal(3, inserted);
        Assert.Equal(new SalesforceBulkJob("Contact", SalesforceBulkOperation.Insert), _jobs.Single().Job);
        Assert.Equal(new Dictionary<string, object?> { ["LastName"] = "Smith", ["AccountId"] = "001A" }, _jobs.Single().Records[0]);
        Assert.Equal(["001A", null, "001A"], contacts.Select(c => c.AccountId)); // as saving sets it
        Assert.Equal("003NEW1", contacts[1].Id);
        Assert.Equal(["003NEW0", "003NEW2"], new[] { contacts[0].Id, contacts[2].Id }.Order());
        Assert.Empty(context.ChangeTracker.Entries());
    }

    [Fact]
    public async Task Only_inserted_entities_get_their_parent_s_foreign_key_so_a_retry_sends_a_changed_parent()
    {
        _respond = (_, records) => new SalesforceBulkResult(["750JOB"],
            [new SalesforceBulkRecord("003A", true, null, records[0].ToDictionary(f => f.Key, f => SalesforceBulkFormat.Format(f.Value)))],
            [new SalesforceBulkRecord(null, false, "INVALID_CROSS_REFERENCE_KEY", new Dictionary<string, string>())], 0);
        await using var context = CreateContext();
        var saved = new Contact { LastName = "Saved", Account = new Account { Id = "001A" } };
        var failed = new Contact { LastName = "Failed", Account = new Account { Id = "001A" } };

        await Assert.ThrowsAsync<DbUpdateException>(() => context.Contacts.BulkInsertAsync([saved, failed]));
        Assert.Equal(("001A", null), (saved.AccountId, failed.AccountId));

        failed.Account = new Account { Id = "001B" };
        _respond = (_, records) => new SalesforceBulkResult(["750JOB"],
            records.Select(r => new SalesforceBulkRecord("003B", true, null, r.ToDictionary(f => f.Key, f => SalesforceBulkFormat.Format(f.Value)))).ToList(), [], 0);
        await context.Contacts.BulkInsertAsync([failed]);

        Assert.Equal("001B", _jobs[^1].Records.Single()["AccountId"]);
        Assert.Equal("001B", failed.AccountId);
    }

    [Fact]
    public async Task Bulk_job_failures_are_DbUpdateExceptions()
    {
        ((ISalesforceBulkClient)_client).RunBulkJobAsync(Arg.Any<SalesforceBulkJob>(), Arg.Any<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(),
                Arg.Any<SalesforceBulkOptions?>(), Arg.Any<CancellationToken>())
            .Returns<SalesforceBulkResult>(_ => throw new SalesforceBulkException("job failed",
                new SalesforceBulkResult(["750A"], [new SalesforceBulkRecord("003A", false, null, new Dictionary<string, string>())], [], 0),
                new TimeoutException()));
        await using var context = CreateContext();

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => context.Contacts.WithBulkApi().ExecuteDeleteAsync());

        Assert.Contains("1 records were already deleted", exception.Message);
    }

    [Fact]
    public async Task BulkInsertAsync_sets_typed_and_getter_only_keys_and_uses_the_configured_options()
    {
        var options = new SalesforceBulkOptions { Timeout = TimeSpan.FromHours(4) };
        await using var context = new TypedContext(new DbContextOptionsBuilder<TypedContext>()
            .UseSalesforce(_client, o => o.UseBulkApi(options: options)).Options);
        var lead = new Lead { Name = "a" };
        var note = new Note("n");

        await context.Leads.BulkInsertAsync([lead]);
        await context.Notes.BulkInsertAsync([note]);

        Assert.Equal(new LeadId("003NEW0"), lead.Id);
        Assert.Equal("003NEW0", note.Id);
        await ((ISalesforceBulkClient)_client).Received(2).RunBulkJobAsync(Arg.Any<SalesforceBulkJob>(),
            Arg.Any<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(), options, Arg.Any<CancellationToken>());
        await Assert.ThrowsAsync<InvalidOperationException>(() => context.Leads.BulkInsertAsync([new Lead { Id = new LeadId("00QOLD"), Name = "b" }]));
    }

    [Fact]
    public async Task An_explicit_client_never_falls_back_to_an_application_wide_bulk_client()
    {
        var restOnly = Substitute.For<ISalesforceClient>();
        restOnly.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(
            JsonSerializer.Deserialize<SalesforceQueryResult>("""{"totalSize":1,"done":true,"records":[{"attributes":{"type":"Contact"},"Id":"003A"}]}""")!);
        var appBulk = Substitute.For<ISalesforceBulkClient>();
        await using var provider = new Microsoft.Extensions.DependencyInjection.ServiceCollection()
            .AddSingleton(appBulk)
            .AddDbContext<CrmContext>(o => o.UseSalesforce(restOnly))
            .BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CrmContext>();

        var exception = await Assert.ThrowsAsync<NotSupportedException>(() => context.Contacts.WithBulkApi().ExecuteDeleteAsync());

        Assert.Contains("UseBulkClient", exception.Message);
        await appBulk.DidNotReceiveWithAnyArgs().RunBulkJobAsync(default!, default!, default, default);

        // Given explicitly, it's used.
        await using var explicitBulk = new CrmContext(new DbContextOptionsBuilder<CrmContext>()
            .UseSalesforce(restOnly, o => o.UseBulkClient((ISalesforceBulkClient)_client)).Options);
        Assert.Equal(1, await explicitBulk.Contacts.WithBulkApi().ExecuteDeleteAsync());
    }

    [Fact]
    public void UseBulkApi_without_a_bulk_client_fails_at_the_first_query()
    {
        using var context = new CrmContext(new DbContextOptionsBuilder<CrmContext>()
            .UseSalesforce(Substitute.For<ISalesforceClient>(), o => o.UseBulkApi()).Options);

        // At the first query, not at the first large save.
        var exception = Assert.Throws<InvalidOperationException>(() => context.Contacts.Where(c => c.LastName == "x").ToList());

        Assert.Contains("UseBulkClient", exception.Message);
    }

    [Fact]
    public async Task BulkInsertAsync_rejects_unsaved_parents_before_sending_anything()
    {
        await using var context = CreateContext();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            context.Contacts.BulkInsertAsync([new Contact { LastName = "x", Account = new Account() }]));

        Assert.Contains("isn't saved yet", exception.Message);
        Assert.Empty(_jobs);
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Contact> Contacts => Set<Contact>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Contact>().HasOne(c => c.Account).WithMany().HasForeignKey(c => c.AccountId);
    }

    private class TypedContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Lead> Leads => Set<Lead>();
        public DbSet<Note> Notes => Set<Note>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Lead>().Property(l => l.Id).HasConversion(id => id.Value, value => new LeadId(value));
            modelBuilder.Entity<Note>(b =>
            {
                b.HasKey(n => n.Id);
                b.Property(n => n.Id).HasField("_id");
                b.Property(n => n.Name);
            });
        }
    }

    private readonly record struct LeadId(string Value);

    private class Lead
    {
        public LeadId Id { get; set; }
        public string? Name { get; set; }
    }

    private class Note(string name)
    {
        private string _id = null!;

        public string Id => _id;
        public string Name { get; set; } = name;
    }

    private class Account
    {
        public string Id { get; set; } = null!;
    }

    private class Contact
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public string? Email { get; set; }
        public string? AccountId { get; set; }
        public Account? Account { get; set; }
    }
}
