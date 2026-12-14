using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;
using Sussman.Salesforce;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

public class SalesforceBulkOperationTests
{
    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();
    private readonly List<string> _executedSoql = [];
    private readonly List<IReadOnlyList<string>> _deletes = [];
    private readonly List<IReadOnlyList<SalesforceRecord>> _updates = [];
    private Func<int, bool> _failCall = _ => false;

    public SalesforceBulkOperationTests()
    {
        _client.When(c => c.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call => _executedSoql.Add(call.Arg<string>()));
        ReturnsIds(3);

        _client.DeleteRecordsAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var ids = call.Arg<IReadOnlyList<string>>();
                _deletes.Add(ids);
                return Results(ids, _failCall(_deletes.Count));
            });

        _client.UpdateRecordsAsync(Arg.Any<IReadOnlyList<SalesforceRecord>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var records = call.Arg<IReadOnlyList<SalesforceRecord>>();
                _updates.Add(records);
                return Results(records.Select(r => r.Id).ToList(), _failCall(_updates.Count));
            });
    }

    private static IReadOnlyList<SalesforceRecordResult> Results(IReadOnlyList<string> ids, bool fail)
        => ids.Select((id, i) => fail
                ? new SalesforceRecordResult(id, false, i == 0
                    ? [new SalesforceError("FIELD_CUSTOM_VALIDATION_EXCEPTION", "Not allowed")]
                    : [new SalesforceError("ALL_OR_NONE_OPERATION_ROLLED_BACK", "Rolled back")])
                : new SalesforceRecordResult(id, true, []))
            .ToList();

    private void ReturnsIds(int count, string? nextRecordsUrl = null)
        => _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => Page(Enumerable.Range(0, count).Select(i => $"006{i:D15}"), nextRecordsUrl));

    private static SalesforceQueryResult Page(IEnumerable<string> ids, string? nextRecordsUrl = null)
    {
        var records = string.Join(",", ids.Select(id => $$"""{"attributes":{"type":"Opportunity"},"Id":"{{id}}"}"""));
        var next = nextRecordsUrl == null ? "null" : $"\"{nextRecordsUrl}\"";
        return JsonSerializer.Deserialize<SalesforceQueryResult>(
            $$"""{"totalSize":0,"done":{{(nextRecordsUrl == null ? "true" : "false")}},"nextRecordsUrl":{{next}},"records":[{{records}}]}""")!;
    }

    private SalesContext CreateContext() => new(new DbContextOptionsBuilder<SalesContext>().UseSalesforce(_client).Options);

    [Fact]
    public async Task ExecuteDelete_deletes_the_matching_records()
    {
        await using var context = CreateContext();

        var deleted = await context.Opportunities.Where(o => !o.IsWon && o.StageName == "Closed Lost").ExecuteDeleteAsync();

        Assert.Equal(3, deleted);
        Assert.Equal("SELECT Id FROM Opportunity WHERE ((IsWon = FALSE) AND (StageName = 'Closed Lost'))", _executedSoql.Single());
        Assert.Equal(["006000000000000000", "006000000000000001", "006000000000000002"], _deletes.Single());
        await _client.Received().DeleteRecordsAsync(Arg.Any<IReadOnlyList<string>>(), true, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Large_bulk_operations_are_split_into_collections_of_200()
    {
        ReturnsIds(150, nextRecordsUrl: "/next");
        _client.GetNextRecordsAsync("/next", Arg.Any<CancellationToken>())
            .Returns(Page(Enumerable.Range(150, 100).Select(i => $"006{i:D15}")));
        await using var context = CreateContext();

        Assert.Equal(250, context.Opportunities.ExecuteDelete());

        Assert.Equal([200, 50], _deletes.Select(d => d.Count));
        Assert.Equal(250, _deletes.SelectMany(d => d).Distinct().Count());
    }

    [Fact]
    public async Task Nothing_matching_sends_nothing()
    {
        ReturnsIds(0);
        await using var context = CreateContext();

        Assert.Equal(0, await context.Opportunities.ExecuteDeleteAsync());
        Assert.Empty(_deletes);
    }

    [Fact]
    public async Task ExecuteUpdate_sets_fields_to_constants_and_variables()
    {
        await using var context = CreateContext();
        var close = new DateOnly(2024, 6, 30);

        var updated = await context.Opportunities
            .Where(o => o.Amount > 1000)
            .OrderBy(o => o.CloseDate)
            .Take(10)
            .ExecuteUpdateAsync(s => s
                .SetProperty(o => o.StageName, "Negotiation")
                .SetProperty(o => o.CloseDate, close)
                .SetProperty(o => o.Priority, Priority.High));

        Assert.Equal(3, updated);
        Assert.Equal("SELECT Id FROM Opportunity WHERE (Amount > 1000) ORDER BY CloseDate ASC LIMIT 10", _executedSoql.Single());

        var records = _updates.Single();
        Assert.Equal(3, records.Count);
        Assert.All(records, r =>
        {
            Assert.Equal("Opportunity", r.ObjectName);
            Assert.Equal(
                new Dictionary<string, object?> { ["StageName"] = "Negotiation", ["CloseDate"] = "2024-06-30", ["Priority__c"] = "High Priority" },
                r.Fields);
        });
    }

    private void ReturnsRecords(params string[] records)
        => _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => JsonSerializer.Deserialize<SalesforceQueryResult>(
                $$"""{"totalSize":{{records.Length}},"done":true,"records":[{{string.Join(",", records)}}]}""")!);

    [Fact]
    public async Task ExecuteUpdate_computes_values_from_each_record()
    {
        ReturnsRecords(
            """{"Id":"006A","Amount":100,"Name":"Big","StageName":"Prospecting","CloseDate":"2026-12-01"}""",
            """{"Id":"006B","Amount":2.5,"Name":"Small","StageName":"Closed Won","CloseDate":"2026-12-24"}""");
        await using var context = CreateContext();
        var factor = 1.1m;

        var updated = await context.Opportunities.Where(o => !o.IsWon).ExecuteUpdateAsync(s => s
            .SetProperty(o => o.Amount, o => o.Amount * factor)
            .SetProperty(o => o.Name, o => o.Name + " (" + o.StageName + ")")
            .SetProperty(o => o.CloseDate, o => o.CloseDate.AddDays(7))
            .SetProperty(o => o.StageName, "Negotiation"));

        Assert.Equal(2, updated);

        // The fields the values read come with the Ids.
        var soql = Assert.Single(_executedSoql);
        Assert.StartsWith("SELECT Id, Amount, Name, StageName, CloseDate FROM Opportunity WHERE", soql);

        var records = _updates.Single().ToDictionary(r => r.Id, r => r.Fields);
        Assert.Equal(110m, records["006A"]["Amount"]);
        Assert.Equal(2.75m, records["006B"]["Amount"]);
        Assert.Equal("Big (Prospecting)", records["006A"]["Name"]);
        Assert.Equal("2026-12-31", records["006B"]["CloseDate"]);
        Assert.All(records.Values, f => Assert.Equal("Negotiation", f["StageName"]));
    }

    [Fact]
    public void ExecuteUpdate_values_that_cant_be_computed_fail_clearly()
    {
        using var context = CreateContext();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            context.Opportunities.ExecuteUpdate(s => s.SetProperty(o => o.Name, o => o.ToString())));

        // EF Core 11 wraps the provider's explanation in its own "could not be translated" error.
        Assert.Contains("uses the record itself", exception.InnerException?.Message ?? exception.Message);
        Assert.Empty(_executedSoql);
    }

    [Fact]
    public async Task Members_of_fields_are_computed_on_the_client_in_the_invariant_culture()
    {
        ReturnsRecords("""{"Id":"006A","Amount":2.5,"Name":"Big","CloseDate":"2026-12-01"}""");
        await using var context = CreateContext();
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
        try
        {
            await context.Opportunities.ExecuteUpdateAsync(s => s
                .SetProperty(o => o.Name, o => o.Name!.Length + " / " + o.CloseDate.Year + " / " + o.Amount.ToString()));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = culture;
        }

        Assert.StartsWith("SELECT Id, Name, CloseDate, Amount FROM Opportunity", Assert.Single(_executedSoql));
        Assert.Equal("3 / 2026 / 2.5", _updates.Single().Single().Fields["Name"]);
    }

    [Fact]
    public void Salesforce_functions_in_values_fail_at_translation()
    {
        using var context = CreateContext();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            context.Opportunities.ExecuteUpdate(s => s.SetProperty(o => o.Amount, o => EF.Functions.ConvertCurrency(o.Amount))));

        Assert.Contains("'ConvertCurrency' can only be used in a query's SOQL", exception.InnerException?.Message ?? exception.Message);
        Assert.Empty(_executedSoql);
    }

    [Fact]
    public async Task Records_returned_twice_are_changed_once()
    {
        ReturnsRecords("""{"Id":"006A","Name":"a"}""", """{"Id":"006A","Name":"a"}""", """{"Id":"006B","Name":"b"}""");
        await using var context = CreateContext();

        Assert.Equal(2, await context.Opportunities.ExecuteUpdateAsync(s => s.SetProperty(o => o.Name, o => o.Name + "!")));
        Assert.Equal(2, await context.Opportunities.ExecuteDeleteAsync());

        Assert.Equal(["006A", "006B"], _updates.Single().Select(r => r.Id));
        Assert.Equal(["006A", "006B"], _deletes.Single());
    }

    [Fact]
    public async Task Any_failing_computation_names_the_record()
    {
        ReturnsRecords("""{"Id":"006A","Name":"Big"}""");
        await using var context = CreateContext();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            context.Opportunities.ExecuteUpdateAsync(s => s.SetProperty(o => o.Name, o => o.Name!.Substring(0, 10))));

        Assert.Contains("for record '006A' failed", exception.Message);
        Assert.IsType<ArgumentOutOfRangeException>(exception.InnerException);
        Assert.Empty(_updates);
    }

    [Fact]
    public async Task Values_can_read_a_parent_s_fields()
    {
        ReturnsRecords(
            """{"Id":"003A","LastName":"Smith","Account":{"attributes":{"type":"Account"},"Name":"Acme"}}""",
            """{"Id":"003B","LastName":"Jones","Account":null}""");
        await using var context = new ContactContext(new DbContextOptionsBuilder<ContactContext>().UseSalesforce(_client).Options);

        var updated = await context.Contacts.Where(c => c.LastName != null).ExecuteUpdateAsync(s => s
            .SetProperty(c => c.LastName, c => c.LastName + " (" + c.Account!.Name + ")")
            .SetProperty(c => c.Title, "Buyer"));

        Assert.Equal(2, updated);
        Assert.StartsWith("SELECT Id, LastName, Account.Name FROM Contact WHERE", Assert.Single(_executedSoql));
        var records = _updates.Single().ToDictionary(r => r.Id, r => r.Fields);
        Assert.Equal("Smith (Acme)", records["003A"]["LastName"]);
        Assert.Equal("Jones ()", records["003B"]["LastName"]);
        Assert.All(records.Values, f => Assert.Equal("Buyer", f["Title"]));
    }

    [Fact]
    public async Task Values_can_read_grandparents_and_non_nullable_parent_fields()
    {
        ReturnsRecords(
            """{"Id":"003A","Account":{"attributes":{"type":"Account"},"Name":"Acme","NumberOfEmployees":500,"Owner":{"attributes":{"type":"User"},"Name":"Ann"}}}""",
            """{"Id":"003B","Account":null}""");
        await using var context = new ContactContext(new DbContextOptionsBuilder<ContactContext>().UseSalesforce(_client).Options);

        await context.Contacts.Where(c => c.Account!.Name != "Globex").ExecuteUpdateAsync(s => s
            .SetProperty(c => c.Title, c => c.Account!.Owner!.Name)
            .SetProperty(c => c.LastName, c => c.Account!.NumberOfEmployees > 100 ? "Big" : "Small"));

        Assert.StartsWith("SELECT Id, Account.Owner.Name, Account.NumberOfEmployees FROM Contact", Assert.Single(_executedSoql));
        var records = _updates.Single().ToDictionary(r => r.Id, r => r.Fields);
        Assert.Equal("Ann", records["003A"]["Title"]);
        Assert.Equal("Big", records["003A"]["LastName"]);
        Assert.Null(records["003B"]["Title"]);
        Assert.Equal("Small", records["003B"]["LastName"]);
    }

    [Fact]
    public async Task A_record_type_parent_is_read_with_its_record_type()
    {
        ReturnsRecords(
            """{"Id":"003A","Account":{"attributes":{"type":"Account"},"Name":"Acme","RecordType":{"DeveloperName":"Business"}}}""",
            """{"Id":"003B","Account":{"attributes":{"type":"Account"},"Name":"Person","RecordType":{"DeveloperName":"PersonAccount"}}}""");
        await using var context = new BusinessContactContext(new DbContextOptionsBuilder<BusinessContactContext>().UseSalesforce(_client).Options);

        await context.Contacts.ExecuteUpdateAsync(s => s.SetProperty(c => c.Title, c => c.Account!.Name));

        Assert.StartsWith("SELECT Id, Account.Name, Account.RecordType.DeveloperName FROM Contact", Assert.Single(_executedSoql));
        var records = _updates.Single().ToDictionary(r => r.Id, r => r.Fields);
        Assert.Equal("Acme", records["003A"]["Title"]);
        Assert.Null(records["003B"]["Title"]);
    }

    [Fact]
    public void Values_using_a_whole_parent_fail_clearly()
    {
        using var context = new ContactContext(new DbContextOptionsBuilder<ContactContext>().UseSalesforce(_client).Options);

        var exception = Assert.Throws<InvalidOperationException>(() => context.Contacts.ExecuteUpdate(s => s
            .SetProperty(c => c.Title, c => c.Account == null ? "none" : c.Account.Name)));

        Assert.Contains("uses a parent itself", exception.InnerException?.Message ?? exception.Message);
        Assert.Empty(_executedSoql);
    }

    private class BusinessContactContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Contact> Contacts => Set<Contact>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Contact>().HasOne(c => c.Account).WithMany().HasForeignKey(c => c.AccountId);
            modelBuilder.Entity<ParentAccount>(b =>
            {
                b.ToSalesforceObject("Account");
                b.HasSalesforceRecordType("Business");
                b.Ignore(a => a.Owner);
                b.Ignore(a => a.OwnerId);
            });
        }
    }

    [Fact]
    public void A_parent_s_fields_can_t_be_set()
    {
        using var context = new ContactContext(new DbContextOptionsBuilder<ContactContext>().UseSalesforce(_client).Options);

        var exception = Assert.Throws<InvalidOperationException>(() =>
            context.Contacts.ExecuteUpdate(s => s.SetProperty(c => c.Account!.Name, "x")));

        Assert.Contains("writable fields of the queried object", exception.InnerException?.Message ?? exception.Message);
        Assert.Empty(_executedSoql);
    }

    private class ContactContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Contact> Contacts => Set<Contact>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Contact>().HasOne(c => c.Account).WithMany().HasForeignKey(c => c.AccountId);
            modelBuilder.Entity<ParentAccount>(b =>
            {
                b.ToSalesforceObject("Account");
                b.HasOne(a => a.Owner).WithMany().HasForeignKey(a => a.OwnerId);
            });
            modelBuilder.Entity<ParentUser>().ToSalesforceObject("User");
        }
    }

    private class Contact
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public string? Title { get; set; }
        public string? AccountId { get; set; }
        public ParentAccount? Account { get; set; }
    }

    private class ParentAccount
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public int NumberOfEmployees { get; set; }
        public string? OwnerId { get; set; }
        public ParentUser? Owner { get; set; }
    }

    private class ParentUser
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
    }

    [Fact]
    public async Task A_value_that_fails_to_compute_changes_nothing()
    {
        ReturnsRecords(
            """{"Id":"006A","Name":"Big"}""",
            """{"Id":"006B","Name":null}""");
        await using var context = CreateContext();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            context.Opportunities.ExecuteUpdateAsync(s => s.SetProperty(o => o.Name, o => o.Name!.ToUpperInvariant())));

        Assert.Contains("for record '006B' failed", exception.Message);
        Assert.Contains("No records were changed", exception.Message);
        Assert.Empty(_updates);
    }

    [Fact]
    public void ExecuteUpdate_cannot_set_the_Id()
    {
        using var context = CreateContext();

        Assert.Throws<InvalidOperationException>(() => context.Opportunities.ExecuteUpdate(s => s.SetProperty(o => o.Id, "006X")));
    }

    [Fact]
    public async Task Failures_report_what_was_already_changed()
    {
        ReturnsIds(250);
        _failCall = call => call == 2;
        await using var context = CreateContext();

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => context.Opportunities.ExecuteDeleteAsync());

        Assert.Contains("FIELD_CUSTOM_VALIDATION_EXCEPTION", exception.Message);
        Assert.Contains("200 record(s) were already deleted", exception.Message);
    }

    [Fact]
    public async Task ExecuteDelete_does_not_change_tracked_entities()
    {
        _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(JsonSerializer.Deserialize<SalesforceQueryResult>(
                """{"totalSize":1,"done":true,"records":[{"Id":"006000000000000000","Name":"A","Amount":1,"IsWon":false,"StageName":null,"CloseDate":"2024-01-01","Priority__c":null}]}""")!);
        await using var context = CreateContext();
        var opportunity = await context.Opportunities.SingleAsync();

        await context.Opportunities.ExecuteDeleteAsync();

        // As with relational providers: bulk operations bypass the change tracker.
        Assert.Equal(EntityState.Unchanged, context.Entry(opportunity).State);
    }

    private class SalesContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Opportunity> Opportunities => Set<Opportunity>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Opportunity>().Property(o => o.Priority).HasSalesforceFieldName("Priority__c");
    }

    private enum Priority
    {
        Low,
        [System.Text.Json.Serialization.JsonStringEnumMemberName("High Priority")]
        High
    }

    private class Opportunity
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public decimal Amount { get; set; }
        public bool IsWon { get; set; }
        public string? StageName { get; set; }
        public DateOnly CloseDate { get; set; }
        public Priority? Priority { get; set; }
    }
}
