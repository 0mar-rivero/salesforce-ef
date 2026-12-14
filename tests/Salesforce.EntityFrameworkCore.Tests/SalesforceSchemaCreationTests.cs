using System.IO.Compression;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Salesforce.Rest;
using Salesforce.Tooling;

namespace Salesforce.EntityFrameworkCore.Tests;

/// <summary>EnsureSalesforceSchemaAsync: the model's missing custom objects and fields, created by one deployment.</summary>
public class SalesforceSchemaCreationTests
{
    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();
    private readonly FakeTooling _tooling = new();
    private string _organizationType = "Developer Edition";
    private bool _isSandbox;

    public SalesforceSchemaCreationTests()
    {
        _client.ExecuteSoqlAsync(Arg.Is<string>(q => q.Contains("FROM Organization")), Arg.Any<CancellationToken>())
            .Returns(_ => Result($$"""{"totalSize":1,"done":true,"records":[{"Id":"00D000000000001AAA","IsSandbox":{{(_isSandbox ? "true" : "false")}},"OrganizationType":"{{_organizationType}}"}]}"""));
        _tooling.Organization = () => $$"""{"records":[{"Id":"00D000000000001AAA","IsSandbox":{{(_isSandbox ? "true" : "false")}},"OrganizationType":"{{_organizationType}}"}]}""";

        // Account exists, with a few fields; Invoice__c doesn't.
        _client.DescribeAsync("Account", Arg.Any<CancellationToken>()).Returns(JsonSerializer.Deserialize<SalesforceObjectDescription>("""
            {"name":"Account","fields":[{"name":"Id","type":"id"},{"name":"Name","type":"string"}]}
            """)!);
        _client.DescribeAsync("Invoice__c", Arg.Any<CancellationToken>())
            .Returns<SalesforceObjectDescription>(_ => throw new SalesforceApiException(HttpStatusCode.NotFound, [new SalesforceError("NOT_FOUND", "The requested resource does not exist")], null));
    }

    private static SalesforceQueryResult Result(string json) => JsonSerializer.Deserialize<SalesforceQueryResult>(json)!;

    private SchemaContext CreateContext() => new(new DbContextOptionsBuilder<SchemaContext>().UseSalesforce(_client).Options);

    [Fact]
    public async Task Missing_custom_objects_and_fields_are_deployed_with_access_for_the_API_user()
    {
        await using var context = CreateContext();

        var result = await context.Database.EnsureSalesforceSchemaAsync(_tooling);

        Assert.Equal(["Invoice__c"], result.CreatedObjects);
        Assert.Equal(
            ["Account.Erp_Key__c", "Account.Score__c", "Invoice__c.Account__c", "Invoice__c.Amount__c", "Invoice__c.Due_Date__c", "Invoice__c.Location__c",
             "Invoice__c.Notes__c", "Invoice__c.Paid__c", "Invoice__c.Sent_At__c", "Invoice__c.Status__c", "Invoice__c.Tags__c"],
            result.CreatedFields.Order());

        var files = _tooling.Deployed!;
        var package = files["package.xml"];
        Assert.Contains("<members>Invoice__c</members>", package);
        Assert.Contains("<members>Account.Erp_Key__c</members>", package);
        Assert.DoesNotContain("<members>Invoice__c.Amount__c</members>", package); // in the object's file
        Assert.Contains("<members>EFCore_Schema</members>", package);

        var invoice = files["objects/Invoice__c.object"];
        Assert.Contains("<label>Invoice</label>", invoice);
        Assert.Contains("<pluralLabel>Invoices</pluralLabel>", invoice);
        Assert.Contains("<sharingModel>ReadWrite</sharingModel>", invoice);
        Assert.Contains("<fullName>Amount__c</fullName>", invoice);
        Assert.Contains("<precision>16</precision>", invoice);
        Assert.Contains("<type>Checkbox</type>", invoice);
        Assert.Contains("<defaultValue>false</defaultValue>", invoice);
        Assert.Contains("<type>Date</type>", invoice);
        Assert.Contains("<type>DateTime</type>", invoice);
        Assert.Contains("<type>LongTextArea</type>", invoice);
        Assert.Contains("<type>Location</type>", invoice);
        Assert.Contains("<fullName>Sent Out</fullName>", invoice);   // the enum's API value
        Assert.Contains("<type>MultiselectPicklist</type>", invoice);
        Assert.Contains("<referenceTo>Account</referenceTo>", invoice);
        Assert.Contains("<relationshipName>Invoices</relationshipName>", invoice);

        var account = files["objects/Account.object"];
        Assert.Contains("<externalId>true</externalId>", account);
        Assert.Contains("<length>40</length>", account);
        Assert.DoesNotContain("<label>Account</label>", account); // only the new fields

        var permissions = files["permissionsets/EFCore_Schema.permissionset"];
        Assert.Contains("<field>Invoice__c.Amount__c</field>", permissions);
        Assert.Contains("<object>Invoice__c</object>", permissions);
        Assert.True(_tooling.Assigned);

        // What can't be created from the model is reported, not deployed.
        Assert.Contains(result.Skipped, s => s.Member == "Industy" && s.Message.Contains("standard field"));
        Assert.Contains(result.Skipped, s => s.Member == "Total" && s.Message.Contains("formula"));
        Assert.Contains(result.Skipped, s => s.Member == "Labels" && s.Message.Contains("[Flags] enum"));
        Assert.Contains(result.Skipped, s => s.Member == "Body" && s.Message.Contains("binary"));
        Assert.DoesNotContain(result.Skipped, s => s.Member is "CreatedDate" or "Name");
    }

    [Fact]
    public async Task A_production_org_is_refused_before_anything_is_deployed()
    {
        _organizationType = "Enterprise Edition";
        await using var context = CreateContext();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Database.EnsureSalesforceSchemaAsync(_tooling));

        Assert.Contains("production org (Enterprise Edition)", exception.Message);
        Assert.Null(_tooling.Deployed);

        // A sandbox (of any edition) is fine.
        _isSandbox = true;
        await context.Database.EnsureSalesforceSchemaAsync(_tooling, new SalesforceSchemaOptions { CheckOnly = true });
        Assert.NotNull(_tooling.Deployed);
        Assert.False(_tooling.Assigned);
    }

    [Fact]
    public async Task A_tooling_client_of_another_org_is_refused()
    {
        _tooling.Organization = () => """{"records":[{"Id":"00D000000000002AAA","IsSandbox":true,"OrganizationType":"Developer Edition"}]}""";
        await using var context = CreateContext();

        Assert.Contains("another org", (await Assert.ThrowsAsync<InvalidOperationException>(() => context.Database.EnsureSalesforceSchemaAsync(_tooling))).Message);
    }

    [Fact]
    public async Task A_failed_deployment_throws_with_its_problems()
    {
        _tooling.Failure = """{"componentType":"CustomField","fullName":"Invoice__c.Status__c","problem":"Picklist value: Sent Out is invalid"}""";
        await using var context = CreateContext();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Database.EnsureSalesforceSchemaAsync(_tooling));

        Assert.Contains("CustomField Invoice__c.Status__c: Picklist value: Sent Out is invalid", exception.Message);
        Assert.False(_tooling.Assigned);
    }

    private sealed class FakeTooling : ISalesforceToolingClient
    {
        public Func<string> Organization { get; set; } = () => "{}";
        public Dictionary<string, string>? Deployed { get; private set; }
        public string? Failure { get; set; }
        public bool Assigned { get; private set; }

        public Task<JsonElement?> SendDataAsync(HttpMethod method, string path, object? body = null, CancellationToken cancellationToken = default)
        {
            string json;
            if (path.StartsWith("query?q=") && Uri.UnescapeDataString(path).Contains("FROM Organization"))
            {
                json = Organization();
            }
            else if (method == HttpMethod.Post && path == "metadata/deployRequest")
            {
                var content = (MultipartFormDataContent)body!;
                var zip = content.First(c => c.Headers.ContentType?.MediaType == "application/zip").ReadAsStream();
                using var archive = new ZipArchive(zip);
                Deployed = archive.Entries.ToDictionary(e => e.FullName, e => new StreamReader(e.Open()).ReadToEnd());
                json = """{"id":"0Af1"}""";
            }
            else if (path.StartsWith("metadata/deployRequest/"))
            {
                json = Failure == null
                    ? """{"deployResult":{"status":"Succeeded"}}"""
                    : """{"deployResult":{"status":"Failed","details":{"componentFailures":[""" + Failure + "]}}}";
            }
            else if (path.StartsWith("query?q=") && Uri.UnescapeDataString(path).Contains("FROM PermissionSet WHERE"))
            {
                json = """{"records":[{"Id":"0PS1"}]}""";
            }
            else if (path.StartsWith("query?q="))
            {
                json = """{"records":[]}""";
            }
            else if (method == HttpMethod.Post && path == "sobjects/PermissionSetAssignment")
            {
                Assigned = true;
                json = """{"id":"0Pa1"}""";
            }
            else
            {
                throw new InvalidOperationException($"Unexpected {method} {path}");
            }

            return Task.FromResult<JsonElement?>(JsonDocument.Parse(json).RootElement.Clone());
        }

        public Task<string> GetUserIdAsync(CancellationToken cancellationToken = default) => Task.FromResult("005000000000001AAA");
        public Task<IReadOnlyList<JsonElement>> QueryAsync(string soql, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> CreateAsync(string type, object record, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateAsync(string type, string id, object fields, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteAsync(string type, string id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SalesforceAnonymousApexResult> ExecuteAnonymousAsync(string apex, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private class SchemaContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
        public DbSet<Invoice> Invoices => Set<Invoice>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Account>(b =>
            {
                b.Property(a => a.ErpKey).HasSalesforceFieldName("Erp_Key__c").HasMaxLength(40).IsSalesforceExternalId();
                b.Property(a => a.Score).HasSalesforceFieldName("Score__c");
                b.Property(a => a.Total).HasSalesforceFieldName("Total__c").ValueGeneratedOnAddOrUpdate();
            });
            modelBuilder.Entity<Invoice>(b =>
            {
                b.ToSalesforceObject("Invoice__c");
                b.Property(i => i.Amount).HasSalesforceFieldName("Amount__c").HasPrecision(16, 2);
                b.Property(i => i.Paid).HasSalesforceFieldName("Paid__c");
                b.Property(i => i.DueDate).HasSalesforceFieldName("Due_Date__c");
                b.Property(i => i.SentAt).HasSalesforceFieldName("Sent_At__c");
                b.Property(i => i.Status).HasSalesforceFieldName("Status__c");
                b.Property(i => i.Tags).HasSalesforceFieldName("Tags__c");
                b.Property(i => i.Labels).HasSalesforceFieldName("Labels__c");
                b.Property(i => i.Notes).HasSalesforceFieldName("Notes__c").HasMaxLength(1000);
                b.Property(i => i.Body).HasSalesforceFieldName("Body__c");
                b.Property(i => i.AccountId).HasSalesforceFieldName("Account__c");
                b.ComplexProperty(i => i.Location);
                b.HasOne(i => i.Account).WithMany(a => a.Invoices).HasForeignKey(i => i.AccountId);
            });
        }
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? Industy { get; set; }
        public string? ErpKey { get; set; }
        public int? Score { get; set; }
        public decimal? Total { get; set; }
        public List<Invoice> Invoices { get; set; } = [];
    }

    private class Invoice
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public DateTime CreatedDate { get; set; }
        public decimal? Amount { get; set; }
        public bool Paid { get; set; }
        public DateOnly? DueDate { get; set; }
        public DateTime? SentAt { get; set; }
        public InvoiceStatus? Status { get; set; }
        public InvoiceTags Tags { get; set; }
        public string[]? Labels { get; set; }
        public string? Notes { get; set; }
        public byte[]? Body { get; set; }
        public string? AccountId { get; set; }
        public Account? Account { get; set; }
        public SalesforceGeolocation Location { get; set; } = new();
    }

    private enum InvoiceStatus
    {
        Draft,
        [JsonStringEnumMemberName("Sent Out")] Sent
    }

    [Flags]
    private enum InvoiceTags
    {
        None = 0,
        Urgent = 1,
        Disputed = 2
    }
}
