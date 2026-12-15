using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Sussman.EntityFrameworkCore.Salesforce;
using Sussman.EntityFrameworkCore.Salesforce.Infrastructure.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;
using Sussman.Salesforce.Rest;

namespace Microsoft.EntityFrameworkCore;

public static class SalesforcePicklistExtensions
{
    /// <summary>
    /// A picklist property's values as users see them, read from the org (the UI API): labels in the API user's
    /// language, the default, and for a dependent picklist the values each controlling value allows
    /// (<see cref="SalesforcePicklistField.ValuesFor"/>), e.g. for a form's dropdown:
    /// <c>var industries = await context.Accounts.GetPicklistAsync(a =&gt; a.Industry);</c>.
    /// </summary>
    /// <remarks>
    /// The values are those of the entity type's record type (<c>HasSalesforceRecordType</c>), or of
    /// <paramref name="recordTypeId"/>, or else the master record type's. Each call reads the org, unless the context
    /// caches picklists (<c>UseSalesforce(..., s =&gt; s.CachePicklists(lifetime))</c>).
    /// </remarks>
    public static async Task<SalesforcePicklistField> GetPicklistAsync<TEntity, TProperty>(
        this DbSet<TEntity> set,
        Expression<Func<TEntity, TProperty>> property,
        string? recordTypeId = null,
        CancellationToken cancellationToken = default)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(set);
        ArgumentNullException.ThrowIfNull(property);
        var entityType = set.EntityType;
        var member = (property.Body is UnaryExpression { NodeType: ExpressionType.Convert } convert ? convert.Operand : property.Body) is MemberExpression
        {
            Expression: ParameterExpression
        } access
            ? access.Member.Name
            : throw new ArgumentException($"'{property}' isn't a property of '{entityType.DisplayName()}': pass one, e.g. a => a.Industry.", nameof(property));
        var mapped = entityType.FindProperty(member)
                     ?? throw new ArgumentException($"'{entityType.DisplayName()}.{member}' isn't mapped to a Salesforce field.", nameof(property));
        var objectName = entityType.GetSalesforceObjectName();
        var fieldName = mapped.GetSalesforceFieldName();

        recordTypeId ??= await set.GetService<SalesforceRecordTypeResolver>().FindIdAsync(entityType, async: true, cancellationToken).ConfigureAwait(false);
        var picklists = await ReadAsync(set, objectName, recordTypeId, cancellationToken).ConfigureAwait(false);
        return picklists.TryGetValue(fieldName, out var picklist)
            ? picklist
            : throw new InvalidOperationException(
                $"'{objectName}.{fieldName}' (mapped from '{entityType.DisplayName()}.{member}') isn't a picklist field"
                + (recordTypeId != null ? $" of record type '{recordTypeId}'" : "")
                + ", or the API user can't see it.");
    }

    /// <summary>
    /// The values of all picklist fields of the entity type's object, by field name (Salesforce's API names), for its
    /// record type or <paramref name="recordTypeId"/> (see <see cref="GetPicklistAsync{TEntity, TProperty}"/>): one request.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, SalesforcePicklistField>> GetPicklistsAsync<TEntity>(
        this DbSet<TEntity> set,
        string? recordTypeId = null,
        CancellationToken cancellationToken = default)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(set);
        recordTypeId ??= await set.GetService<SalesforceRecordTypeResolver>().FindIdAsync(set.EntityType, async: true, cancellationToken).ConfigureAwait(false);
        return await ReadAsync(set, set.EntityType.GetSalesforceObjectName(), recordTypeId, cancellationToken).ConfigureAwait(false);
    }

    // Through the connection's cache when the context caches picklists (CachePicklists).
    private static Task<IReadOnlyDictionary<string, SalesforcePicklistField>> ReadAsync<TEntity>(
        DbSet<TEntity> set, string objectName, string? recordTypeId, CancellationToken cancellationToken)
        where TEntity : class
    {
        var client = set.GetService<ISalesforceClient>();
        return set.GetService<IDbContextOptions>().FindExtension<SalesforceOptionsExtension>()?.PicklistCacheLifetime is { } lifetime
            ? client.GetPicklistValuesAsync(objectName, recordTypeId, lifetime, cancellationToken)
            : client.GetPicklistValuesAsync(objectName, recordTypeId, cancellationToken);
    }
}
