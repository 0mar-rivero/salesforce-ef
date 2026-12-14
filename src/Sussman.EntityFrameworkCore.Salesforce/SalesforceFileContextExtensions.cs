using Microsoft.EntityFrameworkCore.ChangeTracking;
using Sussman.EntityFrameworkCore.Salesforce;
using Sussman.Salesforce.Rest;

namespace Microsoft.EntityFrameworkCore;

/// <summary>Files on records (Salesforce Files), by entity: see <see cref="SalesforceFileExtensions"/> for the client's.</summary>
public static class SalesforceFileContextExtensions
{
    /// <summary>
    /// Uploads a file shared with <paramref name="entity"/>'s record (it shows in the record's Files), e.g.
    /// <c>await context.AddFileAsync(account, "contract.pdf", stream)</c>: a ContentVersion sent as a multipart request
    /// (up to 2 GB). The entity must be saved (it needs its Salesforce Id).
    /// </summary>
    public static Task<SalesforceFile> AddFileAsync(
        this DbContext context, object entity, string fileName, Stream content, string? title = null, CancellationToken cancellationToken = default)
        => context.Database.GetSalesforceClient().AddFileAsync(RecordId(context, entity), fileName, content, title, cancellationToken);

    /// <summary>The files shared with <paramref name="entity"/>'s record, oldest first.</summary>
    public static Task<IReadOnlyList<SalesforceFile>> GetFilesAsync(this DbContext context, object entity, CancellationToken cancellationToken = default)
        => context.Database.GetSalesforceClient().GetFilesAsync(RecordId(context, entity), cancellationToken);

    /// <summary>Opens a file's latest content as a stream (dispose it to release the connection).</summary>
    public static Task<Stream> OpenFileAsync(this DbContext context, SalesforceFile file, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Database.GetSalesforceClient().OpenFileAsync(file, cancellationToken);
    }

    /// <summary>Deletes a file (with every version, and its links to records).</summary>
    public static Task DeleteFileAsync(this DbContext context, SalesforceFile file, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Database.GetSalesforceClient().DeleteFileAsync(file, cancellationToken);
    }

    private static string RecordId(DbContext context, object entity) => SalesforceEntityIds.RecordId(context, entity, "files can't be shared with its records");
}
