using System.Text.Json;

namespace Sussman.Salesforce.Rest;

/// <summary>
/// Synchronous counterparts of the <see cref="ISalesforceClient"/> calls that EF Core's synchronous APIs
/// (<c>ToList()</c>, <c>SaveChanges()</c>, ...) make. They send requests with <see cref="HttpClient.Send(HttpRequestMessage, CancellationToken)"/>
/// instead of blocking on asynchronous I/O. Optional: for a client that doesn't implement it, synchronous calls run the
/// asynchronous ones on the thread pool.
/// </summary>
/// <remarks>Implemented by this library. Minor versions may add members; mock it rather than implementing it.</remarks>
public interface ISalesforceSyncClient
{
    /// <summary>
    /// Whether every handler of the underlying <see cref="HttpClient"/> supports synchronous
    /// <see cref="HttpMessageHandler"/> <c>Send</c>. A <see cref="DelegatingHandler"/> that only overrides <c>SendAsync</c>
    /// would be skipped by synchronous sends, and one that doesn't delegate fails, so synchronous I/O is only used when
    /// this is true. <c>AddSalesforceClient()</c> sets it for its own pipeline.
    /// </summary>
    bool SupportsSynchronousIO { get; }

    /// <inheritdoc cref="ISalesforceClient.ExecuteSoqlAsync" />
    SalesforceQueryResult ExecuteSoql(string soql, CancellationToken cancellationToken = default);

    /// <inheritdoc cref="ISalesforceClient.ExecuteSoqlIncludingDeletedAsync" />
    SalesforceQueryResult ExecuteSoqlIncludingDeleted(string soql, CancellationToken cancellationToken = default);

    /// <inheritdoc cref="ISalesforceClient.SearchAsync" />
    SalesforceQueryResult Search(string sosl, CancellationToken cancellationToken = default);

    /// <inheritdoc cref="ISalesforceClient.GetNextRecordsAsync" />
    SalesforceQueryResult GetNextRecords(string nextRecordsUrl, CancellationToken cancellationToken = default);

    /// <inheritdoc cref="ISalesforceClient.DownloadBlobAsync" />
    byte[] DownloadBlob(string blobUrl, CancellationToken cancellationToken = default);

    /// <inheritdoc cref="ISalesforceClient.ExecuteCompositeAsync" />
    IReadOnlyList<SalesforceCompositeSubresponse> ExecuteComposite(
        IReadOnlyList<SalesforceCompositeSubrequest> subrequests, bool allOrNone = true, CancellationToken cancellationToken = default);

    /// <inheritdoc cref="ISalesforceClient.ExecuteGraphAsync" />
    SalesforceGraphResult ExecuteGraph(IReadOnlyList<SalesforceCompositeSubrequest> subrequests, CancellationToken cancellationToken = default);

    /// <inheritdoc cref="ISalesforceClient.CreateRecordsAsync" />
    IReadOnlyList<SalesforceRecordResult> CreateRecords(
        IReadOnlyList<SalesforceNewRecord> records, bool allOrNone = true, CancellationToken cancellationToken = default);

    /// <inheritdoc cref="ISalesforceClient.UpdateRecordsAsync" />
    IReadOnlyList<SalesforceRecordResult> UpdateRecords(
        IReadOnlyList<SalesforceRecord> records, bool allOrNone = true, CancellationToken cancellationToken = default);

    /// <inheritdoc cref="ISalesforceClient.DeleteRecordsAsync" />
    IReadOnlyList<SalesforceRecordResult> DeleteRecords(
        IReadOnlyList<string> ids, bool allOrNone = true, CancellationToken cancellationToken = default);

    /// <inheritdoc cref="ISalesforceClient.RetrieveRecordsAsync" />
    IReadOnlyList<JsonElement> RetrieveRecords(
        string objectName, IReadOnlyList<string> ids, IReadOnlyList<string> fields, CancellationToken cancellationToken = default);
}
