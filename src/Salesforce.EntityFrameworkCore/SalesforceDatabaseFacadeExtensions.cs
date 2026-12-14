using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Salesforce.Rest;

namespace Salesforce.EntityFrameworkCore;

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
    /// The query isn't run: its SOQL, with the parameters' values, is explained instead. A query sent as several
    /// statements (a long <c>Contains</c> list split up) is explained by its first.
    /// </remarks>
    public static async Task<SalesforceQueryExplanation> ExplainAsync<T>(
        this DatabaseFacade database, IQueryable<T> query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(query);
        var client = database.GetSalesforceClient();

        List<string> statements;
        using (Query.Internal.SalesforceExplainScope.Begin(out statements))
        {
            await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(query, cancellationToken).ConfigureAwait(false);
        }

        return statements.Count > 0
            ? await client.ExplainSoqlAsync(statements[0], cancellationToken).ConfigureAwait(false)
            : throw new InvalidOperationException("The query sends no SOQL to explain (it's evaluated without querying Salesforce).");
    }
}
