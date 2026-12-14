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
        Assert.Equal(contract with { CreatedDate = files[0].CreatedDate }, files[0]);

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

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
    }
}
