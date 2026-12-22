namespace Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;

/// <summary>
/// A client whose org has no Bulk API (the in-memory org's). Without a bulk client of the app's own, what needs the Bulk API
/// fails with <see cref="BulkApiUnavailable"/>, rather than asking for a client that the org can't have.
/// </summary>
public interface ISalesforceClientWithoutBulkApi
{
    /// <summary>Why there's no Bulk API, and what to do instead.</summary>
    string BulkApiUnavailable { get; }
}
