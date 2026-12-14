using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Sussman.EntityFrameworkCore.Salesforce;

/// <summary>The Salesforce Ids of entities, for operations on their records (files, approvals).</summary>
internal static class SalesforceEntityIds
{
    /// <summary>The saved <paramref name="entity"/>'s record Id; <paramref name="what"/> says what needs it, in errors.</summary>
    public static string RecordId(DbContext context, object entity, string what)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(entity);
        EntityEntry entry;
        try
        {
            entry = context.Entry(entity);
        }
        catch (InvalidOperationException e)
        {
            throw new ArgumentException($"'{entity.GetType().Name}' isn't an entity type of '{context.GetType().Name}'.", nameof(entity), e);
        }

        var entityType = entry.Metadata;
        var key = entityType.FindPrimaryKey()?.Properties is [var keyProperty] && keyProperty.ClrType == typeof(string)
                  && string.Equals(keyProperty.GetSalesforceFieldName(), "Id", StringComparison.OrdinalIgnoreCase)
            ? entry.Property(keyProperty.Name)
            : throw new ArgumentException($"'{entityType.DisplayName()}' has no Id key (a string), so {what}.", nameof(entity));
        var id = key is { IsTemporary: false, CurrentValue: string { Length: > 0 } value } && entry.State != EntityState.Added
            ? value
            : throw new InvalidOperationException(
                $"The '{entityType.DisplayName()}' isn't saved yet, so it has no Salesforce Id ({what}): call SaveChanges first.");

        // Put into SOQL and URLs: an Id only.
        return id.Length is 15 or 18 && id.All(char.IsAsciiLetterOrDigit)
            ? id
            : throw new ArgumentException($"The '{entityType.DisplayName()}''s Id '{id}' isn't a Salesforce record Id (15 or 18 letters and digits).", nameof(entity));
    }
}
