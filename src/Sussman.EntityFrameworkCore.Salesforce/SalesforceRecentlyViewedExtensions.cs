using Microsoft.EntityFrameworkCore.Infrastructure;
using Sussman.EntityFrameworkCore.Salesforce;
using Sussman.Salesforce.Rest;

namespace Microsoft.EntityFrameworkCore;

public static class SalesforceRecentlyViewedEntityExtensions
{
    /// <summary>
    /// The records of <typeparamref name="TEntity"/>'s object the API user viewed most recently, last viewed first, as
    /// entities (tracked), e.g. for a "recent accounts" list: <c>await context.Accounts.RecentlyViewedAsync(10)</c>.
    /// </summary>
    /// <remarks>Two queries: the recent items (<c>RecentlyViewed</c>), then the entities. Query filters apply to the second.</remarks>
    public static async Task<IReadOnlyList<TEntity>> RecentlyViewedAsync<TEntity>(this DbSet<TEntity> set, int limit = 25, CancellationToken cancellationToken = default)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(set);
        var key = set.EntityType.FindPrimaryKey()?.Properties is [var keyProperty] && keyProperty.ClrType == typeof(string)
            ? keyProperty
            : throw new InvalidOperationException($"'{set.EntityType.DisplayName()}' has no Id key (a string), so its recent records can't be read.");

        var recent = await set.GetService<ISalesforceClient>()
            .GetRecentlyViewedAsync(set.EntityType.GetSalesforceObjectName(), limit, cancellationToken).ConfigureAwait(false);
        if (recent.Count == 0)
        {
            return [];
        }

        var ids = recent.Select(r => r.Id).ToList();
        var entities = await set.Where(e => ids.Contains(EF.Property<string>(e, key.Name))).ToListAsync(cancellationToken).ConfigureAwait(false);

        // In the order they were viewed (Ids compared on their first 15 characters, as Salesforce does).
        var order = ids.Select((id, i) => (Id: id[..15], i)).GroupBy(p => p.Id).ToDictionary(g => g.Key, g => g.First().i);
        return entities.OrderBy(e => key.GetGetter().GetClrValueUsingContainingEntity(e) is string id && id.Length >= 15 && order.TryGetValue(id[..15], out var position)
                ? position
                : int.MaxValue)
            .ToList();
    }
}
