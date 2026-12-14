using System.Text;
using Microsoft.EntityFrameworkCore;
using Sussman.EntityFrameworkCore.Salesforce.Testing;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>Files on records: uploaded, listed, opened and deleted (here against an in-memory org, which links them as Salesforce does).</summary>
public class SalesforceFileTests
{
    private readonly InMemorySalesforceOrg _org = new();

    private CrmContext CreateContext() => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforceInMemory(_org).Options);

    [Fact]
    public async Task Files_are_shared_with_a_record_listed_and_opened()
    {
        await using var context = CreateContext();
        var account = new Account { Name = "Acme" };
        var other = new Account { Name = "Other" };
        context.Accounts.AddRange(account, other);
        await context.SaveChangesAsync();

        var contract = await context.AddFileAsync(account, "Contract.PDF", new MemoryStream("contract"u8.ToArray()));
        var notes = await context.AddFileAsync(account, "notes.txt", new MemoryStream("some notes"u8.ToArray()), title: "Meeting notes");
        await context.AddFileAsync(other, "elsewhere.txt", new MemoryStream("x"u8.ToArray()));

        Assert.Equal(("Contract", "pdf", 8L), (contract.Title, contract.FileExtension, contract.ContentSize));
        Assert.StartsWith("069", contract.ContentDocumentId);
        Assert.StartsWith("068", contract.LatestVersionId);

        var files = await context.GetFilesAsync(account);
        Assert.Equal(["Contract", "Meeting notes"], files.Select(f => f.Title));
        Assert.Equal(contract, files[0]);

        await using (var stream = await context.OpenFileAsync(files[1]))
        {
            Assert.Equal("some notes", await new StreamReader(stream, Encoding.UTF8).ReadToEndAsync());
        }

        await context.DeleteFileAsync(notes);
        Assert.Equal([contract.ContentDocumentId], (await context.GetFilesAsync(account)).Select(f => f.ContentDocumentId));
    }

    [Fact]
    public async Task Unsaved_entities_have_no_files()
    {
        await using var context = CreateContext();
        var account = context.Accounts.Add(new Account { Name = "New" }).Entity;

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => context.AddFileAsync(account, "a.txt", new MemoryStream()));
        Assert.Contains("call SaveChanges first", exception.Message);
        await Assert.ThrowsAsync<ArgumentException>(() => context.GetFilesAsync("not an entity"));
    }

    [Fact]
    public async Task The_in_memory_org_keeps_files_as_Salesforce_does()
    {
        var accountId = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Acme" });
        await using var context = CreateContext();
        var account = await context.Accounts.SingleAsync();

        // Seeded without a title: the file name's, or the whole name when it's only an extension.
        _org.Add("ContentVersion", new Dictionary<string, object?> { ["PathOnClient"] = "seeded.pdf", ["VersionData"] = "AAEC", ["FirstPublishLocationId"] = accountId });
        var env = await context.AddFileAsync(account, ".env", new MemoryStream("x"u8.ToArray()));
        Assert.Equal(["seeded", ".env"], (await context.GetFilesAsync(account)).Select(f => f.Title));

        // A new version of a file is its latest; one of an unknown document fails, as in Salesforce.
        var client = context.Database.GetSalesforceClient();
        var second = await client.CreateWithBlobAsync("ContentVersion",
            new Dictionary<string, object?> { ["ContentDocumentId"] = env.ContentDocumentId, ["PathOnClient"] = ".env" }, "VersionData", new MemoryStream("xyz"u8.ToArray()), ".env");
        var latest = (await context.GetFilesAsync(account)).Single(f => f.ContentDocumentId == env.ContentDocumentId);
        Assert.Equal((second, 3L), (latest.LatestVersionId, latest.ContentSize));
        await Assert.ThrowsAsync<Sussman.Salesforce.SalesforceApiException>(() => client.CreateWithBlobAsync("ContentVersion",
            new Dictionary<string, object?> { ["ContentDocumentId"] = accountId, ["PathOnClient"] = "a.txt" }, "VersionData", new MemoryStream(), "a.txt"));
        await Assert.ThrowsAsync<Sussman.Salesforce.SalesforceApiException>(() => client.DeleteAsync("ContentVersion", second));

        // A deleted record's links go with it.
        context.Accounts.Remove(account);
        await context.SaveChangesAsync();
        Assert.Empty(_org.Records("ContentDocumentLink"));
    }

    [Fact]
    public async Task Entities_keyed_by_something_else_have_no_files()
    {
        await using var context = CreateContext();
        var product = new Product { Code = "EXT0000000000001" };
        context.Attach(product);

        var exception = await Assert.ThrowsAsync<ArgumentException>(() => context.GetFilesAsync(product));
        Assert.Contains("has no Id key", exception.Message);
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Product>(b =>
            {
                b.ToSalesforceObject("Product2");
                b.HasKey(p => p.Code);
                b.Property(p => p.Code).HasSalesforceFieldName("ProductCode");
            });
    }

    private class Product
    {
        public string Code { get; set; } = null!;
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
    }
}
