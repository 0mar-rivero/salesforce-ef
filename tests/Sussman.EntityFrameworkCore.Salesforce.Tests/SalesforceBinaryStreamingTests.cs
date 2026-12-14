using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using NSubstitute;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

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
    public async Task A_record_s_binary_content_is_replaced_and_a_tracked_copy_s_token_read_back()
    {
        _client.RetrieveRecordsAsync("Attachment", Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns([System.Text.Json.JsonDocument.Parse("""{"Id":"00PA","LastModifiedDate":"2024-03-01T10:00:00.000+0000"}""").RootElement.Clone()]);
        await using var context = CreateContext();
        var attachment = new Attachment { Id = "00PA", Name = "a.txt", LastModifiedDate = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
        context.Attach(attachment);

        await context.Attachments.UpdateBinaryAsync("00PA", a => a.Body, new MemoryStream([7, 8]), "a.txt");

        await _client.Received(1).UpdateWithBlobAsync("Attachment", "00PA", Arg.Is<IReadOnlyDictionary<string, object?>>(f => f.Count == 0), "Body",
            Arg.Any<Stream>(), "a.txt", Arg.Any<CancellationToken>());
        Assert.Equal(new DateTime(2024, 3, 1, 10, 0, 0, DateTimeKind.Utc), attachment.LastModifiedDate);
        Assert.Equal(attachment.LastModifiedDate, context.Entry(attachment).Property(a => a.LastModifiedDate).OriginalValue);
        Assert.Equal(EntityState.Unchanged, context.Entry(attachment).State);
    }

    [Fact]
    public async Task A_ContentVersion_s_content_can_t_be_replaced()
    {
        await using var context = CreateContext();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Files.UpdateBinaryAsync("068A", f => f.Content, new MemoryStream([1]), "a"));

        Assert.Contains("add a new ContentVersion", error.Message);
        await _client.DidNotReceiveWithAnyArgs().UpdateWithBlobAsync(default!, default!, default!, default!, default!, default!, default);
    }

    private CrmContext CreateMultipartContext(int minimumBytes)
    {
        var created = 0;
        _client.ExecuteCompositeAsync(Arg.Any<IReadOnlyList<SalesforceCompositeSubrequest>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var subrequests = call.Arg<IReadOnlyList<SalesforceCompositeSubrequest>>();
                _composites.Add(subrequests);
                return (IReadOnlyList<SalesforceCompositeSubresponse>)subrequests
                    .Select(r => new SalesforceCompositeSubresponse(r.ReferenceId, r.Method switch { "POST" => 201, "GET" => 200, _ => 204 },
                        r.Method switch
                        {
                            "POST" => System.Text.Json.JsonDocument.Parse($$"""{"id":"001NEW{{created++}}","success":true}""").RootElement.Clone(),
                            "GET" => System.Text.Json.JsonDocument.Parse("""{"LastModifiedDate":"2024-03-01T10:00:00.000+0000"}""").RootElement.Clone(),
                            _ => default
                        }))
                    .ToList();
            });
        _client.CreateWithBlobAsync(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<string>(), Arg.Any<Stream>(),
                Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                using var copy = new MemoryStream();
                call.Arg<Stream>().CopyTo(copy);
                _uploads.Add(("POST", call.ArgAt<string>(0), call.ArgAt<IReadOnlyDictionary<string, object?>>(1), copy.ToArray(), call.ArgAt<string>(4)));
                return "00PNEW" + _uploads.Count;
            });
        _client.UpdateWithBlobAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<string>(), Arg.Any<Stream>(),
                Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                using var copy = new MemoryStream();
                call.Arg<Stream>().CopyTo(copy);
                _uploads.Add(("PATCH", call.ArgAt<string>(0) + "/" + call.ArgAt<string>(1), call.ArgAt<IReadOnlyDictionary<string, object?>>(2), copy.ToArray(), call.ArgAt<string>(5)));
                return Task.CompletedTask;
            });
        _client.RetrieveRecordsAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlyList<System.Text.Json.JsonElement>)call.ArgAt<IReadOnlyList<string>>(1)
                .Select(id => System.Text.Json.JsonDocument.Parse($$"""{"Id":"{{id}}","LastModifiedDate":"2024-03-01T10:00:00.000+0000"}""").RootElement.Clone())
                .ToList());
        return new CrmContext(new DbContextOptionsBuilder<CrmContext>()
            .UseSalesforce(_client, o => o.UseMultipartUploadsForBinaryContent(minimumBytes))
            .Options);
    }

    private readonly List<IReadOnlyList<SalesforceCompositeSubrequest>> _composites = [];
    private readonly List<(string Method, string Target, IReadOnlyDictionary<string, object?> Fields, byte[] Content, string FileName)> _uploads = [];

    [Fact]
    public async Task With_multipart_uploads_large_binary_content_is_saved_as_a_file_after_its_parent()
    {
        await using var context = CreateMultipartContext(minimumBytes: 4);
        var account = new Account();
        var large = new Attachment { Name = "large.bin", Parent = account, Body = [1, 2, 3, 4, 5] };
        var small = new Attachment { Name = "small.bin", Parent = account, Body = [9] };
        context.AddRange(large, small);

        Assert.Equal(3, await context.SaveChangesAsync());

        // In order: the parent in a composite request, the large file as a file with its new Id, then the small one as base64.
        Assert.Equal([["sobjects/Account"], ["sobjects/Attachment"]], _composites.Select(c => c.Where(r => r.Method == "POST").Select(r => r.Url).ToArray()));
        var upload = Assert.Single(_uploads);
        Assert.Equal(("POST", "Attachment", "large.bin"), (upload.Method, upload.Target, upload.FileName));
        Assert.Equal([1, 2, 3, 4, 5], upload.Content);
        Assert.Equal(account.Id, upload.Fields["ParentId"]);
        Assert.False(upload.Fields.ContainsKey("Body"));
        Assert.Equal("00PNEW1", large.Id);
        Assert.Equal(new DateTime(2024, 3, 1, 10, 0, 0, DateTimeKind.Utc), large.LastModifiedDate);
        Assert.All(new object[] { account, large, small }, e => Assert.Equal(EntityState.Unchanged, context.Entry(e).State));
    }

    [Fact]
    public async Task With_multipart_uploads_new_content_of_a_record_is_sent_as_a_file_with_its_changes()
    {
        await using var context = CreateMultipartContext(minimumBytes: 1);
        var attachment = new Attachment { Id = "00PA", Name = "a.txt", ParentId = "001A" };
        context.Attach(attachment);

        attachment.Name = "b.txt";
        attachment.Body = [4, 2];
        await context.SaveChangesAsync();

        var upload = Assert.Single(_uploads);
        Assert.Equal(("PATCH", "Attachment/00PA", "b.txt"), (upload.Method, upload.Target, upload.FileName));
        Assert.Equal(new Dictionary<string, object?> { ["Name"] = "b.txt" }, upload.Fields);
        Assert.Empty(_composites);

        // Without new content, the change is a plain update.
        attachment.Name = "c.txt";
        await context.SaveChangesAsync();
        Assert.Single(_uploads);
        Assert.Single(_composites);
    }

    [Fact]
    public async Task With_multipart_uploads_content_the_model_doesn_t_write_isn_t_uploaded()
    {
        await using var context = CreateMultipartContext(minimumBytes: 1);
        var file = new File { Id = "068A", Title = "Q3" };
        context.Attach(file);

        // VersionData isn't updatable: only the title is saved, as without multipart uploads.
        file.Title = "Q3 final";
        file.Content = [1, 2, 3];
        await context.SaveChangesAsync();

        Assert.Empty(_uploads);
        var patch = Assert.Single(Assert.Single(_composites), r => r.Method == "PATCH");
        Assert.Equal(["Title"], ((Dictionary<string, object?>)patch.Body!).Keys);
    }

    [Fact]
    public void Multipart_uploads_need_a_positive_size()
        => Assert.Throws<ArgumentOutOfRangeException>(() =>
            new DbContextOptionsBuilder<CrmContext>().UseSalesforce(_client, o => o.UseMultipartUploadsForBinaryContent(0)));

    [Fact]
    public async Task A_failed_read_back_after_a_replaced_content_doesn_t_fail_it()
    {
        _client.RetrieveRecordsAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<System.Text.Json.JsonElement>>(_ => throw new HttpRequestException("connection reset"));
        await using var context = CreateContext();
        var attachment = new Attachment { Id = "00PA000000000AAAAA", Name = "a.txt", Body = [1] };
        context.Attach(attachment);

        // The 15-character Id finds the tracked copy (by its 18-character one): its stale content is dropped.
        await context.Attachments.UpdateBinaryAsync("00PA000000000AA", a => a.Body, new MemoryStream([7]), "a.txt");

        Assert.Null(attachment.Body);
        Assert.Equal(EntityState.Unchanged, context.Entry(attachment).State);
    }

    [Fact]
    public async Task Unsaved_content_of_the_tracked_copy_is_rejected_before_uploading()
    {
        await using var context = CreateContext();
        var attachment = new Attachment { Id = "00PA", Name = "a.txt" };
        context.Attach(attachment);
        attachment.Body = [1];

        Assert.Contains("unsaved changes to 'Body'", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            context.Attachments.UpdateBinaryAsync("00PA", a => a.Body, new MemoryStream([7]), "a.txt"))).Message);
        await _client.DidNotReceiveWithAnyArgs().UpdateWithBlobAsync(default!, default!, default!, default!, default!, default!, default);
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
                b.Property(f => f.Content).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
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
        public DateTime LastModifiedDate { get; set; }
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
