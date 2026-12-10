using Salesforce.Client;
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
}

public class SalesforceQueryExecutor(ISalesforceClient client) : ISalesforceQueryExecutor
{
    public Task<SalesforceQueryResult> ExecuteAsync(
        SoqlBatch batch,
        IReadOnlyDictionary<string, object?> parameterValues,
        CancellationToken cancellationToken)
        => batch.Query.IncludeDeleted
            ? client.ExecuteSoqlIncludingDeletedAsync(batch.Text, cancellationToken)
            : client.ExecuteSoqlAsync(batch.Text, cancellationToken);
}
