using Microsoft.EntityFrameworkCore.Infrastructure;
using Sussman.EntityFrameworkCore.Salesforce;
using Sussman.Salesforce.Rest;

namespace Microsoft.EntityFrameworkCore;

public static class SalesforceRecentlyViewedEntityExtensions
{
    /// <summary>
    /// The records of <typeparamref name="TEntity"/>'s object the API user viewed most recently, last viewed first, as
    /// entities (tracked), e.g. for a "recent accounts" list: <c>await context.Accounts.GetRecentlyViewedAsync(10)</c>.
    /// </summary>
    /// <remarks>
    /// Two queries: the recent items (<c>RecentlyViewed</c>), then the entities, to which the query filters apply. For an
    /// entity type of a record type, the object's recent items (up to 200) are read, then those of its type kept.
    /// </remarks>
    public static async Task<IReadOnlyList<TEntity>> GetRecentlyViewedAsync<TEntity>(this DbSet<TEntity> set, int limit = 25, CancellationToken cancellationToken = default)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(set);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        var key = set.EntityType.FindPrimaryKey()?.Properties is [var keyProperty] && keyProperty.ClrType == typeof(string)
                  && string.Equals(keyProperty.GetSalesforceFieldName(), "Id", StringComparison.OrdinalIgnoreCase)
            ? keyProperty
            : throw new InvalidOperationException($"'{set.EntityType.DisplayName()}' has no Id key (a string mapped to Id), so its recent records can't be read.");

        // A record type's entities are some of the object's records: its recent items, up to what Salesforce keeps, filtered after.
        var ofRecordType = set.EntityType.BaseType != null || set.EntityType.GetDerivedTypes().Any() || set.EntityType.GetSalesforceRecordType() != null;
        var recent = await set.GetService<ISalesforceClient>()
            .GetRecentlyViewedAsync(set.EntityType.GetSalesforceObjectName(), ofRecordType ? Math.Max(limit, 200) : limit, cancellationToken).ConfigureAwait(false);
        if (recent.Count == 0)
        {
            return [];
        }

        var ids = recent.Select(r => r.Id).ToList();
        var entities = await set.Where(e => ids.Contains(EF.Property<string>(e, key.Name))).ToListAsync(cancellationToken).ConfigureAwait(false);

        // In the order they were viewed (Ids compared on their first 15 characters, as Salesforce does).
        static string Short(string id) => id[..Math.Min(15, id.Length)];
        var order = ids.Select((id, i) => (Id: Short(id), i)).GroupBy(p => p.Id).ToDictionary(g => g.Key, g => g.First().i);
        return entities.OrderBy(e => key.GetGetter().GetClrValueUsingContainingEntity(e) is string id && order.TryGetValue(Short(id), out var position)
                ? position
                : int.MaxValue)
            .Take(limit)
            .ToList();
    }
}
