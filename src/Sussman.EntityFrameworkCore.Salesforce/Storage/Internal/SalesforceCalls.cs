using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;

/// <summary>Runs a client call for an asynchronous or a synchronous EF Core API.</summary>
public static class SalesforceCalls
{
    /// <summary>
    /// Asynchronous APIs await <paramref name="asyncCall"/>. Synchronous ones use <paramref name="syncCall"/> when the
    /// client implements <see cref="ISalesforceSyncClient"/> (real synchronous I/O); otherwise they run the asynchronous
    /// call on the thread pool and wait, so that blocking can't deadlock under a synchronization context.
    /// </summary>
    /// <returns>An already completed task when <paramref name="async"/> is false.</returns>
    public static async Task<T> RunAsync<T>(
        ISalesforceClient client,
        bool async,
        Func<CancellationToken, Task<T>> asyncCall,
        Func<ISalesforceSyncClient, CancellationToken, T>? syncCall,
        CancellationToken cancellationToken)
    {
        if (async)
        {
            return await asyncCall(cancellationToken).ConfigureAwait(false);
        }

        return client is ISalesforceSyncClient { SupportsSynchronousIO: true } sync && syncCall != null
            ? syncCall(sync, cancellationToken)
            : Task.Run(() => asyncCall(cancellationToken), cancellationToken).GetAwaiter().GetResult();
    }
}
