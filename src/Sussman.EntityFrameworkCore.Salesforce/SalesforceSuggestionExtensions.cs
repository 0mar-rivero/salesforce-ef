using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Sussman.Salesforce.Rest;
using Sussman.EntityFrameworkCore.Salesforce;

namespace Microsoft.EntityFrameworkCore;

public static class SalesforceSuggestionExtensions
{
    /// <summary>
    /// The records whose name matches what a user is typing (at least 3 characters), as Salesforce's own type-ahead
    /// suggests them (<c>search/suggestions</c>), queried as entities in Salesforce's order (most relevant first), up to
    /// <paramref name="limit"/> (5 by default), e.g. for an autocomplete: <c>await context.Accounts.SuggestAsync("acm")</c>.
    /// </summary>
    /// <remarks>
    /// Two requests: the suggestions, then the records, tracked as the context's queries are (an entity the context
    /// tracks already is returned as tracked). A record type's set (a derived entity type) asks for up to 50 suggestions
    /// of the object and keeps the first <paramref name="limit"/> of its type. Unlike <c>Search()</c>, recently created
    /// records are suggested at once.
    /// </remarks>
    public static async Task<IReadOnlyList<TEntity>> SuggestAsync<TEntity>(
        this DbSet<TEntity> set, string text, int? limit = null, CancellationToken cancellationToken = default)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(set);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        var entityType = set.EntityType;
        var key = entityType.FindPrimaryKey()?.Properties is [var keyProperty] && keyProperty.ClrType == typeof(string)
            ? keyProperty
            : throw new InvalidOperationException($"'{entityType.DisplayName()}' has no Id key (a string), so its records can't be suggested.");

        if (limit is < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), limit, "The limit must be at least 1.");
        }

        // A record type's records are among the object's: ask for more, keep the type's first ones.
        var max = limit ?? 5;
        var derived = entityType.BaseType != null || entityType.GetDerivedTypes().Any();
        var suggestions = await set.GetService<ISalesforceClient>()
            .SuggestAsync(entityType.GetSalesforceObjectName(), text, derived ? Math.Max(max, 50) : limit, cancellationToken).ConfigureAwait(false);
        var ids = suggestions.Ids;
        if (ids.Count == 0)
        {
            return [];
        }

        var entities = await set.Where(e => ids.Contains(EF.Property<string>(e, key.Name))).ToListAsync(cancellationToken).ConfigureAwait(false);
        var order = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (id, i) in ids.Select((id, i) => (id, i)))
        {
            order.TryAdd(id, i);
        }

        // The key read through the entry: it may be a shadow property.
        var context = set.GetService<Microsoft.EntityFrameworkCore.Infrastructure.ICurrentDbContext>().Context;
        return entities
            .OrderBy(e => order.GetValueOrDefault(context.Entry(e).Property(key.Name).CurrentValue as string ?? "", int.MaxValue))
            .Take(max)
            .ToList();
    }
}
