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

    private static string RecordId(DbContext context, object entity)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(entity);
        EntityEntry entry;
        try
        {
            entry = context.Entry(entity);
        }
        catch (InvalidOperationException e)
        {
            throw new ArgumentException($"'{entity.GetType().Name}' isn't an entity type of '{context.GetType().Name}'.", nameof(entity), e);
        }

        var entityType = entry.Metadata;
        var key = entityType.FindPrimaryKey()?.Properties is [var keyProperty] && keyProperty.ClrType == typeof(string)
                  && string.Equals(keyProperty.GetSalesforceFieldName(), "Id", StringComparison.OrdinalIgnoreCase)
            ? entry.Property(keyProperty.Name)
            : throw new ArgumentException($"'{entityType.DisplayName()}' has no Id key (a string), so files can't be shared with its records.", nameof(entity));
        return key is { IsTemporary: false, CurrentValue: string { Length: > 0 } id } && entry.State != EntityState.Added
            ? id
            : throw new InvalidOperationException(
                $"The '{entityType.DisplayName()}' isn't saved yet, so it has no Salesforce Id to share a file with: call SaveChanges first.");
    }
}
