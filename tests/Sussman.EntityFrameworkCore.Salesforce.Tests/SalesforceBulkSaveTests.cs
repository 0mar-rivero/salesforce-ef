using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;
using Sussman.Salesforce;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>SaveChanges through Bulk API jobs (UseBulkApi(n)).</summary>
public class SalesforceBulkSaveTests
{
    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient, ISalesforceBulkClient>();
    private ISalesforceBulkClient Bulk => (ISalesforceBulkClient)_client;
    private readonly List<(SalesforceBulkJob Job, IReadOnlyList<IReadOnlyDictionary<string, object?>> Records)> _jobs = [];
    private Func<SalesforceBulkJob, IReadOnlyDictionary<string, object?>, int, string?> _fail = (_, _, _) => null;
    private Func<IReadOnlyDictionary<string, string>, IReadOnlyDictionary<string, string>> _echo = f => f;
    private Func<string, string> _resultId = id => id;
    private Exception? _throw;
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
                if (_throw != null)
                {
                    throw _throw;
                }

                var successful = new List<SalesforceBulkRecord>();
                var failed = new List<SalesforceBulkRecord>();
                // Results in reverse order, as submitted fields.
                for (var i = records.Count - 1; i >= 0; i--)
                {
                    var fields = _echo(records[i].ToDictionary(f => f.Key, f => SalesforceBulkFormat.Format(f.Value)));
                    var id = _resultId(records[i].GetValueOrDefault("Id") as string ?? (job.ObjectName == "Account" ? "001" : "003") + (++_ids).ToString("D3"));
                    if (_fail(job, records[i], i) is { } error)
                    {
                        failed.Add(new SalesforceBulkRecord(job.Operation == SalesforceBulkOperation.Insert ? null : id, false, error, new Dictionary<string, string>(fields)));
                    }
                    else
                    {
                        successful.Add(new SalesforceBulkRecord(id, job.Operation == SalesforceBulkOperation.Insert, null, new Dictionary<string, string>(fields)));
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
        Assert.Contains("for 1 of 3 records", exception.Message);
        Assert.Contains("The other 2 were saved", exception.Message);
        Assert.DoesNotContain("No changes were saved", exception.Message);
        Assert.Same(bad, Assert.Single(exception.Entries).Entity);
        Assert.All(good, c => Assert.Equal(EntityState.Unchanged, context.Entry(c).State));
        Assert.All(good, c => Assert.StartsWith("003", c.Id));
        Assert.Equal(EntityState.Added, context.Entry(bad).State);
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("cancel")]
    public async Task Records_of_a_job_with_an_unknown_outcome_are_never_sent_again(string how)
    {
        _throw = how == "timeout"
            ? new SalesforceBulkException("The Bulk API job 750J didn't finish within 01:00:00.", new SalesforceBulkResult(["750J"], [], [], 3), new TimeoutException())
            : new OperationCanceledException();
        await using var context = CreateContext();
        var contacts = Enumerable.Range(0, 3).Select(i => new Contact { LastName = "L" + i }).ToArray();
        context.Contacts.AddRange(contacts);

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        Assert.Contains(how == "timeout" ? "unknown outcome" : "canceled", exception.Message);

        // The job may still insert them: a second SaveChanges must not.
        _throw = null;
        var again = await Assert.ThrowsAsync<InvalidOperationException>(() => context.SaveChangesAsync());
        Assert.Contains("outcome is unknown", again.Message);
        Assert.Single(_jobs);

        // Once detached (after checking the job), new entities are saved as usual.
        context.ChangeTracker.Clear();
        context.Contacts.AddRange(Enumerable.Range(0, 3).Select(i => new Contact { LastName = "N" + i }));
        Assert.Equal(3, await context.SaveChangesAsync());
    }

    [Fact]
    public async Task Results_match_with_changed_line_endings_and_18_character_Ids()
    {
        // The CSV echo normalizes line endings.
        _echo = f => f.ToDictionary(p => p.Key, p => p.Value.Replace("\r\n", "\n"));
        await using var context = CreateContext();
        var contacts = Enumerable.Range(0, 3).Select(i => new Contact { LastName = $"line{i}\r\nmore" }).ToArray();
        context.Contacts.AddRange(contacts);
        Assert.Equal(3, await context.SaveChangesAsync());
        Assert.All(contacts, c => Assert.StartsWith("003", c.Id));

        // Tracked with 15-character Ids; results carry 18.
        _resultId = id => id.Length == 15 ? id + "AAA" : id;
        var tracked = Enumerable.Range(0, 3).Select(i => new Contact { Id = "003000000000" + i.ToString("D3"), LastName = "x" }).ToArray();
        context.Contacts.AttachRange(tracked);
        context.Contacts.RemoveRange(tracked);
        Assert.Equal(3, await context.SaveChangesAsync());
        Assert.All(tracked, c => Assert.Equal(EntityState.Detached, context.Entry(c).State));
    }

    /// <summary>
    /// Values as Salesforce echoes them in a job's results, in another form than sent (checked in an org): numbers
    /// (0 as 0.0, 1 as 1.0, -2.010 as -2.01, also a number field written as text, and large doubles in exponent form),
    /// date/times (here as an offset rather than Z), checkboxes (TRUE), line breaks (\r\n as \n).
    /// </summary>
    private static IReadOnlyDictionary<string, string> EchoNumbersAsSalesforce(IReadOnlyDictionary<string, string> fields)
        => fields.ToDictionary(f => f.Key, f => f.Key switch
        {
            "Score" or "Quantity" or "Rank" when decimal.TryParse(f.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number)
                => number.ToString("G29", System.Globalization.CultureInfo.InvariantCulture) is var text && text.Contains('.') ? text : text + ".0",
            "Big" when double.TryParse(f.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var big)
                => big.ToString("0.0###E+0", System.Globalization.CultureInfo.InvariantCulture),
            "Bounced" when DateTimeOffset.TryParse(f.Value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var instant)
                => instant.ToOffset(TimeSpan.FromHours(2)).ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", System.Globalization.CultureInfo.InvariantCulture),
            "DoNotCall" => f.Value.ToUpperInvariant(),
            _ => f.Value.Replace("\r\n", "\n")
        });

    [Fact]
    public async Task Inserts_match_their_results_whatever_form_Salesforce_echoes_numbers_in()
    {
        _echo = EchoNumbersAsSalesforce;
        await using var context = CreateContext();
        var contacts = new[]
        {
            new Contact { LastName = "a", Score = -2.010m, Quantity = 0, Rank = 3, Big = 1e30, DoNotCall = true, Bounced = new DateTimeOffset(2030, 1, 15, 10, 20, 30, 999, TimeSpan.FromHours(5.5)) },
            new Contact { LastName = "a\r\nb", Score = 1.5m, Quantity = 1, Rank = 3, Big = 2e30, DoNotCall = false, Bounced = new DateTimeOffset(2030, 1, 15, 10, 20, 30, 123, TimeSpan.Zero) },
            new Contact { LastName = "a", Score = 0m, Quantity = 0.25, Rank = 30, Big = 1e30, DoNotCall = true, Bounced = new DateTimeOffset(2030, 1, 15, 10, 20, 30, TimeSpan.Zero) }
        };
        context.Contacts.AddRange(contacts);

        Assert.Equal(3, await context.SaveChangesAsync());

        Assert.All(contacts, c => Assert.Equal(EntityState.Unchanged, context.Entry(c).State));
        Assert.Equal(3, contacts.Select(c => c.Id).Distinct().Count());
    }

    [Fact]
    public async Task BulkInsertAsync_matches_its_results_whatever_form_Salesforce_echoes_numbers_in()
    {
        _echo = EchoNumbersAsSalesforce;
        await using var context = CreateContext();
        var contacts = new[]
        {
            new Contact { LastName = "a", Score = -2.010m, Quantity = 0, Rank = 1, Big = 1e30, DoNotCall = true, Bounced = new DateTimeOffset(2030, 1, 15, 10, 20, 30, 999, TimeSpan.FromHours(-3)) },
            new Contact { LastName = "a\r\nb", Score = 3m, Quantity = 1, Rank = 10, Big = -1e30, Bounced = new DateTimeOffset(2030, 1, 15, 10, 20, 30, TimeSpan.Zero) }
        };

        Assert.Equal(2, await context.Contacts.BulkInsertAsync(contacts));

        Assert.All(contacts, c => Assert.StartsWith("003", c.Id));
    }

    [Fact]
    public async Task BulkInsertAsync_reports_results_it_can_t_match_to_their_entities()
    {
        // Echoed in a form that matches no entity: the records are inserted, the entities get no Id.
        _echo = f => f.ToDictionary(p => p.Key, p => p.Key == "LastName" ? p.Value + "?" : p.Value);
        await using var context = CreateContext();
        var contacts = new[] { new Contact { LastName = "a" }, new Contact { LastName = "b" } };

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => context.Contacts.BulkInsertAsync(contacts));

        Assert.Contains("all 2 were inserted, but 2 of the results couldn't be matched", exception.Message);
        Assert.All(contacts, c => Assert.Null(c.Id));
    }

    [Fact]
    public async Task BulkInsertAsync_reports_unmatched_results_also_when_other_records_failed()
    {
        _echo = f => f.ToDictionary(p => p.Key, p => p.Key == "LastName" ? p.Value + "?" : p.Value);
        _fail = (_, record, _) => record["LastName"] is "bad" ? "REQUIRED_FIELD_MISSING:missing:--" : null;
        await using var context = CreateContext();

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() =>
            context.Contacts.BulkInsertAsync([new Contact { LastName = "a" }, new Contact { LastName = "b" }, new Contact { LastName = "bad" }]));

        Assert.Contains("The other 2 were inserted and have their Ids, except 2 whose results couldn't be matched", exception.Message);
    }

    [Fact]
    public async Task A_job_that_cant_be_created_after_others_says_what_was_saved()
    {
        _fail = (job, _, _) => job.ObjectName == "Contact"
            ? throw new SalesforceApiException(System.Net.HttpStatusCode.BadRequest, [new Sussman.Salesforce.SalesforceError("INVALIDENTITY", "Entity type not supported")], null)
            : null;
        await using var context = CreateContext();
        context.Accounts.AddRange(Enumerable.Range(0, 3).Select(i => new Account { Name = "A" + i, Contacts = { new Contact { LastName = "L" + i } } }));

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());

        Assert.Contains("through the Bulk API failed: ", exception.Message);
        Assert.Contains("INVALIDENTITY: Entity type not supported. 3 earlier change(s) in this SaveChanges call were saved by an earlier request", exception.Message);
    }

    [Fact]
    public async Task A_job_that_cant_be_created_is_a_DbUpdateException()
    {
        _throw = new SalesforceApiException(System.Net.HttpStatusCode.BadRequest, [new Sussman.Salesforce.SalesforceError("INVALIDENTITY", "Entity type not supported")], null);
        await using var context = CreateContext();
        context.Contacts.AddRange(Enumerable.Range(0, 3).Select(i => new Contact { LastName = "L" + i }));

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());

        Assert.Contains("Entity type not supported", exception.Message);
        Assert.Equal(3, exception.Entries.Count);
    }

    [Fact]
    public async Task A_small_save_without_a_job_stays_one_atomic_request()
    {
        var composites = 0;
        _client.ExecuteCompositeAsync(Arg.Any<IReadOnlyList<SalesforceCompositeSubrequest>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                composites++;
                return (IReadOnlyList<SalesforceCompositeSubresponse>)call.Arg<IReadOnlyList<SalesforceCompositeSubrequest>>()
                    .Select(r => new SalesforceCompositeSubresponse(r.ReferenceId, r.Method is "POST" or "PATCH" ? 201 : 200,
                        JsonSerializer.SerializeToElement(new { id = "001N" + r.ReferenceId, success = true, created = true })))
                    .ToList();
            });
        await using var context = CreateContext(threshold: 3);

        // Three Account changes, but upserts never go bulk: no job, so one composite request as without UseBulkApi.
        context.Accounts.Upsert(new Account { Code = "A", Name = "a" });
        context.Accounts.Upsert(new Account { Code = "B", Name = "b" });
        context.Accounts.Add(new Account { Name = "c" });

        await context.SaveChangesAsync();

        Assert.Empty(_jobs);
        Assert.Equal(1, composites);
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
            modelBuilder.Entity<Contact>().Property(c => c.Rank).HasConversion<string>();
            modelBuilder.Entity<Account>().Property(a => a.Code).HasSalesforceFieldName("Code__c").IsSalesforceExternalId();
            modelBuilder.Entity<Opportunity>().Property(o => o.LastModifiedDate).IsConcurrencyToken();
        }
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? Code { get; set; }
        public List<Contact> Contacts { get; set; } = [];
    }

    private class Contact
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public string? AccountId { get; set; }
        public decimal? Score { get; set; }
        public double? Quantity { get; set; }
        public int? Rank { get; set; }
        public double? Big { get; set; }
        public bool DoNotCall { get; set; }
        public DateTimeOffset? Bounced { get; set; }
    }

    private class Opportunity
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public DateTime LastModifiedDate { get; set; }
    }
}
