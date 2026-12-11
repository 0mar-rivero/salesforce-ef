using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Salesforce.Bulk;
using Salesforce.Rest;

namespace Salesforce.EntityFrameworkCore.Tests;

/// <summary>DbSet.OpenBinaryAsync and DbSet.AddWithBinaryAsync.</summary>
public class SalesforceBinaryStreamingTests
{
    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();

    private CrmContext CreateContext() => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(_client).Options);

    [Fact]
    public async Task Binary_fields_open_as_streams_by_object_and_field_name()
    {
        _client.OpenBlobAsync("ContentVersion", "068A", "VersionData", Arg.Any<CancellationToken>()).Returns(new MemoryStream([1, 2, 3]));
        await using var context = CreateContext();

        await using var stream = await context.Files.OpenBinaryAsync("068A", f => f.Content);

        Assert.Equal(3, stream.Length);
    }

    [Fact]
    public async Task Records_are_inserted_with_streamed_content_and_tracked_as_unchanged()
    {
        IReadOnlyDictionary<string, object?>? sent = null;
        _client.CreateWithBlobAsync("ContentVersion", Arg.Do<IReadOnlyDictionary<string, object?>>(f => sent = f), "VersionData",
                Arg.Any<Stream>(), "q3.pdf", Arg.Any<CancellationToken>())
            .Returns("068NEW");
        await using var context = CreateContext();
        var file = new File { Title = "Q3", PathOnClient = "q3.pdf", ContentDocumentId = "069X" };

        var entry = await context.Files.AddWithBinaryAsync(file, f => f.Content, new MemoryStream([1, 2]), "q3.pdf");

        Assert.Equal(new Dictionary<string, object?> { ["Title"] = "Q3", ["PathOnClient"] = "q3.pdf" }, sent);
        Assert.Equal("068NEW", file.Id);
        Assert.Equal(EntityState.Unchanged, entry.State);
        Assert.Null(file.Content);
    }

    [Fact]
    public async Task Foreign_keys_come_from_tracked_parents_and_unsaved_parents_are_rejected()
    {
        IReadOnlyDictionary<string, object?>? sent = null;
        _client.CreateWithBlobAsync("Attachment", Arg.Do<IReadOnlyDictionary<string, object?>>(f => sent = f), "Body",
                Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns("00PNEW");
        await using var context = CreateContext();
        var account = new Account { Id = "001A" };
        context.Attach(account);

        var entry = await context.Attachments.AddWithBinaryAsync(new Attachment { Name = "a.txt", Parent = account }, a => a.Body, new MemoryStream([1]), "a.txt");

        Assert.Equal("001A", sent!["ParentId"]);
        Assert.Equal(EntityState.Unchanged, entry.State);

        var unsaved = new Attachment { Name = "b.txt", Parent = new Account() };
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            context.Attachments.AddWithBinaryAsync(unsaved, a => a.Body, new MemoryStream([1]), "b.txt"));
        Assert.Contains("isn't saved yet", exception.Message);
        Assert.Equal(EntityState.Detached, context.Entry(unsaved).State);
        await _client.Received(1).CreateWithBlobAsync(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<string>(),
            Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Tracked_entities_or_entities_with_an_Id_are_rejected_before_anything_is_created()
    {
        await using var context = CreateContext();
        var tracked = new File { Title = "x" };
        context.Add(tracked);

        await Assert.ThrowsAsync<InvalidOperationException>(() => context.Files.AddWithBinaryAsync(tracked, f => f.Content, new MemoryStream([1]), "x"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            context.Files.AddWithBinaryAsync(new File { Id = "068OLD" }, f => f.Content, new MemoryStream([1]), "x"));
        await _client.DidNotReceiveWithAnyArgs().CreateWithBlobAsync(default!, default!, default!, default!, default!, default);
    }

    [Fact]
    public async Task The_property_must_be_binary()
    {
        await using var context = CreateContext();

        await Assert.ThrowsAsync<ArgumentException>(() => context.Files.OpenBinaryAsync("068A", f => f.Title == null ? null : new byte[0]));
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<File> Files => Set<File>();
        public DbSet<Attachment> Attachments => Set<Attachment>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<File>(b =>
            {
                b.ToSalesforceObject("ContentVersion");
                b.Property(f => f.Content).HasSalesforceFieldName("VersionData");
                b.Property(f => f.ContentDocumentId).ValueGeneratedOnAddOrUpdate();
            });
    }

    private class Account
    {
        public string Id { get; set; } = null!;
    }

    private class Attachment
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public byte[]? Body { get; set; }
        public string? ParentId { get; set; }
        public Account? Parent { get; set; }
    }

    private class File
    {
        public string Id { get; set; } = null!;
        public string? Title { get; set; }
        public string? PathOnClient { get; set; }
        public byte[]? Content { get; set; }
        public string? ContentDocumentId { get; set; }
    }
}
