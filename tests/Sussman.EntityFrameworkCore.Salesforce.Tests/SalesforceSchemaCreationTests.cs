using System.IO.Compression;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.Salesforce.Rest;
using Sussman.Salesforce.Tooling;
using Sussman.Salesforce;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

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
            ["Account.Erp_Key__c", "Account.Score__c", "Invoice__c.Account__c", "Invoice__c.Amount__c", "Invoice__c.Bill_To__c", "Invoice__c.Due_Date__c",
             "Invoice__c.Location__c", "Invoice__c.Notes__c", "Invoice__c.Paid__c", "Invoice__c.Priority__c", "Invoice__c.Rate__c", "Invoice__c.Ratio__c",
             "Invoice__c.Ref__c", "Invoice__c.Sent_At__c", "Invoice__c.Ship_To__c", "Invoice__c.Stage__c", "Invoice__c.Status__c", "Invoice__c.Tags__c"],
            result.CreatedFields.Order());

        var files = _tooling.Deployed!;
        var package = files["package.xml"];
        Assert.Contains("<members>Invoice__c</members>", package);
        Assert.Contains("<members>Account.Erp_Key__c</members>", package);
        Assert.DoesNotContain("<members>Invoice__c.Amount__c</members>", package); // in the object's file
        Assert.DoesNotContain("PermissionSet", package);   // granted through the data API: other grants stay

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

        Assert.Contains("FieldPermissions Invoice__c.Amount__c", _tooling.Grants);
        Assert.Contains("FieldPermissions Account.Erp_Key__c", _tooling.Grants);
        Assert.Contains("ObjectPermissions Invoice__c", _tooling.Grants);
        Assert.True(_tooling.Assigned);

        // What can't be created from the model is reported, not deployed.
        Assert.Contains(result.Skipped, s => s.Member == "Industy" && s.Message.Contains("standard field"));
        Assert.Contains(result.Skipped, s => s.Member == "Total" && s.Message.Contains("formula"));
        Assert.Contains(result.Skipped, s => s.Member == "Labels" && s.Message.Contains("[Flags] enum"));
        Assert.Contains(result.Skipped, s => s.Member == "Body" && s.Message.Contains("binary"));
        Assert.DoesNotContain(result.Skipped, s => s.Member is "CreatedDate" or "Name");

        // A field that exists but the API user can't see isn't deployed again (that would overwrite it).
        Assert.Contains(result.Skipped, s => s.Member == "Hidden" && s.Message.Contains("can't see it"));
        Assert.DoesNotContain("Hidden__c", account);

        // Numbers get a valid precision and scale; an external Id stays one; an enum stored as a number is a number.
        Assert.Contains("<fullName>Rate__c</fullName><label>Rate</label><precision>18</precision><required>false</required><scale>17</scale><type>Number</type>", Squash(invoice));
        Assert.Contains("<fullName>Ratio__c</fullName><label>Ratio</label><precision>1</precision><required>false</required><scale>0</scale><type>Number</type>", Squash(invoice));
        // An enum marked as a text field (IsSalesforcePicklist(false)) is one.
        Assert.Contains("<fullName>Stage__c</fullName><label>Stage</label><length>255</length><required>false</required><type>Text</type>", Squash(invoice));
        Assert.Contains("<fullName>Ref__c</fullName><externalId>true</externalId>", Squash(invoice));
        Assert.Contains("<fullName>Priority__c</fullName><label>Priority</label><precision>18</precision><required>false</required><scale>0</scale><type>Number</type>", Squash(invoice));

        // Lookups to the same parent without a navigation get unique relationship names.
        Assert.Contains("<relationshipName>BillToInvoices</relationshipName>", invoice);
        Assert.Contains("<relationshipName>ShipToInvoices</relationshipName>", invoice);
    }

    [Fact]
    public async Task An_object_that_exists_but_isn_t_accessible_isn_t_deployed()
    {
        _client.DescribeAsync("Invoice__c", Arg.Any<CancellationToken>())
            .Returns<SalesforceObjectDescription>(_ => throw new SalesforceApiException(HttpStatusCode.NotFound, [new SalesforceError("NOT_FOUND", "x")], null));
        _tooling.ExistingObjects.Add("Invoice__c");
        await using var context = CreateContext();

        var result = await context.Database.EnsureSalesforceSchemaAsync(_tooling);

        Assert.Empty(result.CreatedObjects);
        Assert.Contains(result.Skipped, s => s.EntityType.EndsWith("Invoice") && s.Message.Contains("can't access it"));
        Assert.DoesNotContain("objects/Invoice__c.object", _tooling.Deployed!.Keys);
    }

    private static string Squash(string xml) => System.Text.RegularExpressions.Regex.Replace(xml, @">\s+<", "><");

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
        public List<string> Grants { get; } = [];
        public HashSet<string> ExistingObjects { get; } = new(StringComparer.OrdinalIgnoreCase) { "Account" };

        public Task<SalesforceRetrieveResult> RetrieveMetadataAsync(
            IReadOnlyList<SalesforceMetadataComponent> components, SalesforceRetrieveOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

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
            else if (method == HttpMethod.Post && path is "sobjects/FieldPermissions" or "sobjects/ObjectPermissions")
            {
                var record = (Dictionary<string, object>)body!;
                Grants.Add(path == "sobjects/FieldPermissions" ? $"FieldPermissions {record["Field"]}" : $"ObjectPermissions {record["SobjectType"]}");
                json = """{"id":"01k1"}""";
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
        public Task<IReadOnlyList<JsonElement>> QueryAsync(string soql, CancellationToken cancellationToken = default)
        {
            var name = System.Text.RegularExpressions.Regex.Match(soql, "= '([^']+)'").Groups[1].Value;
            IReadOnlyList<JsonElement> records = !ExistingObjects.Contains(name) ? []
                : soql.Contains("FROM EntityDefinition") ? [Element($$"""{"QualifiedApiName":"{{name}}"}""")]
                : name == "Account" ? new[] { "Id", "Name", "Hidden__c" }.Select(f => Element($$"""{"QualifiedApiName":"{{f}}"}""")).ToList()
                : [];
            return Task.FromResult(records);

            static JsonElement Element(string json) => JsonDocument.Parse(json).RootElement.Clone();
        }
        public Task<string> CreateAsync(string type, IReadOnlyDictionary<string, object?> record, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateAsync(string type, string id, IReadOnlyDictionary<string, object?> fields, CancellationToken cancellationToken = default) => throw new NotSupportedException();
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
                b.Property(a => a.Hidden).HasSalesforceFieldName("Hidden__c");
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
                b.Property(i => i.Rate).HasSalesforceFieldName("Rate__c").HasPrecision(30, 20);
                b.Property(i => i.Ratio).HasSalesforceFieldName("Ratio__c").HasPrecision(1);
                b.Property(i => i.Ref).HasSalesforceFieldName("Ref__c").IsSalesforceExternalId();
                b.Property(i => i.Priority).HasSalesforceFieldName("Priority__c").HasConversion<int>();
                b.Property(i => i.Stage).HasSalesforceFieldName("Stage__c").IsSalesforcePicklist(false);
                b.Property(i => i.BillToId).HasSalesforceFieldName("Bill_To__c");
                b.Property(i => i.ShipToId).HasSalesforceFieldName("Ship_To__c");
                b.HasOne<Account>().WithMany().HasForeignKey(i => i.BillToId);
                b.HasOne<Account>().WithMany().HasForeignKey(i => i.ShipToId);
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
        public string? Hidden { get; set; }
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
        public decimal? Rate { get; set; }
        public decimal? Ratio { get; set; }
        public decimal? Ref { get; set; }
        public InvoiceStatus? Priority { get; set; }
        public InvoiceStatus? Stage { get; set; }
        public string? BillToId { get; set; }
        public string? ShipToId { get; set; }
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
