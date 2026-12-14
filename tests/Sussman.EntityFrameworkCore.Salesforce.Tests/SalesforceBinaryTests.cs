using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>Binary (base64) fields such as ContentVersion.VersionData map to byte[].</summary>
public class SalesforceBinaryTests
{
    private const string BlobUrl = "/services/data/v67.0/sobjects/ContentVersion/068A/VersionData";

    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();
    private readonly List<IReadOnlyList<SalesforceCompositeSubrequest>> _calls = [];

    public SalesforceBinaryTests()
    {
        _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(JsonSerializer.Deserialize<SalesforceQueryResult>($$"""
                {"totalSize":2,"done":true,"records":[
                  {"Id":"068A","Title":"Report","VersionData":"{{BlobUrl}}"},
                  {"Id":"068B","Title":"Empty","VersionData":null}]}
                """)!);
        _client.DownloadBlobAsync(BlobUrl, Arg.Any<CancellationToken>()).Returns([1, 2, 3]);
        _client.ExecuteCompositeAsync(Arg.Any<IReadOnlyList<SalesforceCompositeSubrequest>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var subrequests = call.Arg<IReadOnlyList<SalesforceCompositeSubrequest>>();
                _calls.Add(subrequests);
                return (IReadOnlyList<SalesforceCompositeSubresponse>)subrequests
                    .Select(r => new SalesforceCompositeSubresponse(r.ReferenceId, r.Method == "POST" ? 201 : 204,
                        JsonDocument.Parse(r.Method == "POST" ? """{"id":"068NEW","success":true}""" : "null").RootElement.Clone()))
                    .ToList();
            });
    }

    private FilesContext CreateContext() => new(new DbContextOptionsBuilder<FilesContext>().UseSalesforce(_client).Options);

    [Fact]
    public async Task Queries_download_the_content()
    {
        await using var context = CreateContext();

        var versions = await context.ContentVersions.OrderBy(v => v.Id).ToListAsync();

        Assert.Equal([1, 2, 3], versions[0].VersionData);
        Assert.Null(versions[1].VersionData);
        await _client.Received(1).DownloadBlobAsync(BlobUrl, Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Projections_download_the_content_too()
    {
        using var context = CreateContext();

        var data = context.ContentVersions.Select(v => v.VersionData).ToList();

        Assert.Equal([1, 2, 3], data[0]);
    }

    [Fact]
    public async Task Inserts_send_base64()
    {
        await using var context = CreateContext();
        context.ContentVersions.Add(new ContentVersion { Title = "Notes", PathOnClient = "notes.txt", VersionData = "hi"u8.ToArray() });

        await context.SaveChangesAsync();

        var body = (Dictionary<string, object?>)_calls.Single()[0].Body!;
        Assert.Equal("aGk=", body["VersionData"]);
    }

    [Fact]
    public async Task Changing_the_content_in_place_is_detected()
    {
        await using var context = CreateContext();
        var version = (await context.ContentVersions.ToListAsync())[0];

        version.VersionData![0] = 9;
        await context.SaveChangesAsync();

        var patch = _calls.Single()[0];
        Assert.Equal("PATCH", patch.Method);
        Assert.Equal(new Dictionary<string, object?> { ["VersionData"] = Convert.ToBase64String([9, 2, 3]) }, (Dictionary<string, object?>)patch.Body!);
    }

    [Fact]
    public void Filtering_or_ordering_by_binary_content_fails_clearly()
    {
        using var context = CreateContext();

        Assert.Contains("SOQL can't filter by the binary field 'VersionData'",
            Assert.Throws<InvalidOperationException>(() => context.ContentVersions.Where(v => v.VersionData == null).ToList()).Message);
        Assert.Contains("SOQL can't order by the binary field 'VersionData'",
            Assert.Throws<InvalidOperationException>(() => context.ContentVersions.OrderBy(v => v.VersionData).ToList()).Message);
    }

    private class FilesContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<ContentVersion> ContentVersions => Set<ContentVersion>();
    }

    private class ContentVersion
    {
        public string Id { get; set; } = null!;
        public string? Title { get; set; }
        public string? PathOnClient { get; set; }
        public byte[]? VersionData { get; set; }
    }
}
