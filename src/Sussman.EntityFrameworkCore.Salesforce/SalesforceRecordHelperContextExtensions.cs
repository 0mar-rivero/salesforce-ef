using Sussman.EntityFrameworkCore.Salesforce;
using Sussman.Salesforce;
using Sussman.Salesforce.Rest;

namespace Microsoft.EntityFrameworkCore;

/// <summary>
/// Lead conversion and record merges by entity, through the Apex helper <c>SussmanRecordService</c> (deploy it once per
/// org: <c>tooling.DeploySussmanHelpersAsync()</c>; see <see cref="SalesforceRecordHelperExtensions"/>).
/// </summary>
public static class SalesforceRecordHelperContextExtensions
{
    /// <summary>
    /// Converts <paramref name="lead"/>'s record into an account, a contact and (by default) an opportunity, as the API
    /// user, e.g. <c>var converted = await context.ConvertLeadAsync(lead)</c>: their Ids are in the result. Fails with
    /// Salesforce's error (a <see cref="SalesforceApiException"/>) when it refuses, e.g. for a lead converted already.
    /// </summary>
    /// <remarks>The lead's record changes (IsConverted, ...): reload the entity to see it.</remarks>
    /// <param name="accountId">An existing account to convert into (null: a new one, named after the lead's company).</param>
    /// <param name="contactId">An existing contact to merge the lead into (null: a new one).</param>
    /// <param name="convertedStatus">The converted status (null: the org's first converted status).</param>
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
        var result = (await context.Database.GetSalesforceClient().ConvertLeadsAsync([request], cancellationToken).ConfigureAwait(false))[0];
        return result.IsSuccess ? result : throw Refused(result.Errors, "convert the lead");
    }

    /// <summary>
    /// Merges <paramref name="duplicates"/> (one or two, of <paramref name="master"/>'s type: leads, contacts, accounts or
    /// cases) into <paramref name="master"/>'s record, as the API user, e.g. <c>await context.MergeAsync(account, duplicate)</c>:
    /// Salesforce deletes the duplicates and moves their related records (contacts, opportunities, ...) to the master.
    /// The duplicates' entities are detached; fails with Salesforce's error when it refuses.
    /// </summary>
    /// <remarks>Related entities the context tracks still point to the duplicates: reload them to see the master.</remarks>
    public static Task<SalesforceMergeResult> MergeAsync(this DbContext context, object master, params object[] duplicates)
        => MergeAsync(context, master, (IReadOnlyList<object>)duplicates, CancellationToken.None);

    /// <inheritdoc cref="MergeAsync(DbContext, object, object[])"/>
    public static async Task<SalesforceMergeResult> MergeAsync(
        this DbContext context, object master, IReadOnlyList<object> duplicates, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(master);
        ArgumentNullException.ThrowIfNull(duplicates);
        if (duplicates.Count is 0 or > SalesforceRecordHelperExtensions.MaxMergeDuplicates)
        {
            throw new ArgumentException(
                $"A merge takes 1 to {SalesforceRecordHelperExtensions.MaxMergeDuplicates} duplicates, but {duplicates.Count} were given.", nameof(duplicates));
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

        var result = await context.Database.GetSalesforceClient().MergeAsync(masterId, duplicateIds, cancellationToken).ConfigureAwait(false);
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

    private static SalesforceApiException Refused(IReadOnlyList<SalesforceHelperError>? errors, string action)
        => new(System.Net.HttpStatusCode.BadRequest,
            errors is { Count: > 0 }
                ? errors.Select(e => new SalesforceError(e.StatusCode, e.Message, e.Fields)).ToList()
                : [new SalesforceError("HELPER_FAILED", $"Salesforce didn't {action}, and gave no reason.")],
            null);
}
