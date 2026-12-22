using System.Globalization;
using System.Text.Json;

namespace Sussman.Salesforce.Rest;

/// <summary>
/// A file (Salesforce Files: a ContentDocument and its versions) shared with a record, as
/// <see cref="SalesforceFileExtensions.GetFilesAsync"/> lists it.
/// </summary>
public sealed record SalesforceFile
{
    /// <summary>The file's Id (<c>069...</c>): its versions' document.</summary>
    public required string ContentDocumentId { get; init; }

    /// <summary>The Id of its latest version (<c>068...</c>, a ContentVersion), whose content <see cref="SalesforceFileExtensions.OpenFileAsync"/> opens.</summary>
    public required string LatestVersionId { get; init; }

    /// <summary>The file's title (its name without the extension, unless given).</summary>
    public string? Title { get; init; }

    /// <summary>E.g. <c>pdf</c>.</summary>
    public string? FileExtension { get; init; }

    /// <summary>Its latest version's size, in bytes.</summary>
    public long ContentSize { get; init; }

    /// <summary>When the file was first uploaded.</summary>
    public DateTimeOffset CreatedDate { get; init; }
}

/// <summary>
/// Files on records (Salesforce Files): upload one shared with a record, list a record's files, open and delete them.
/// </summary>
public static class SalesforceFileExtensions
{
    /// <summary>
    /// Uploads a file shared with the record <paramref name="recordId"/> (it shows in the record's Files): a ContentVersion
    /// sent as a multipart request (up to 2 GB), whose document Salesforce links to the record
    /// (<c>FirstPublishLocationId</c>). The title is the file name without its extension by default.
    /// </summary>
    public static async Task<SalesforceFile> AddFileAsync(
        this ISalesforceClient client,
        string recordId,
        string fileName,
        Stream content,
        string? title = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        CheckId(recordId, nameof(recordId));
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(content);

        var fields = new Dictionary<string, object?>
        {
            // A name that's only an extension (".env") is its own title.
            ["Title"] = title ?? (Path.GetFileNameWithoutExtension(fileName) is { Length: > 0 } name ? name : fileName),
            ["PathOnClient"] = fileName,
            ["FirstPublishLocationId"] = recordId
        };
        var versionId = await client.CreateWithBlobAsync("ContentVersion", fields, "VersionData", content, fileName, cancellationToken).ConfigureAwait(false);

        var version = (await client.RetrieveRecordsAsync(
                "ContentVersion", [versionId], ["Id", "ContentDocumentId", "Title", "FileExtension", "ContentSize", "CreatedDate"], cancellationToken)
            .ConfigureAwait(false)).FirstOrDefault();
        if (version.ValueKind != JsonValueKind.Object || String(version, "ContentDocumentId") is not { } documentId)
        {
            throw new InvalidOperationException($"The file was uploaded (ContentVersion '{versionId}'), but Salesforce didn't return its document.");
        }

        return new SalesforceFile
        {
            ContentDocumentId = documentId,
            LatestVersionId = versionId,
            Title = String(version, "Title"),
            FileExtension = String(version, "FileExtension"),
            ContentSize = Long(version, "ContentSize"),
            CreatedDate = Date(version, "CreatedDate")
        };
    }

    /// <summary>
    /// The files shared with the record <paramref name="recordId"/> (its <c>ContentDocumentLink</c>s), oldest first.
    /// </summary>
    public static async Task<IReadOnlyList<SalesforceFile>> GetFilesAsync(this ISalesforceClient client, string recordId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        CheckId(recordId, nameof(recordId));

        var files = new List<SalesforceFile>();
        var result = await client.ExecuteSoqlAsync(FilesQuery(recordId), cancellationToken).ConfigureAwait(false);
        while (true)
        {
            foreach (var link in result.Records)
            {
                if (link.TryGetProperty("ContentDocument", out var document) && document.ValueKind == JsonValueKind.Object
                    && String(link, "ContentDocumentId") is { } documentId
                    && String(document, "LatestPublishedVersionId") is { } versionId)
                {
                    files.Add(new SalesforceFile
                    {
                        ContentDocumentId = documentId,
                        LatestVersionId = versionId,
                        Title = String(document, "Title"),
                        FileExtension = String(document, "FileExtension"),
                        ContentSize = Long(document, "ContentSize"),
                        CreatedDate = Date(document, "CreatedDate")
                    });
                }
            }

            if (result.Done || result.NextRecordsUrl is not { } next)
            {
                return files;
            }

            result = await client.GetNextRecordsAsync(next, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Opens a file's latest content as a stream, without loading it into memory. Dispose it to release the connection.</summary>
    public static Task<Stream> OpenFileAsync(this ISalesforceClient client, SalesforceFile file, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(file);
        return client.OpenBlobAsync("ContentVersion", file.LatestVersionId, "VersionData", cancellationToken);
    }

    /// <summary>Deletes a file (its document, with every version and the links to records), to the Recycle Bin.</summary>
    public static Task DeleteFileAsync(this ISalesforceClient client, SalesforceFile file, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(file);
        return client.DeleteAsync("ContentDocument", file.ContentDocumentId, cancellationToken);
    }

    /// <summary>The query listing a record's files (Sussman.EntityFrameworkCore.Salesforce.Testing's in-memory org matches it).</summary>
    internal static string FilesQuery(string recordId)
        => "SELECT ContentDocumentId, ContentDocument.Title, ContentDocument.FileExtension, ContentDocument.ContentSize, "
           + "ContentDocument.LatestPublishedVersionId, ContentDocument.CreatedDate FROM ContentDocumentLink "
           + $"WHERE LinkedEntityId = '{recordId}' ORDER BY ContentDocument.CreatedDate, ContentDocumentId";

    // Ids only: they're put into SOQL.
    private static void CheckId(string id, string parameter)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id, parameter);
        if (id.Length is not (15 or 18) || !id.All(char.IsAsciiLetterOrDigit))
        {
            throw new ArgumentException($"'{id}' isn't a Salesforce record Id (15 or 18 letters and digits).", parameter);
        }
    }

    private static string? String(JsonElement record, string name)
        => record.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long Long(JsonElement record, string name)
        => record.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt64() : 0;

    private static DateTimeOffset Date(JsonElement record, string name)
        => String(record, name) is { } text
           && DateTimeOffset.TryParse(text.Replace("+0000", "Z", StringComparison.Ordinal), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
            ? date
            : default;
}
