using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>Reads through Bulk API query jobs (WithBulkApi), and BulkUpsertAsync.</summary>
public class SalesforceBulkQueryTests
{
    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient, ISalesforceBulkClient>();
    private ISalesforceBulkClient Bulk => (ISalesforceBulkClient)_client;
    private readonly List<string> _queries = [];
    private readonly List<SalesforceBulkQueryOptions?> _queryOptions = [];
    private IReadOnlyList<IReadOnlyDictionary<string, string?>> _rows = [];

    public SalesforceBulkQueryTests()
    {
        Bulk.QueryAsync(Arg.Any<string>(), Arg.Any<SalesforceBulkQueryOptions?>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            _queries.Add(call.Arg<string>());
            _queryOptions.Add(call.Arg<SalesforceBulkQueryOptions?>());
            return Rows(_rows);
        });
    }

    private static async IAsyncEnumerable<IReadOnlyDictionary<string, string?>> Rows(IEnumerable<IReadOnlyDictionary<string, string?>> rows)
    {
        foreach (var row in rows)
        {
            await Task.Yield();
            yield return row;
        }
    }

    private CrmContext CreateContext() => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(_client).Options);

    private static Dictionary<string, string?> Row(params (string Column, string? Value)[] values)
        => values.ToDictionary(v => v.Column, v => v.Value);

    [Fact]
    public async Task A_condition_over_a_bulk_page_is_counted_over_REST()
    {
        // The page is read through a query job; COUNT() of its matching rows over REST (query jobs don't count).
        _rows = [Row(("Id", "003A")), Row(("Id", "003B"))];
        string? counted = null;
        _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            counted = call.Arg<string>();
            return System.Text.Json.JsonSerializer.Deserialize<SalesforceQueryResult>("""{"totalSize":1,"done":true,"records":[]}""")!;
        });
        await using var context = CreateContext();

        Assert.True(await context.Contacts.WithBulkApi().OrderBy(c => c.LastName).Take(2).AnyAsync(c => c.LastName == "Lovelace"));
        Assert.Equal("SELECT Id FROM Contact ORDER BY LastName ASC LIMIT 2", Assert.Single(_queries));
        Assert.Equal("SELECT COUNT() FROM Contact WHERE ((LastName = 'Lovelace') AND Id IN ('003A', '003B'))", counted);
    }

    [Fact]
    public async Task WithBulkApi_reads_through_a_query_job_with_typed_values_and_parents()
    {
        _rows =
        [
            Row(("Id", "003A"), ("LastName", "Lovelace"), ("Age__c", "36.0"), ("Active__c", "true"), ("Birthdate", "1815-12-10"),
                ("LastModifiedDate", "2026-12-11T10:00:00.000Z"), ("AccountId", "001A"), ("Account.Id", "001A"), ("Account.Name", "Acme")),
            Row(("Id", "003B"), ("LastName", "Hopper"), ("Age__c", null), ("Active__c", "false"), ("Birthdate", null),
                ("LastModifiedDate", "2026-12-11T10:00:00.000Z"), ("AccountId", null), ("Account.Id", null), ("Account.Name", null))
        ];
        await using var context = CreateContext();

        var contacts = await context.Contacts.Include(c => c.Account).Where(c => c.LastName != "x").IncludeDeleted().WithBulkApi().ToListAsync();

        Assert.Equal(["Lovelace", "Hopper"], contacts.Select(c => c.LastName));
        Assert.Equal(36, contacts[0].Age);
        Assert.True(contacts[0].Active);
        Assert.Equal(new DateOnly(1815, 12, 10), contacts[0].Birthdate);
        Assert.Equal(new DateTime(2026, 12, 11, 10, 0, 0, DateTimeKind.Utc), contacts[0].LastModifiedDate);
        Assert.Equal("Acme", contacts[0].Account!.Name);
        Assert.Null(contacts[1].Age);
        Assert.Null(contacts[1].Account);
        Assert.Contains("FROM Contact WHERE", Assert.Single(_queries));
        Assert.True(_queryOptions[0]!.IncludeDeleted);
        await _client.DidNotReceiveWithAnyArgs().ExecuteSoqlAsync(default!, default);
    }

    [Fact]
    public void WithBulkApi_reads_synchronously_too()
    {
        _rows = [Row(("Id", "003A"), ("LastName", "Lovelace"), ("Active__c", "true"), ("LastModifiedDate", "2026-12-11T10:00:00.000Z"))];
        using var context = CreateContext();

        Assert.Equal("Lovelace", context.Contacts.WithBulkApi().AsNoTracking().Single().LastName);
    }

    [Theory]
    [InlineData("count")]
    [InlineData("group")]
    [InlineData("children")]
    [InlineData("skip")]
    public async Task Queries_bulk_jobs_cant_run_fail_clearly(string shape)
    {
        await using var context = CreateContext();

        var exception = await Assert.ThrowsAsync<NotSupportedException>(() => shape switch
        {
            "count" => context.Contacts.WithBulkApi().CountAsync(),
            "group" => context.Contacts.WithBulkApi().GroupBy(c => c.LastName).Select(g => g.Count()).ToListAsync(),
            "children" => context.Accounts.WithBulkApi().Include(a => a.Contacts).ToListAsync(),
            _ => context.Contacts.WithBulkApi().OrderBy(c => c.LastName).Skip(10).ToListAsync()
        });

        Assert.Contains("Bulk API query jobs don't support it", exception.Message);
        Assert.Empty(_queries);
    }

    [Fact]
    public async Task BulkUpsertAsync_upserts_by_external_Id_and_sets_each_entitys_Id()
    {
        var jobs = new List<(SalesforceBulkJob Job, IReadOnlyList<IReadOnlyDictionary<string, object?>> Records)>();
        Bulk.RunBulkJobAsync(Arg.Any<SalesforceBulkJob>(), Arg.Any<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(),
                Arg.Any<SalesforceBulkOptions?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var records = call.Arg<IReadOnlyList<IReadOnlyDictionary<string, object?>>>();
                jobs.Add((call.Arg<SalesforceBulkJob>(), records));
                // Results in another order than submitted, with the submitted fields.
                return new SalesforceBulkResult(["750JOB"],
                    records.Reverse().Select(r => new SalesforceBulkRecord("003" + r["Code__c"], (string)r["Code__c"]! == "B", null,
                        r.ToDictionary(f => f.Key, f => SalesforceBulkFormat.Format(f.Value)))).ToList(), [], 0);
            });
        await using var context = CreateContext();
        var contacts = new[] { new Contact { Code = "A", LastName = "Same" }, new Contact { Code = "B", LastName = "Same" } };

        Assert.Equal(2, await context.Contacts.BulkUpsertAsync(contacts));

        Assert.Equal(new SalesforceBulkJob("Contact", SalesforceBulkOperation.Upsert, "Code__c"), jobs.Single().Job);
        Assert.Equal(["003A", "003B"], contacts.Select(c => c.Id));
        Assert.DoesNotContain(jobs[0].Records, r => r.ContainsKey("Id"));
        Assert.Empty(context.ChangeTracker.Entries());
    }

    [Fact]
    public async Task BulkUpsertAsync_rejects_duplicate_external_Ids_and_sends_read_only_ones()
    {
        var jobs = new List<IReadOnlyList<IReadOnlyDictionary<string, object?>>>();
        Bulk.RunBulkJobAsync(Arg.Any<SalesforceBulkJob>(), Arg.Any<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(),
                Arg.Any<SalesforceBulkOptions?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var records = call.Arg<IReadOnlyList<IReadOnlyDictionary<string, object?>>>();
                jobs.Add(records);
                return new SalesforceBulkResult(["750JOB"], records.Select(r => new SalesforceBulkRecord("00QA", true, null,
                    r.ToDictionary(f => f.Key, f => SalesforceBulkFormat.Format(f.Value)))).ToList(), [], 0);
            });
        await using var context = CreateContext();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Contacts.BulkUpsertAsync(
            [new Contact { Code = "A", LastName = "x" }, new Contact { Code = "A", LastName = "y" }]));
        Assert.Contains("same 'Code'", exception.Message);
        Assert.Empty(jobs);

        // An external Id that isn't otherwise saved (BeforeSaveBehavior Ignore) is still sent and matched.
        var lead = new Lead { Code = "L1", LastName = "x" };
        Assert.Equal(1, await context.Set<Lead>().BulkUpsertAsync([lead]));
        Assert.Equal("L1", jobs.Single()[0]["Code__c"]);
        Assert.Equal("00QA", lead.Id);
    }

    [Fact]
    public async Task WithBulkApi_rejects_user_mode_and_reads_relationship_columns_whatever_their_case()
    {
        await using var context = CreateContext();
        var exception = await Assert.ThrowsAsync<NotSupportedException>(() => context.Contacts.WithBulkApi().WithUserMode().ToListAsync());
        Assert.Contains("WITH USER_MODE", exception.Message);

        var record = Query.Internal.SalesforceBulkRecords.ToRecord(
            new Dictionary<string, string?> { ["Account.Name"] = "Acme", ["account.Industry"] = "Energy", ["Owner.Name"] = null });
        Assert.Equal("""{"Account":{"Name":"Acme","Industry":"Energy"},"Owner":null}""", record.GetRawText());
    }

    [Fact]
    public void Integers_read_from_text_must_be_whole()
    {
        Assert.Equal(42, Storage.Internal.SalesforceValueReader.ReadValue(System.Text.Json.JsonSerializer.SerializeToElement("42.0"), typeof(int)));
        Assert.ThrowsAny<FormatException>(() => Storage.Internal.SalesforceValueReader.ReadValue(System.Text.Json.JsonSerializer.SerializeToElement("2.5"), typeof(int)));
    }

    [Fact]
    public async Task BulkUpsertAsync_needs_an_external_Id()
    {
        await using var context = CreateContext();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Contacts.BulkUpsertAsync([new Contact { LastName = "x" }]));
        Assert.Contains("external Id must be set", exception.Message);

        exception = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Accounts.BulkUpsertAsync([new Account { Name = "x" }]));
        Assert.Contains("IsSalesforceExternalId", exception.Message);
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Contact> Contacts => Set<Contact>();
        public DbSet<Account> Accounts => Set<Account>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Contact>(b =>
            {
                b.Property(c => c.Age).HasSalesforceFieldName("Age__c");
                b.Property(c => c.Active).HasSalesforceFieldName("Active__c");
                b.Property(c => c.Code).HasSalesforceFieldName("Code__c").IsSalesforceExternalId();
                b.HasOne(c => c.Account).WithMany(a => a.Contacts).HasForeignKey(c => c.AccountId);
            });
            modelBuilder.Entity<Lead>(b =>
            {
                b.Property(l => l.Code).HasSalesforceFieldName("Code__c").IsSalesforceExternalId()
                    .Metadata.SetBeforeSaveBehavior(Microsoft.EntityFrameworkCore.Metadata.PropertySaveBehavior.Ignore);
            });
        }
    }

    private class Lead
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public string? Code { get; set; }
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
        public int? Age { get; set; }
        public bool Active { get; set; }
        public string? Code { get; set; }
        public DateOnly? Birthdate { get; set; }
        public DateTime LastModifiedDate { get; set; }
        public string? AccountId { get; set; }
        public Account? Account { get; set; }
    }
}
