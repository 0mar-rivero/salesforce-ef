using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;
using Sussman.Salesforce;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

public class SalesforceQueryLoggingTests
{
    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();
    private readonly List<string> _logs = [];

    public SalesforceQueryLoggingTests()
    {
        _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(JsonSerializer.Deserialize<SalesforceQueryResult>(
                """{"totalSize":2,"done":false,"nextRecordsUrl":"/next","records":[{"Id":"001","Name":"A"}]}""")!);
        _client.GetNextRecordsAsync("/next", Arg.Any<CancellationToken>())
            .Returns(JsonSerializer.Deserialize<SalesforceQueryResult>(
                """{"totalSize":2,"done":true,"records":[{"Id":"002","Name":"B"}]}""")!);
    }

    private LoggingContext CreateContext(bool sensitive = false)
    {
        var builder = new DbContextOptionsBuilder<LoggingContext>()
            .UseSalesforce(_client)
            .LogTo(_logs.Add, LogLevel.Debug);

        return new LoggingContext((sensitive ? builder.EnableSensitiveDataLogging() : builder).Options);
    }

    [Fact]
    public async Task Queries_are_logged_with_placeholders_by_default()
    {
        await using var context = CreateContext();
        var name = "Secret Corp";

        await context.Accounts.Where(a => a.Name == name).ToListAsync();

        var log = Assert.Single(_logs, l => l.Contains("SalesforceEventId.ExecutedQuery"));
        Assert.Contains("SELECT Id, Name FROM Account WHERE (Name = :name)", log);
        Assert.DoesNotContain("Secret Corp", log);
        await _client.Received(1).ExecuteSoqlAsync("SELECT Id, Name FROM Account WHERE (Name = 'Secret Corp')", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Queries_are_logged_with_values_when_sensitive_data_logging_is_enabled()
    {
        await using var context = CreateContext(sensitive: true);
        var name = "Secret Corp";

        await context.Accounts.Where(a => a.Name == name).ToListAsync();

        Assert.Contains(_logs, l => l.Contains("SalesforceEventId.ExecutedQuery") && l.Contains("(Name = 'Secret Corp')"));
    }

    [Fact]
    public async Task Pages_are_logged_at_debug()
    {
        await using var context = CreateContext();

        Assert.Equal(2, (await context.Accounts.ToListAsync()).Count);

        Assert.Contains(_logs, l => l.Contains("SalesforceEventId.ExecutedNextRecords") && l.Contains("next 1 record(s)"));
    }

    [Fact]
    public async Task Query_failures_are_logged()
    {
        _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new SalesforceApiException(HttpStatusCode.BadRequest, [new SalesforceError("INVALID_FIELD", "No such column")], null));

        await using var context = CreateContext();

        await Assert.ThrowsAsync<SalesforceApiException>(() => context.Accounts.ToListAsync());
        Assert.Contains(_logs, l => l.Contains("CoreEventId.QueryIterationFailed") && l.Contains("INVALID_FIELD"));
    }

    private class LoggingContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
    }
}

public class SalesforceModelValidationTests
{
    private static string BuildModelError(Action<ModelBuilder> configure)
    {
        using var context = new ModelContext(configure);
        return Assert.Throws<InvalidOperationException>(() => context.Model).Message;
    }

    [Fact]
    public void Many_to_many_navigations_are_rejected()
    {
        var message = BuildModelError(b => b.Entity<Campaign>().HasMany(c => c.Members).WithMany(m => m.Campaigns));

        Assert.Contains("many-to-many", message);
    }

    [Fact]
    public void Relationships_must_use_a_string_foreign_key_to_the_parent_Id()
    {
        var message = BuildModelError(b => b.Entity<Contact>()
            .HasOne(c => c.Account).WithMany().HasForeignKey(c => c.AccountId).HasPrincipalKey(a => a.Name));

        Assert.Contains("must reference 'Account's Id", message);
    }

    [Fact]
    public void Shadow_properties_are_rejected()
    {
        var message = BuildModelError(b => b.Entity<Account>().Property<string>("Secret"));

        Assert.Contains("shadow property 'Account.Secret'", message);
    }

    [Fact]
    public void Inheritance_without_record_types_is_rejected()
    {
        var message = BuildModelError(b =>
        {
            b.Entity<Account>();
            b.Entity<PartnerAccount>();
        });

        Assert.Contains("'PartnerAccount' derives from 'Account' but has no record type", message);
        Assert.Contains("HasSalesforceRecordType", message);
    }

    [Fact]
    public void Owned_types_are_rejected()
    {
        var message = BuildModelError(b => b.Entity<Order>().OwnsOne(o => o.Address));

        Assert.Contains("owned type", message);
    }

    [Fact]
    public void Complex_collections_are_rejected()
    {
        var message = BuildModelError(b => b.Entity<OrderWithHistory>(o =>
        {
            o.ComplexProperty(x => x.Address);
            o.ComplexCollection(x => x.PreviousAddresses);
        }));

        Assert.Contains("complex property 'OrderWithHistory.PreviousAddresses' is a collection", message);
    }

    [Fact]
    public void Duplicate_field_mappings_are_rejected()
    {
        var message = BuildModelError(b => b.Entity<Account>().Property(a => a.Description).HasSalesforceFieldName("name"));

        Assert.Contains("mapped to the Salesforce field", message);
    }

    [Fact]
    public void Concurrency_tokens_must_be_LastModifiedDate_or_SystemModstamp()
    {
        var message = BuildModelError(b => b.Entity<Account>().Property(a => a.Name).IsConcurrencyToken());

        Assert.Contains("concurrency token 'Account.Name' is not supported", message);
        Assert.Contains("If-Unmodified-Since", message);
    }

    [Fact]
    public void Only_one_external_Id_is_allowed()
    {
        var message = BuildModelError(b =>
        {
            b.Entity<Account>().Property(a => a.Name).IsSalesforceExternalId();
            b.Entity<Account>().Property(a => a.Description).IsSalesforceExternalId();
        });

        Assert.Contains("more than one Salesforce external Id", message);
    }

    [Fact]
    public void The_key_cannot_be_the_external_Id()
    {
        var message = BuildModelError(b => b.Entity<Account>().Property(a => a.Id).IsSalesforceExternalId());

        Assert.Contains("external Id 'Account.Id'", message);
    }

    [Fact]
    public void Unsupported_property_types_fail_while_building_the_model()
    {
        var message = BuildModelError(b => b.Entity<WithUnsupportedType>());

        Assert.Contains("Location", message);
    }

    [Fact]
    public void Supported_model_builds()
    {
        using var context = new ModelContext(b =>
        {
            b.Entity<Account>().Property(a => a.LastModifiedDate).IsConcurrencyToken();
            b.Entity<Contact>().Ignore(c => c.Account);
        });

        var account = context.Model.FindEntityType(typeof(Account))!;
        Assert.True(account.FindProperty(nameof(Account.LastModifiedDate))!.IsConcurrencyToken);
        Assert.Equal(Microsoft.EntityFrameworkCore.Metadata.ValueGenerated.OnAddOrUpdate,
            account.FindProperty(nameof(Account.LastModifiedDate))!.ValueGenerated);
    }

    /// <summary>A context whose model is built from a delegate, with a model cache entry per delegate.</summary>
    private class ModelContext(Action<ModelBuilder> configure) : DbContext
    {
        public Action<ModelBuilder> Configure { get; } = configure;

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
            => optionsBuilder
                .UseSalesforce(Substitute.For<ISalesforceClient>())
                .ReplaceService<IModelCacheKeyFactory, DelegateModelCacheKeyFactory>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) => Configure(modelBuilder);
    }

    private class DelegateModelCacheKeyFactory : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) => (((ModelContext)context).Configure, designTime);
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? Description { get; set; }
        public DateTime LastModifiedDate { get; set; }
    }

    private class PartnerAccount : Account
    {
        public string? PartnerLevel { get; set; }
    }

    private class Contact
    {
        public string Id { get; set; } = null!;
        public string? AccountId { get; set; }
        public Account? Account { get; set; }
    }

    private class Campaign
    {
        public string Id { get; set; } = null!;
        public List<Member> Members { get; set; } = [];
    }

    private class Member
    {
        public string Id { get; set; } = null!;
        public List<Campaign> Campaigns { get; set; } = [];
    }

    private class Address
    {
        public string? Street { get; set; }
    }

    private class Order
    {
        public string Id { get; set; } = null!;
        public Address Address { get; set; } = new();
    }

    private class OrderWithHistory
    {
        public string Id { get; set; } = null!;
        public Address Address { get; set; } = new();
        public List<Address> PreviousAddresses { get; set; } = [];
    }

    private class WithUnsupportedType
    {
        public string Id { get; set; } = null!;
        public System.Numerics.Complex Location { get; set; }
    }
}
