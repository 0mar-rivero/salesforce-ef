using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Salesforce.Client;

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
    public async Task The_property_must_be_binary()
    {
        await using var context = CreateContext();

        await Assert.ThrowsAsync<ArgumentException>(() => context.Files.OpenBinaryAsync("068A", f => f.Title == null ? null : new byte[0]));
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<File> Files => Set<File>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<File>(b =>
            {
                b.ToSalesforceObject("ContentVersion");
                b.Property(f => f.Content).HasSalesforceFieldName("VersionData");
                b.Property(f => f.ContentDocumentId).ValueGeneratedOnAddOrUpdate();
            });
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
