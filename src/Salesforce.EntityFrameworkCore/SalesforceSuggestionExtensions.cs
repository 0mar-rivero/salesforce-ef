using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Salesforce.Rest;

namespace Salesforce.EntityFrameworkCore;

public static class SalesforceSuggestionExtensions
{
    /// <summary>
    /// The records whose name matches what a user is typing (at least 3 characters), as Salesforce's own type-ahead
    /// suggests them (<c>search/suggestions</c>), queried as entities in Salesforce's order (most relevant first), up to
    /// <paramref name="limit"/> (5 by default), e.g. for an autocomplete: <c>await context.Accounts.SuggestAsync("acm")</c>.
    /// </summary>
    /// <remarks>
    /// Two requests: the suggestions, then the records, tracked as the context's queries are. A record type's set (a
    /// derived entity type) gets the suggestions of its type. Unlike <c>Search()</c>, recently created records are
    /// suggested at once.
    /// </remarks>
    public static async Task<List<TEntity>> SuggestAsync<TEntity>(
        this DbSet<TEntity> set, string text, int? limit = null, CancellationToken cancellationToken = default)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(set);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        var entityType = set.EntityType;
        var key = entityType.FindPrimaryKey()?.Properties is [var keyProperty] && keyProperty.ClrType == typeof(string)
            ? keyProperty
            : throw new InvalidOperationException($"'{entityType.DisplayName()}' has no Id key (a string), so its records can't be suggested.");

        var suggestions = await set.GetService<ISalesforceClient>()
            .SuggestAsync(entityType.GetSalesforceObjectName(), text, limit, cancellationToken).ConfigureAwait(false);
        var ids = suggestions.Ids;
        if (ids.Count == 0)
        {
            return [];
        }

        var entities = await set.Where(e => ids.Contains(EF.Property<string>(e, key.Name))).ToListAsync(cancellationToken).ConfigureAwait(false);
        var order = ids.Select((id, i) => (id, i)).ToDictionary(p => p.id, p => p.i, StringComparer.Ordinal);
        return entities.OrderBy(e => order.GetValueOrDefault((string)key.GetGetter().GetClrValue(e)!, int.MaxValue)).ToList();
    }
}
