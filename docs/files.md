# Binary fields and files

## Binary fields

Binary (base64) fields such as `ContentVersion.VersionData` or `Attachment.Body` map to `byte[]`. Queries return them as a link to the content, so the provider downloads each non-null value: one extra request per record, so select them only when needed (e.g. project the other fields for lists). Inserts and updates send the content as base64 in the composite request, which limits it to what a JSON request can carry (Salesforce documents about 37 MB for `ContentVersion`). SOQL can't filter or sort by binary fields.

For large files, stream the content instead of loading it into memory:

```csharp
// Upload: a multipart insert (up to 2 GB), sent right away; the entity is then tracked with its new Id.
await using var file = File.OpenRead("q3-report.pdf");
var version = new ContentVersion { Title = "Q3 report", PathOnClient = "q3-report.pdf" };
await context.ContentVersions.AddWithBinaryAsync(version, v => v.VersionData, file, "q3-report.pdf");

// Download: query the other fields without the binary property, then open the content as a stream.
await using var content = await context.ContentVersions.OpenBinaryAsync(version.Id, v => v.VersionData);
await content.CopyToAsync(destination);
```

Reading the stream throws an `IOException` when the connection breaks off, and a `TimeoutException` when nothing arrives for `Resilience.AttemptTimeout` (2 minutes): what was read so far isn't the whole file.

`AddWithBinaryAsync` creates the record immediately, not in `SaveChanges`; the binary property stays null, and store-generated fields (such as `ContentDocumentId`) aren't read back, so query them if needed. A streamed upload is sent once: it isn't retried, even after an expired session (the next request gets a new token). The stream stays open (it's the caller's), the entity must be new and untracked, and parents must already be saved. Uploads use `Resilience.UploadTimeout` (1 hour) instead of the per-request timeouts.

`UpdateBinaryAsync` replaces an existing record's content the same way, e.g. `await context.Attachments.UpdateBinaryAsync(id, a => a.Body, file, "q3.pdf")`; if the record is tracked, its store-generated values (a `LastModifiedDate` concurrency token) are read back. A ContentVersion's content can't be replaced (Salesforce refuses it): add a new ContentVersion with its `ContentDocumentId` instead.

To send `byte[]` content set in `SaveChanges` as files too (a third smaller than base64, and not limited to what fits in a JSON request), turn on multipart uploads: content of at least that many bytes goes in a request of its own, where the save would have sent it (before the children that reference it, after its parents), and so does new content of a saved record:

```csharp
options.UseSalesforce(config, o => o.UseMultipartUploadsForBinaryContent(minimumBytes: 1024 * 1024));
```

Such a save isn't atomic as a whole, since each file is a request of its own. Records with more than one binary property set, upserts, replaced records and concurrency-checked updates stay in composite requests.

## Files on records

Share a file with a record (it shows in the record's Files), then list, open or delete a record's files:

```csharp
await using (var pdf = File.OpenRead("contract.pdf"))
    await context.AddFileAsync(account, "contract.pdf", pdf);          // a ContentVersion, linked to the account

foreach (var file in await context.GetFilesAsync(account))           // Title, FileExtension, ContentSize, CreatedDate
{
    await using var content = await context.OpenFileAsync(file);     // streamed, not loaded into memory
    // ...
}
```

- **Uploading:** files go as multipart requests (up to 2 GB). The entity must be saved first, since it needs its Salesforce Id.
- **Deleting:** `DeleteFileAsync(file)` deletes the file, with its versions and links.
- **In queries:** a scaffolded model has the files as `ContentDocumentLink`, `ContentDocument` and `ContentVersion`. Salesforce only answers queries of `ContentDocumentLink` that filter by `LinkedEntityId` or `ContentDocumentId` (`==` or `Contains`): `context.ContentDocumentLinks.Where(l => l.LinkedEntityId == caseId).Select(l => l.ContentDocument.Title)`.
- **Deleting the record** leaves its files: delete them too if they're no longer needed.
- **Without EF:** the same calls exist on the client (`client.AddFileAsync(recordId, ...)`).
- **Testing:** an in-memory org links uploaded files to their records as Salesforce does.
