using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

public class SalesforceProviderTests
{
    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();
    private readonly List<string> _executedSoql = [];

    public SalesforceProviderTests()
    {
        _client.When(c => c.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call => _executedSoql.Add(call.Arg<string>()));
        ReturnsRecords();
    }

    private const string AcmeRecord =
        """{"Id":"001","Name":"Acme","AnnualRevenue":null,"IsActive__c":false,"CreatedDate":"2024-01-15T10:30:00.000+0000"}""";

    private void ReturnsRecords(params string[] records)
    {
        var json = $$"""{"totalSize":{{records.Length}},"done":true,"records":[{{string.Join(",", records)}}]}""";
        _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => JsonSerializer.Deserialize<SalesforceQueryResult>(json)!);
    }

    private void ReturnsCount(int count)
    {
        var json = $$"""{"totalSize":{{count}},"done":true,"records":[]}""";
        _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => JsonSerializer.Deserialize<SalesforceQueryResult>(json)!);
    }

    private CrmContext CreateContext()
        => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(_client).Options);

    #region Mapping and materialization

    [Fact]
    public void Object_and_field_names_are_mapped()
    {
        using var context = CreateContext();

        var soql = context.Invoices.Where(i => i.Amount > 100m).OrderBy(i => i.DueDate).ToQueryString();

        Assert.Equal(
            "SELECT Id, Amount__c, Due_Date__c, Owner.Name, Status__c FROM Invoice__c WHERE (Amount__c > 100) ORDER BY Due_Date__c ASC",
            soql);
    }

    [Fact]
    public async Task Salesforce_values_are_materialized()
    {
        ReturnsRecords("""
            {"attributes":{"type":"Invoice__c"},"Id":"a01","Amount__c":1234.5,"Due_Date__c":"2024-03-01",
             "Owner":{"attributes":{"type":"User"},"Name":"Ada"},"Status__c":"Closed Won"}
            """);

        await using var context = CreateContext();
        var invoice = await context.Invoices.SingleAsync();

        Assert.Equal("a01", invoice.Id);
        Assert.Equal(1234.5m, invoice.Amount);
        Assert.Equal(new DateOnly(2024, 3, 1), invoice.DueDate);
        Assert.Equal("Ada", invoice.OwnerName);
        Assert.Equal(InvoiceStatus.ClosedWon, invoice.Status);
    }

    [Fact]
    public async Task Salesforce_datetimes_and_nulls_are_materialized()
    {
        ReturnsRecords("""
            {"Id":"001","Name":"Acme","AnnualRevenue":null,"IsActive__c":true,"CreatedDate":"2024-01-15T10:30:00.000+0000","Owner":null}
            """);

        await using var context = CreateContext();
        var account = await context.Accounts.SingleAsync();

        Assert.Null(account.AnnualRevenue);
        Assert.True(account.IsActive);
        Assert.Equal(new DateTime(2024, 1, 15, 10, 30, 0, DateTimeKind.Utc), account.CreatedDate);
        Assert.Equal(DateTimeKind.Utc, account.CreatedDate.Kind);
    }

    [Fact]
    public async Task Queried_entities_are_tracked_and_identity_resolved()
    {
        ReturnsRecords(AcmeRecord);

        await using var context = CreateContext();
        var first = await context.Accounts.SingleAsync();
        var second = await context.Accounts.SingleAsync();

        Assert.Same(first, second);
        Assert.Equal(EntityState.Unchanged, context.Entry(first).State);
    }

    [Fact]
    public async Task AsNoTracking_does_not_track()
    {
        ReturnsRecords(AcmeRecord);

        await using var context = CreateContext();
        var account = await context.Accounts.AsNoTracking().SingleAsync();

        Assert.Empty(context.ChangeTracker.Entries());
        Assert.Equal("Acme", account.Name);
    }

    [Fact]
    public async Task Projection_selects_only_projected_fields()
    {
        ReturnsRecords("""{"Amount__c":10,"Owner":{"Name":"Ada"}}""");

        await using var context = CreateContext();
        var result = await context.Invoices.Select(i => new { i.OwnerName, Doubled = i.Amount * 2 }).ToListAsync();

        Assert.Equal("SELECT Amount__c, Owner.Name FROM Invoice__c", _executedSoql.Single());
        Assert.Equal("Ada", result[0].OwnerName);
        Assert.Equal(20m, result[0].Doubled);
    }

    [Fact]
    public async Task Projection_of_entity_and_member_keeps_entity_layout()
    {
        ReturnsRecords(AcmeRecord);

        await using var context = CreateContext();
        var result = await context.Accounts.Select(a => new { Account = a, a.Name }).SingleAsync();

        Assert.Equal("Acme", result.Name);
        Assert.Equal("001", result.Account.Id);
    }

    [Fact]
    public async Task Null_in_non_nullable_property_gives_actionable_error()
    {
        ReturnsRecords("""{"Id":"001","Name":"Acme","AnnualRevenue":null,"IsActive__c":false,"CreatedDate":null}""");
        await using var context = CreateContext();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Accounts.ToListAsync());
        Assert.Contains("Account.CreatedDate", exception.Message);
        Assert.Contains("nullable", exception.Message);
    }

    [Fact]
    public async Task Many_contexts_with_different_clients_share_one_service_provider()
    {
        // The same internal service provider (its singletons) for every client; the test contexts ignore
        // ManyServiceProvidersCreatedWarning (see TestContextOptions), which would otherwise have said so.
        Microsoft.EntityFrameworkCore.Infrastructure.IModelSource? shared = null;
        for (var i = 0; i < 25; i++)
        {
            var client = Substitute.For<ISalesforceClient>();
            client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(JsonSerializer.Deserialize<SalesforceQueryResult>("""{"totalSize":0,"done":true,"records":[]}""")!);

            await using var context = new CrmContext(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(client).Options);
            await context.Accounts.ToListAsync();
            await client.Received(1).ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
            var modelSource = Microsoft.EntityFrameworkCore.Infrastructure.AccessorExtensions.GetService<Microsoft.EntityFrameworkCore.Infrastructure.IModelSource>(context);
            Assert.Same(shared ??= modelSource, modelSource);
        }
    }

    #endregion

    #region Predicates

    [Fact]
    public void Bool_members_and_negation_translate()
    {
        using var context = CreateContext();

        Assert.EndsWith("WHERE (IsActive__c = TRUE)", context.Accounts.Where(a => a.IsActive).ToQueryString());
        Assert.EndsWith("WHERE (IsActive__c = FALSE)", context.Accounts.Where(a => !a.IsActive).ToQueryString());
        Assert.EndsWith("WHERE (NOT (Name = 'x'))", context.Accounts.Where(a => !(a.Name == "x")).ToQueryString());
    }

    [Fact]
    public void Null_comparisons_translate()
    {
        using var context = CreateContext();

        Assert.EndsWith("WHERE (AnnualRevenue = null)", context.Accounts.Where(a => a.AnnualRevenue == null).ToQueryString());
        Assert.EndsWith("WHERE (Name != null)", context.Accounts.Where(a => a.Name != null).ToQueryString());
    }

    [Fact]
    public void Constant_predicates_translate()
    {
        using var context = CreateContext();
        var flag = false;

        Assert.Equal("SELECT Id, AnnualRevenue, CreatedDate, IsActive__c, Name FROM Account", context.Accounts.Where(a => true).ToQueryString());
        Assert.EndsWith("WHERE (Id = null)", context.Accounts.Where(a => false).ToQueryString());
        Assert.EndsWith("WHERE (Name = 'x')", context.Accounts.Where(a => true && a.Name == "x").ToQueryString());
        Assert.EndsWith("WHERE (Id = null)", context.Accounts.Where(a => flag && a.Name == "x").ToQueryString());
    }

    [Fact]
    public void Constant_on_left_is_mirrored()
    {
        using var context = CreateContext();

        Assert.EndsWith("WHERE (AnnualRevenue < 5)", context.Accounts.Where(a => 5 > a.AnnualRevenue).ToQueryString());
    }

    [Fact]
    public async Task String_methods_translate_to_LIKE_with_escaping()
    {
        await using var context = CreateContext();
        var prefix = "50%_off";

        await context.Accounts.Where(a => a.Name!.StartsWith(prefix)).ToListAsync();
        await context.Accounts.Where(a => a.Name!.EndsWith("Inc")).ToListAsync();
        await context.Accounts.Where(a => a.Name!.Contains("cm")).ToListAsync();

        Assert.EndsWith(@"WHERE Name LIKE '50\%\_off%'", _executedSoql[0]);
        Assert.EndsWith("WHERE Name LIKE '%Inc'", _executedSoql[1]);
        Assert.EndsWith("WHERE Name LIKE '%cm%'", _executedSoql[2]);
    }

    [Fact]
    public async Task Contains_on_collection_translates_to_IN()
    {
        await using var context = CreateContext();
        var ids = new List<string> { "001", "002" };
        var empty = new List<string>();

        await context.Accounts.Where(a => ids.Contains(a.Id)).ToListAsync();
        await context.Accounts.Where(a => empty.Contains(a.Id)).ToListAsync();

        Assert.EndsWith("WHERE Id IN ('001', '002')", _executedSoql[0]);
        Assert.EndsWith("WHERE (Id = null)", _executedSoql[1]);
    }

    [Fact]
    public async Task Contains_on_array_translates_to_IN()
    {
        await using var context = CreateContext();
        string[] names = ["A", "B"];

        await context.Accounts.Where(a => names.Contains(a.Name)).ToListAsync();

        Assert.EndsWith("WHERE Name IN ('A', 'B')", _executedSoql[0]);
    }

    [Fact]
    public async Task String_parameters_cannot_break_out_of_the_literal()
    {
        await using var context = CreateContext();
        var malicious = @"\' OR Name != '";

        await context.Accounts.Where(a => a.Name == malicious).ToListAsync();

        Assert.EndsWith(@"WHERE (Name = '\\\' OR Name != \'')", _executedSoql.Single());
    }

    [Fact]
    public async Task Literals_use_invariant_culture()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        try
        {
            await using var context = CreateContext();
            var revenue = 1234.5m;
            var since = new DateTime(2024, 1, 15, 10, 30, 0, DateTimeKind.Utc);
            var due = new DateOnly(2024, 3, 1);

            await context.Accounts.Where(a => a.AnnualRevenue > revenue && a.CreatedDate >= since).ToListAsync();
            await context.Invoices.Where(i => i.DueDate == due).ToListAsync();

            Assert.EndsWith("WHERE ((AnnualRevenue > 1234.5) AND (CreatedDate >= 2024-01-15T10:30:00Z))", _executedSoql[0]);
            Assert.EndsWith("WHERE (Due_Date__c = 2024-03-01)", _executedSoql[1]);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [Fact]
    public void Enum_values_translate_to_picklist_strings()
    {
        using var context = CreateContext();

        Assert.EndsWith("WHERE (Status__c = 'Draft')", context.Invoices.Where(i => i.Status == InvoiceStatus.Draft).ToQueryString());
    }

    [Fact]
    public async Task Enum_picklist_names_round_trip_between_reads_and_filters()
    {
        await using var context = CreateContext();
        var status = InvoiceStatus.ClosedWon;

        await context.Invoices.Where(i => i.Status == status || i.Status == InvoiceStatus.OnHold).ToListAsync();

        // The same mapping is used to read "Closed Won" (see Salesforce_values_are_materialized) and to filter.
        Assert.EndsWith("WHERE ((Status__c = 'Closed Won') OR (Status__c = 'On Hold'))", _executedSoql.Single());
    }

    [Fact]
    public async Task Unknown_picklist_values_give_actionable_error()
    {
        ReturnsRecords("""{"Id":"a01","Amount__c":1,"Due_Date__c":"2024-03-01","Owner":null,"Status__c":"Closed Lost"}""");
        await using var context = CreateContext();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Invoices.ToListAsync());
        Assert.Contains("Closed Lost", exception.ToString());
        Assert.Contains("JsonStringEnumMemberName", exception.ToString());
    }

    [Fact]
    public void TimeSpan_values_use_the_Salesforce_time_format()
    {
        using var context = CreateContext();

        Assert.EndsWith("WHERE (Start__c = 10:30:00.000Z)",
            context.Shifts.Where(s => s.Start == new TimeSpan(10, 30, 0)).ToQueryString());
        Assert.EndsWith("WHERE (End__c = 18:00:00.000Z)",
            context.Shifts.Where(s => s.End == new TimeOnly(18, 0)).ToQueryString());
    }

    [Fact]
    public void Unsupported_compositions_fail_clearly()
    {
        using var context = CreateContext();

        // Filtering after Take would change which rows are returned.
        Assert.Throws<InvalidOperationException>(() => context.Accounts.Take(5).Where(a => a.Name == "x").ToList());
        // LIMIT applies after GROUP BY in SOQL, so Take(...).Distinct() can't be expressed.
        Assert.Throws<InvalidOperationException>(() => context.Accounts.Select(a => a.Name).Take(5).Distinct().ToList());
        Assert.Throws<InvalidOperationException>(() => context.Accounts.Where(a => a.Name!.Length > 3).ToList());
    }

    #endregion

    #region Element operators and aggregates

    [Fact]
    public async Task First_and_FirstOrDefault_use_LIMIT_1()
    {
        ReturnsRecords(AcmeRecord);
        await using var context = CreateContext();

        var account = await context.Accounts.OrderBy(a => a.Name).FirstAsync(a => a.Name != null);

        Assert.Equal("001", account.Id);
        Assert.EndsWith("WHERE (Name != null) ORDER BY Name ASC LIMIT 1", _executedSoql.Single());
    }

    [Fact]
    public async Task FirstOrDefault_returns_null_when_empty_and_First_throws()
    {
        await using var context = CreateContext();

        Assert.Null(await context.Accounts.FirstOrDefaultAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => context.Accounts.FirstAsync());
    }

    [Fact]
    public async Task Single_throws_when_more_than_one_match()
    {
        ReturnsRecords(AcmeRecord, AcmeRecord.Replace("001", "002"));
        await using var context = CreateContext();

        await Assert.ThrowsAsync<InvalidOperationException>(() => context.Accounts.SingleAsync());
        Assert.EndsWith("LIMIT 2", _executedSoql.Single());
    }

    [Fact]
    public async Task Find_queries_by_Id()
    {
        ReturnsRecords(AcmeRecord);
        await using var context = CreateContext();

        var account = await context.Accounts.FindAsync("001");
        var again = await context.Accounts.FindAsync("001");

        Assert.Same(account, again);
        Assert.Equal("SELECT Id, AnnualRevenue, CreatedDate, IsActive__c, Name FROM Account WHERE (Id = '001') LIMIT 1", _executedSoql.Single());
    }

    [Fact]
    public async Task Count_uses_COUNT()
    {
        ReturnsCount(42);
        await using var context = CreateContext();

        Assert.Equal(42, await context.Accounts.CountAsync(a => a.IsActive));
        Assert.Equal(42L, context.Accounts.LongCount());
        Assert.Equal("SELECT COUNT() FROM Account WHERE (IsActive__c = TRUE)", _executedSoql[0]);
        Assert.Equal("SELECT COUNT() FROM Account", _executedSoql[1]);
    }

    [Fact]
    public async Task Any_uses_COUNT()
    {
        await using var context = CreateContext();
        ReturnsCount(0);
        Assert.False(await context.Accounts.AnyAsync(a => a.Name == "x"));

        ReturnsCount(3);
        Assert.True(context.Accounts.Any());
    }

    #endregion

    #region Configuration

    [Fact]
    public async Task Client_is_resolved_from_application_services()
    {
        ReturnsRecords(AcmeRecord);

        await using var serviceProvider = new ServiceCollection()
            .AddSingleton(_client)
            .AddDbContext<CrmContext>(o => o.UseSalesforce())
            .BuildServiceProvider();

        await using var scope = serviceProvider.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CrmContext>();

        Assert.Single(await context.Accounts.ToListAsync());
    }

    [Fact]
    public void Missing_client_gives_actionable_error()
    {
        using var context = new CrmContext(new DbContextOptionsBuilder<CrmContext>().UseSalesforce().Options);

        var exception = Assert.Throws<InvalidOperationException>(() => context.Accounts.ToList());
        Assert.Contains("AddSalesforce()", exception.Message);
    }

    [Fact]
    public void Resilience_settings_from_UseSalesforce_are_applied()
    {
        using var context = new CrmContext(new DbContextOptionsBuilder<CrmContext>()
            .UseSalesforce(c =>
            {
                c.DomainUrl = "https://resilience.my.salesforce.com";
                c.Resilience = new() { MaxRetryAttempts = 0, AttemptTimeout = TimeSpan.FromMinutes(10) };
            })
            .Options);

        var options = ((Microsoft.EntityFrameworkCore.Infrastructure.IInfrastructure<IServiceProvider>)context)
            .Instance.GetRequiredService<Microsoft.Extensions.Options.IOptions<Sussman.Salesforce.Configuration.SalesforceConfig>>().Value;

        Assert.Equal(0, options.Resilience.MaxRetryAttempts);
        Assert.Equal(TimeSpan.FromMinutes(10), options.Resilience.AttemptTimeout);
    }

    [Fact]
    public void Config_builds_a_rest_client()
    {
        using var context = new CrmContext(new DbContextOptionsBuilder<CrmContext>()
            .UseSalesforce(c =>
            {
                c.DomainUrl = "https://example.my.salesforce.com";
                c.Authentication = new() { ClientId = "id", ClientSecret = "secret" };
            })
            .Options);

        var client = ((Microsoft.EntityFrameworkCore.Infrastructure.IInfrastructure<IServiceProvider>)context)
            .Instance.GetRequiredService<ISalesforceClient>();

        Assert.IsType<SalesforceClient>(client);
    }

    #endregion

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
        public DbSet<Invoice> Invoices => Set<Invoice>();
        public DbSet<Shift> Shifts => Set<Shift>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Account>(b =>
            {
                b.Property(a => a.IsActive).HasSalesforceFieldName("IsActive__c");
                b.Property(a => a.CreatedDate).ValueGeneratedOnAddOrUpdate();
            });

            modelBuilder.Entity<Shift>(b =>
            {
                b.Property(s => s.Start).HasSalesforceFieldName("Start__c");
                b.Property(s => s.End).HasSalesforceFieldName("End__c");
            });

            modelBuilder.Entity<Invoice>(b =>
            {
                b.ToSalesforceObject("Invoice__c");
                b.Property(i => i.Amount).HasSalesforceFieldName("Amount__c");
                b.Property(i => i.DueDate).HasSalesforceFieldName("Due_Date__c");
                b.Property(i => i.OwnerName).HasSalesforceFieldName("Owner.Name");
                b.Property(i => i.Status).HasSalesforceFieldName("Status__c");
            });
        }
    }

    private class Shift
    {
        public string Id { get; set; } = null!;
        public TimeSpan Start { get; set; }
        public TimeOnly End { get; set; }
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public decimal? AnnualRevenue { get; set; }
        public bool IsActive { get; set; }
        public DateTime CreatedDate { get; set; }
    }

    private enum InvoiceStatus
    {
        Draft,
        [System.Text.Json.Serialization.JsonStringEnumMemberName("Closed Won")]
        ClosedWon,
        [System.Runtime.Serialization.EnumMember(Value = "On Hold")]
        OnHold
    }

    private class Invoice
    {
        public string Id { get; set; } = null!;
        public decimal Amount { get; set; }
        public DateOnly DueDate { get; set; }
        public string? OwnerName { get; set; }
        public InvoiceStatus Status { get; set; }
    }
}
