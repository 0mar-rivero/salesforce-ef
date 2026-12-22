using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Sussman.Salesforce.Rest;
using Sussman.Salesforce;
using Sussman.EntityFrameworkCore.Salesforce;

namespace Microsoft.EntityFrameworkCore;

/// <summary>The Salesforce connection behind a context.</summary>
public static partial class SalesforceDatabaseFacadeExtensions
{
    /// <summary>
    /// The REST client the context uses (same org, same user), for what LINQ doesn't cover: Apex REST
    /// (<c>CallApexAsync</c>), Flows and other invocable actions (<c>InvokeFlowAsync</c>), limits, describes.
    /// </summary>
    public static ISalesforceClient GetSalesforceClient(this DatabaseFacade database)
    {
        ArgumentNullException.ThrowIfNull(database);
        return ((IInfrastructure<IServiceProvider>)database).Instance.GetService<ISalesforceClient>()
               ?? throw new InvalidOperationException(
                   "This context doesn't use the Salesforce provider: configure it with UseSalesforce(...) to get its Salesforce client.");
    }

    /// <summary>
    /// How Salesforce would run a LINQ query, without running it: the query's SOQL explained
    /// (<c>query?explain=</c>), its plans cheapest first. <see cref="SalesforceQueryExplanation.IsSelective"/> says
    /// whether its filters use an index, e.g. <c>(await context.Database.ExplainAsync(context.Accounts.Where(a =&gt; a.Name == name))).IsSelective</c>.
    /// </summary>
    /// <remarks>
    /// The query isn't run: its SOQL, with the parameters' values, is explained instead (Bulk API queries too). A query
    /// sent as several statements (a long <c>Contains</c> list split up) is explained statement by statement, and its
    /// least selective plan is returned. Queries of deleted records (<c>IncludeDeleted()</c>) have no plan.
    /// </remarks>
    public static async Task<SalesforceQueryExplanation> ExplainAsync<T>(
        this DatabaseFacade database, IQueryable<T> query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(query);
        var context = ((IInfrastructure<IServiceProvider>)database).Instance.GetService<Microsoft.EntityFrameworkCore.Infrastructure.ICurrentDbContext>()?.Context;

        List<Sussman.EntityFrameworkCore.Salesforce.Query.Internal.SalesforceExplainScope.Statement> statements;
        using (Sussman.EntityFrameworkCore.Salesforce.Query.Internal.SalesforceExplainScope.Begin(out statements))
        {
            await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(query, cancellationToken).ConfigureAwait(false);
        }

        if (statements.Count == 0)
        {
            throw new InvalidOperationException("The query sends no SOQL to explain (it's evaluated without querying Salesforce).");
        }

        if (statements.Any(s => !ReferenceEquals(s.Context, context)))
        {
            throw new InvalidOperationException(
                "The query is another context's: explain it through its own context's Database (each context may be another org's).");
        }

        // Explained by the client it would run through; of several statements, the least selective plan.
        var explanations = new List<SalesforceQueryExplanation>(statements.Count);
        foreach (var statement in statements)
        {
            // Sent in the URL (a query that doesn't fit runs in the body of a Composite request).
            if (Sussman.EntityFrameworkCore.Salesforce.Query.Internal.SalesforceQuerySqlGenerator.ExceedsUrl(statement.Soql))
            {
                throw new InvalidOperationException(
                    $"The SOQL query is too long to explain ({statement.Soql.Length:N0} characters): Salesforce takes the query to explain in the URL. "
                    + "Explain it with fewer fields (Select(x => x.Id)) or a shorter Contains() list; the plan depends on the filter.");
            }

            SalesforceQueryExplanation explanation;
            try
            {
                explanation = await statement.Client.ExplainSoqlAsync(statement.Soql, cancellationToken).ConfigureAwait(false);
            }
            catch (SalesforceApiException e) when (Sussman.EntityFrameworkCore.Salesforce.Diagnostics.Internal.SalesforceModelMismatch.IsMismatch(e.Errors))
            {
                throw Sussman.EntityFrameworkCore.Salesforce.Diagnostics.Internal.SalesforceModelMismatch.WithHint(e);
            }

            explanations.Add(explanation);
        }

        return explanations.MaxBy(e => (e.IsSelective ? 0 : 1, e.Chosen?.RelativeCost ?? double.MaxValue))!;
    }
}
