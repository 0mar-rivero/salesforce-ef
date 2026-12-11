using Salesforce.Bulk;
using Salesforce.Rest;
using Salesforce.EntityFrameworkCore.Query.Expressions;

namespace Salesforce.EntityFrameworkCore.Query.Internal;

/// <summary>A SOQL query to run: the generated text and the query it was generated from.</summary>
public sealed record SoqlBatch(string Text, SoqlExpression Query);

/// <summary>
/// Runs one batch of a query. The default implementation sends the text to Salesforce; tests can replace it to
/// evaluate <see cref="SoqlBatch.Query"/> against in-memory data.
/// </summary>
public interface ISalesforceQueryExecutor
{
    Task<SalesforceQueryResult> ExecuteAsync(
        SoqlBatch batch,
        IReadOnlyDictionary<string, object?> parameterValues,
        CancellationToken cancellationToken);

    /// <summary>Runs one batch for a synchronous EF Core call. By default, runs <see cref="ExecuteAsync"/> on the thread pool.</summary>
    SalesforceQueryResult Execute(
        SoqlBatch batch,
        IReadOnlyDictionary<string, object?> parameterValues,
        CancellationToken cancellationToken)
        => Task.Run(() => ExecuteAsync(batch, parameterValues, cancellationToken), cancellationToken).GetAwaiter().GetResult();
}

public class SalesforceQueryExecutor(ISalesforceClient client) : ISalesforceQueryExecutor
{
    public Task<SalesforceQueryResult> ExecuteAsync(
        SoqlBatch batch,
        IReadOnlyDictionary<string, object?> parameterValues,
        CancellationToken cancellationToken)
        => batch.Query.IsSearch
            ? client.SearchAsync(batch.Text, cancellationToken)
            : batch.Query.IncludeDeleted
                ? client.ExecuteSoqlIncludingDeletedAsync(batch.Text, cancellationToken)
                : client.ExecuteSoqlAsync(batch.Text, cancellationToken);

    public SalesforceQueryResult Execute(
        SoqlBatch batch,
        IReadOnlyDictionary<string, object?> parameterValues,
        CancellationToken cancellationToken)
        => client is ISalesforceSyncClient { SupportsSynchronousIO: true } sync
            ? batch.Query.IsSearch
                ? sync.Search(batch.Text, cancellationToken)
                : batch.Query.IncludeDeleted
                ? sync.ExecuteSoqlIncludingDeleted(batch.Text, cancellationToken)
                : sync.ExecuteSoql(batch.Text, cancellationToken)
            : Task.Run(() => ExecuteAsync(batch, parameterValues, cancellationToken), cancellationToken).GetAwaiter().GetResult();
}
