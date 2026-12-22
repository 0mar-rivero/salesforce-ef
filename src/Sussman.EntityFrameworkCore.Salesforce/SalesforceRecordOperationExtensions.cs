using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Sussman.EntityFrameworkCore.Salesforce;
using Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;
using Sussman.Salesforce;
using Sussman.Salesforce.Soap;

namespace Microsoft.EntityFrameworkCore;

/// <summary>
/// Record operations the REST API doesn't have, by entity, through the SOAP API (<see cref="ISalesforceSoapClient"/>): lead
/// conversion, merges, restoring from the Recycle Bin, and duplicate rules. They need nothing deployed to the org.
/// </summary>
public static class SalesforceRecordOperationExtensions
{
    /// <summary>
    /// Converts <paramref name="lead"/>'s record into an account, a contact and (by default) an opportunity, as the API
    /// user, e.g. <c>var converted = await context.ConvertLeadAsync(lead)</c>: their Ids are in the result. Fails with
    /// Salesforce's error (a <see cref="SalesforceApiException"/>) when it refuses, e.g. for a lead converted already.
    /// </summary>
    /// <remarks>The lead's record changes (IsConverted, ...): reload the entity to see it.</remarks>
    /// <param name="accountId">An existing account to convert into (null: a new one, named after the lead's company).</param>
    /// <param name="contactId">An existing contact, on <paramref name="accountId"/>, to merge the lead into (null: a new one).</param>
    /// <param name="convertedStatus">The converted status's API name (<c>LeadStatus.ApiName</c>, not its label; null: the org's first converted status).</param>
    public static async Task<SalesforceLeadConvertResult> ConvertLeadAsync(
        this DbContext context,
        object lead,
        string? accountId = null,
        string? contactId = null,
        string? convertedStatus = null,
        bool createOpportunity = true,
        string? opportunityName = null,
        string? ownerId = null,
        CancellationToken cancellationToken = default)
    {
        var leadId = SalesforceEntityIds.RecordId(context, lead, "it can't be converted");
        var request = new SalesforceLeadConvert(leadId)
        {
            AccountId = accountId,
            ContactId = contactId,
            ConvertedStatus = convertedStatus,
            CreateOpportunity = createOpportunity,
            OpportunityName = opportunityName,
            OwnerId = ownerId
        };
        var result = (await Soap(context).ConvertLeadsAsync([request], cancellationToken).ConfigureAwait(false))[0];
        return result.IsSuccess ? result : throw Refused(result.Errors, "convert the lead");
    }

    /// <summary>
    /// Merges <paramref name="duplicate"/> (of <paramref name="master"/>'s object: a lead, contact, account or case) into
    /// <paramref name="master"/>'s record, as the API user, e.g. <c>await context.MergeAsync(account, duplicate)</c>:
    /// Salesforce deletes the duplicate and moves its related records (contacts, opportunities, ...) to the master,
    /// all or nothing. The duplicate's entity is detached; fails with Salesforce's error when it refuses.
    /// </summary>
    /// <remarks>Related entities the context tracks still point to the duplicate: reload them to see the master.</remarks>
    public static Task<SalesforceMergeResult> MergeAsync(
        this DbContext context, object master, object duplicate, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(duplicate);

        // Any object binds to this overload: a token without a duplicate, or a sequence that isn't an IReadOnlyList.
        if (duplicate is CancellationToken)
        {
            throw new ArgumentException(
                "A CancellationToken was passed as the duplicate: pass the duplicate's entity before it (MergeAsync(master, duplicate, cancellationToken)).",
                nameof(duplicate));
        }

        // (An entity can be a sequence too: a property bag, a Dictionary of a shared-type entity, which the model knows by name.)
        if (duplicate is System.Collections.IEnumerable and not string
            && context.Model.FindRuntimeEntityType(duplicate.GetType()) == null && !context.Model.IsShared(duplicate.GetType()))
        {
            throw new ArgumentException(
                $"A sequence ('{duplicate.GetType().ShortDisplayName()}') was passed as the duplicate: pass the duplicates as a list "
                + "(MergeAsync(master, [first, second]), or .ToList() of a query).",
                nameof(duplicate));
        }

        return MergeAsync(context, master, [duplicate], cancellationToken);
    }

    /// <summary>
    /// Merges <paramref name="duplicates"/> (one or two, of <paramref name="master"/>'s object: leads, contacts, accounts or
    /// cases) into <paramref name="master"/>'s record, e.g. <c>await context.MergeAsync(account, [first, second])</c>, all or
    /// nothing, as <see cref="MergeAsync(DbContext, object, object, CancellationToken)"/> does with one.
    /// </summary>
    /// <remarks>Related entities the context tracks still point to the duplicates: reload them to see the master.</remarks>
    public static async Task<SalesforceMergeResult> MergeAsync(
        this DbContext context, object master, IReadOnlyList<object> duplicates, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(master);
        ArgumentNullException.ThrowIfNull(duplicates);
        if (duplicates.Count is 0 or > SalesforceSoapClient.MaxMergeDuplicates)
        {
            throw new ArgumentException($"A merge takes 1 to {SalesforceSoapClient.MaxMergeDuplicates} duplicates, but {duplicates.Count} were given.", nameof(duplicates));
        }

        var masterId = SalesforceEntityIds.RecordId(context, master, "nothing can be merged into it");
        var objectName = context.Entry(master).Metadata.GetSalesforceObjectName();
        var duplicateIds = duplicates.Select(d =>
        {
            var id = SalesforceEntityIds.RecordId(context, d, "it can't be merged");
            var duplicateObject = context.Entry(d).Metadata.GetSalesforceObjectName();
            return string.Equals(duplicateObject, objectName, StringComparison.OrdinalIgnoreCase)
                ? id
                : throw new ArgumentException($"A '{duplicateObject}' can't be merged into a '{objectName}': merge records of one object.", nameof(duplicates));
        }).ToList();
        if (duplicateIds.Contains(masterId))
        {
            throw new ArgumentException("The master can't be one of its duplicates.", nameof(duplicates));
        }

        var result = (await Soap(context).MergeAsync([new SalesforceMerge(objectName, masterId, duplicateIds)], cancellationToken).ConfigureAwait(false))[0];
        if (!result.IsSuccess)
        {
            throw Refused(result.Errors, "merge the records");
        }

        // Deleted in Salesforce: no longer tracked.
        foreach (var duplicate in duplicates)
        {
            context.Entry(duplicate).State = EntityState.Detached;
        }

        return result;
    }

    /// <summary>
    /// Restores records of <typeparamref name="TEntity"/> from the Recycle Bin (with what was deleted with them), all or
    /// nothing, and returns them, tracked, e.g. <c>var restored = await context.Accounts.UndeleteAsync([id])</c>. Fails
    /// with Salesforce's error when one can't be restored (e.g. it's not in the Recycle Bin anymore): then none is.
    /// </summary>
    /// <remarks>
    /// Deleted records are kept about 15 days. Their Ids are in a deletion's <c>SaveChanges</c>, or in
    /// <c>GetChangesAsync</c>'s deleted records, or a <c>IncludeDeleted()</c> query's results.
    /// </remarks>
    public static async Task<IReadOnlyList<TEntity>> UndeleteAsync<TEntity>(
        this DbSet<TEntity> set, IReadOnlyList<string> ids, CancellationToken cancellationToken = default)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(set);
        ArgumentNullException.ThrowIfNull(ids);
        var key = set.EntityType.FindPrimaryKey()?.Properties is [var keyProperty] && keyProperty.ClrType == typeof(string)
            ? keyProperty
            : throw new InvalidOperationException($"'{set.EntityType.DisplayName()}' has no Id key (a string), so its records can't be restored.");

        // Records of this entity type only (deleted ones included): another object's would be restored, then not returned.
        // One that isn't deleted is refused by Salesforce, with its reason.
        var requested = ids.ToList();
        var known = await set.IgnoreQueryFilters().IncludeDeleted()
            .Where(e => requested.Contains(EF.Property<string>(e, key.Name)))
            .Select(e => EF.Property<string>(e, key.Name))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (requested.FirstOrDefault(id => !known.Contains(id, StringComparer.Ordinal)) is { } other)
        {
            throw new ArgumentException(
                $"'{other}' isn't a '{set.EntityType.DisplayName()}' record (in the Recycle Bin or not): nothing was restored.", nameof(ids));
        }

        var soap = set.GetService<SalesforceSoapClientAccessor>().Client;
        var results = await soap.UndeleteAsync(ids, allOrNone: true, cancellationToken).ConfigureAwait(false);
        if (results.Any(r => !r.IsSuccess))
        {
            // All or nothing: the records that couldn't be restored say why first; the others only report the rollback.
            var errors = results.Where(r => !r.IsSuccess).SelectMany(r => r.Errors)
                .OrderBy(e => e.ErrorCode == "ALL_OR_NONE_OPERATION_ROLLED_BACK" ? 1 : 0)
                .ToList();
            throw Refused(errors, "restore the records (none was restored)");
        }

        var restored = ids.ToList();
        return await set.Where(e => restored.Contains(EF.Property<string>(e, key.Name))).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// What the org's active duplicate rules say about <paramref name="entity"/>, without saving anything: the existing
    /// records it matches (<see cref="SalesforceDuplicateResult.Matches"/>), by rule, e.g. before inserting a new lead.
    /// A saved entity is checked as it is in Salesforce; an unsaved one by its fields (as an insert would send them).
    /// </summary>
    public static async Task<SalesforceDuplicateResult> FindDuplicatesAsync(this DbContext context, object entity, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(entity);
        var entry = context.Entry(entity);
        var entityType = entry.Metadata;
        var soap = Soap(context);
        var key = entityType.FindPrimaryKey()?.Properties is [var keyProperty] && keyProperty.ClrType == typeof(string)
            ? keyProperty
            : throw new ArgumentException($"'{entityType.DisplayName()}' has no Id key (a string), so it can't be checked for duplicates.", nameof(entity));

        IReadOnlyList<SalesforceDuplicateResult> results;
        if (entry.State is EntityState.Added or EntityState.Detached && entry.Property(key.Name) is { CurrentValue: not string { Length: 15 or 18 } } or { IsTemporary: true })
        {
            Dictionary<string, object?> fields;
            try
            {
                fields = SalesforceDbSetExtensions.InsertFields(entityType, key, entity);
            }
            catch (InvalidOperationException e)
            {
                throw new InvalidOperationException(
                    $"The '{entityType.DisplayName()}' references a parent that isn't saved yet: save the parent, or leave it out, to check the record for duplicates.", e);
            }

            results = await soap.FindDuplicatesAsync(entityType.GetSalesforceObjectName(), [fields], cancellationToken).ConfigureAwait(false);
        }
        else
        {
            results = await soap.FindDuplicatesByIdsAsync([SalesforceEntityIds.RecordId(context, entity, "it can't be checked for duplicates")], cancellationToken).ConfigureAwait(false);
        }

        var result = results[0];
        return result.IsSuccess ? result : throw Refused(result.Errors, "run the duplicate rules");
    }

    private static ISalesforceSoapClient Soap(DbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.GetService<SalesforceSoapClientAccessor>().Client;
    }

    private static SalesforceApiException Refused(IReadOnlyList<SalesforceError> errors, string action)
        => new(System.Net.HttpStatusCode.BadRequest,
            errors.Count > 0 ? errors : [new SalesforceError("REFUSED", $"Salesforce didn't {action}, and gave no reason.")],
            null);
}
