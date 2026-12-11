using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Salesforce.Bulk;
using Salesforce.Rest;

namespace Salesforce.EntityFrameworkCore.Tests;

/// <summary>SaveChanges through Bulk API jobs (UseBulkApi(n)).</summary>
public class SalesforceBulkSaveTests
{
    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient, ISalesforceBulkClient>();
    private ISalesforceBulkClient Bulk => (ISalesforceBulkClient)_client;
    private readonly List<(SalesforceBulkJob Job, IReadOnlyList<IReadOnlyDictionary<string, object?>> Records)> _jobs = [];
    private Func<SalesforceBulkJob, IReadOnlyDictionary<string, object?>, int, string?> _fail = (_, _, _) => null;
    private int _ids;

    public SalesforceBulkSaveTests()
    {
        Bulk.RunBulkJobAsync(Arg.Any<SalesforceBulkJob>(), Arg.Any<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(),
                Arg.Any<SalesforceBulkOptions?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var job = call.Arg<SalesforceBulkJob>();
                var records = call.Arg<IReadOnlyList<IReadOnlyDictionary<string, object?>>>();
                _jobs.Add((job, records));
                var successful = new List<SalesforceBulkRecord>();
                var failed = new List<SalesforceBulkRecord>();
                // Results in reverse order, as submitted fields.
                for (var i = records.Count - 1; i >= 0; i--)
                {
                    var fields = records[i].ToDictionary(f => f.Key, f => SalesforceBulkFormat.Format(f.Value));
                    var id = records[i].GetValueOrDefault("Id") as string ?? (job.ObjectName == "Account" ? "001" : "003") + (++_ids).ToString("D3");
                    if (_fail(job, records[i], i) is { } error)
                    {
                        failed.Add(new SalesforceBulkRecord(job.Operation == SalesforceBulkOperation.Insert ? null : id, false, error, fields));
                    }
                    else
                    {
                        successful.Add(new SalesforceBulkRecord(id, job.Operation == SalesforceBulkOperation.Insert, null, fields));
                    }
                }

                return new SalesforceBulkResult(["750J" + _jobs.Count], successful, failed, 0);
            });
    }

    private CrmContext CreateContext(int threshold = 3)
        => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(_client, o => o.UseBulkApi(threshold)).Options);

    [Fact]
    public async Task Inserts_go_through_jobs_parents_first_and_get_their_Ids()
    {
        await using var context = CreateContext();
        var accounts = Enumerable.Range(0, 3).Select(i => new Account { Name = "A" + i }).ToList();
        foreach (var account in accounts)
        {
            account.Contacts.Add(new Contact { LastName = account.Name + "-c" });
        }

        context.Accounts.AddRange(accounts);

        Assert.Equal(6, await context.SaveChangesAsync());

        Assert.Equal([("Account", SalesforceBulkOperation.Insert), ("Contact", SalesforceBulkOperation.Insert)], _jobs.Select(j => (j.Job.ObjectName, j.Job.Operation)));
        Assert.All(accounts, a => Assert.StartsWith("001", a.Id));
        // Each contact's AccountId is its own account's new Id (results came back in another order).
        Assert.All(accounts, a => Assert.Equal(a.Id, a.Contacts.Single().AccountId));
        Assert.All(_jobs[1].Records, r => Assert.StartsWith("001", (string)r["AccountId"]!));
        Assert.All(context.ChangeTracker.Entries(), e => Assert.Equal(EntityState.Unchanged, e.State));
        await _client.DidNotReceiveWithAnyArgs().ExecuteCompositeAsync(default!);
    }

    [Fact]
    public async Task Updates_and_deletes_go_through_jobs_by_Id()
    {
        await using var context = CreateContext();
        var contacts = Enumerable.Range(0, 6).Select(i => new Contact { Id = "003X" + i, LastName = "L" + i }).ToList();
        context.Contacts.AttachRange(contacts);
        foreach (var contact in contacts.Take(3))
        {
            contact.LastName += "!";
        }

        context.Contacts.RemoveRange(contacts.Skip(3));

        Assert.Equal(6, await context.SaveChangesAsync());

        var update = _jobs.Single(j => j.Job.Operation == SalesforceBulkOperation.Update);
        Assert.Equal(["003X0", "003X1", "003X2"], update.Records.Select(r => (string)r["Id"]!).Order());
        Assert.All(update.Records, r => Assert.EndsWith("!", (string)r["LastName"]!));
        Assert.Equal(["003X3", "003X4", "003X5"], _jobs.Single(j => j.Job.Operation == SalesforceBulkOperation.Delete).Records.Select(r => (string)r["Id"]!).Order());
        Assert.Empty(context.ChangeTracker.Entries().Where(e => e.State != EntityState.Unchanged));
    }

    [Fact]
    public async Task Records_that_succeed_are_saved_when_others_fail()
    {
        _fail = (_, record, _) => (string?)record["LastName"] == "bad" ? "REQUIRED_FIELD_MISSING:Required fields are missing: [Email]:Email" : null;
        await using var context = CreateContext();
        var good = new[] { new Contact { LastName = "ok1" }, new Contact { LastName = "ok2" } };
        var bad = new Contact { LastName = "bad" };
        context.Contacts.AddRange([.. good, bad]);

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());

        Assert.Contains("Required fields are missing", exception.Message);
        Assert.Same(bad, Assert.Single(exception.Entries).Entity);
        Assert.All(good, c => Assert.Equal(EntityState.Unchanged, context.Entry(c).State));
        Assert.All(good, c => Assert.StartsWith("003", c.Id));
        Assert.Equal(EntityState.Added, context.Entry(bad).State);
    }

    [Fact]
    public async Task Below_the_threshold_and_concurrency_checked_changes_stay_on_the_REST_API()
    {
        _client.ExecuteCompositeAsync(Arg.Any<IReadOnlyList<SalesforceCompositeSubrequest>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlyList<SalesforceCompositeSubresponse>)call.Arg<IReadOnlyList<SalesforceCompositeSubrequest>>()
                .Select(r => new SalesforceCompositeSubresponse(r.ReferenceId, r.Method == "POST" ? 201 : 204,
                    r.Method == "POST" ? JsonSerializer.SerializeToElement(new { id = "003N" + r.ReferenceId, success = true }) : default))
                .ToList());
        await using var context = CreateContext(threshold: 10);
        context.Contacts.AddRange(new Contact { LastName = "a" }, new Contact { LastName = "b" });

        await context.SaveChangesAsync();

        Assert.Empty(_jobs);

        // Concurrency-checked updates need If-Unmodified-Since: never a job.
        await using var checkedContext = CreateContext(threshold: 2);
        var opportunities = Enumerable.Range(0, 3).Select(i => new Opportunity { Id = "006X" + i, Name = "O" + i, LastModifiedDate = DateTime.UtcNow }).ToList();
        checkedContext.Opportunities.AttachRange(opportunities);
        opportunities.ForEach(o => o.Name += "!");
        _client.ExecuteCompositeAsync(Arg.Any<IReadOnlyList<SalesforceCompositeSubrequest>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlyList<SalesforceCompositeSubresponse>)call.Arg<IReadOnlyList<SalesforceCompositeSubrequest>>()
                .Select(r => new SalesforceCompositeSubresponse(r.ReferenceId, r.Method == "GET" ? 200 : 204,
                    r.Method == "GET" ? JsonSerializer.SerializeToElement(new { LastModifiedDate = "2026-12-11T10:00:00.000+0000" }) : default))
                .ToList());

        await checkedContext.SaveChangesAsync();

        Assert.Empty(_jobs);
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
        public DbSet<Contact> Contacts => Set<Contact>();
        public DbSet<Opportunity> Opportunities => Set<Opportunity>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Account>().HasMany(a => a.Contacts).WithOne().HasForeignKey(c => c.AccountId);
            modelBuilder.Entity<Opportunity>().Property(o => o.LastModifiedDate).IsConcurrencyToken();
        }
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

    private class Opportunity
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public DateTime LastModifiedDate { get; set; }
    }
}
