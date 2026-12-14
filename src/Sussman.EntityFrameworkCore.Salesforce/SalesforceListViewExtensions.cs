using Microsoft.EntityFrameworkCore.Infrastructure;
using Sussman.EntityFrameworkCore.Salesforce;
using Sussman.EntityFrameworkCore.Salesforce.Query.Internal;
using Sussman.Salesforce.Rest;

namespace Microsoft.EntityFrameworkCore;

public static class SalesforceListViewExtensions
{
    /// <summary>
    /// A query of the records a list view shows, as Salesforce defines it (its filters, scope such as "My Accounts", and
    /// sort order, for the API user), e.g. <c>var mine = await (await context.Accounts.FromListViewAsync("MyAccounts")).ToListAsync()</c>.
    /// The view is named by its developer name, its label, or its Id (<c>00B...</c>).
    /// </summary>
    /// <remarks>
    /// The view's definition is read when this is called (two requests: its Id by name, then its query). The query selects
    /// the entity's fields rather than the view's columns, and composes as <c>FromSoql</c>'s does: <c>Where</c> adds to the
    /// view's filters, <c>OrderBy</c> replaces its sort order, <c>Take</c> limits it.
    /// </remarks>
    public static async Task<IQueryable<TEntity>> FromListViewAsync<TEntity>(this DbSet<TEntity> set, string listView, CancellationToken cancellationToken = default)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(set);
        ArgumentException.ThrowIfNullOrWhiteSpace(listView);
        var objectName = set.EntityType.GetSalesforceObjectName();
        var client = set.GetService<ISalesforceClient>();

        string id;
        if (listView.Length is 15 or 18 && listView.StartsWith("00B", StringComparison.Ordinal) && listView.All(char.IsAsciiLetterOrDigit))
        {
            id = listView;
        }
        else
        {
            var views = await client.GetListViewsAsync(objectName, cancellationToken).ConfigureAwait(false);
            var view = views.FirstOrDefault(v => string.Equals(v.DeveloperName, listView, StringComparison.OrdinalIgnoreCase))
                       ?? views.FirstOrDefault(v => string.Equals(v.Label, listView, StringComparison.OrdinalIgnoreCase))
                       ?? throw new InvalidOperationException(
                           $"'{objectName}' has no list view '{listView}' the API user can see. Its list views: "
                           + (views.Count == 0 ? "none." : string.Join(", ", views.Select(v => v.DeveloperName)) + "."));
            if (!view.SoqlCompatible)
            {
                throw new NotSupportedException($"The list view '{view.DeveloperName}' of '{objectName}' isn't defined by a SOQL query, so it can't be queried.");
            }

            id = view.Id;
        }

        var description = await client.DescribeListViewAsync(objectName, id, cancellationToken).ConfigureAwait(false);
        var clauses = SoqlClauses.Parse(description.Query)
                      ?? throw new InvalidOperationException($"The list view '{listView}' of '{objectName}' has a query that can't be composed: {description.Query}");

        // The entity's fields (as the provider selects them), from the view's FROM on.
        var select = SoqlClauses.Parse(set.AsNoTracking().IgnoreQueryFilters().ToQueryString())?.Select
                     ?? throw new InvalidOperationException($"'{set.EntityType.DisplayName()}' can't be queried from a list view.");
        return set.FromSoqlRaw((clauses with { Select = select }).ToString());
    }
}
