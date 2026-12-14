using System.Net;
using System.Text.Json.Serialization;

namespace Sussman.Salesforce.Rest;

/// <summary>A lead to convert (see <see cref="SalesforceRecordHelperExtensions.ConvertLeadsAsync"/>).</summary>
/// <param name="LeadId">The lead's Id.</param>
public sealed record SalesforceLeadConvert([property: JsonPropertyName("leadId")] string LeadId)
{
    /// <summary>An existing account to convert into (null: a new one, named after the lead's company).</summary>
    [JsonPropertyName("accountId")]
    public string? AccountId { get; init; }

    /// <summary>An existing contact to merge the lead into (null: a new one).</summary>
    [JsonPropertyName("contactId")]
    public string? ContactId { get; init; }

    /// <summary>The new records' owner (null: the lead's).</summary>
    [JsonPropertyName("ownerId")]
    public string? OwnerId { get; init; }

    /// <summary>The converted status (null: the org's first converted status).</summary>
    [JsonPropertyName("convertedStatus")]
    public string? ConvertedStatus { get; init; }

    /// <summary>Whether an opportunity is created too (Salesforce's default).</summary>
    [JsonPropertyName("createOpportunity")]
    public bool CreateOpportunity { get; init; } = true;

    /// <summary>The new opportunity's name (null: the company's).</summary>
    [JsonPropertyName("opportunityName")]
    public string? OpportunityName { get; init; }

    /// <summary>Whether the new owner gets an email.</summary>
    [JsonPropertyName("sendNotificationEmail")]
    public bool SendNotificationEmail { get; init; }

    /// <summary>Whether the lead's source replaces an existing contact's.</summary>
    [JsonPropertyName("overwriteLeadSource")]
    public bool OverwriteLeadSource { get; init; }
}

/// <summary>The outcome of converting a lead: the account, contact and opportunity it became.</summary>
public sealed record SalesforceLeadConvertResult(
    [property: JsonPropertyName("success")] bool IsSuccess,
    [property: JsonPropertyName("leadId")] string? LeadId,
    [property: JsonPropertyName("accountId")] string? AccountId,
    [property: JsonPropertyName("contactId")] string? ContactId,
    [property: JsonPropertyName("opportunityId")] string? OpportunityId,
    [property: JsonPropertyName("errors")] IReadOnlyList<SalesforceHelperError>? Errors);

/// <summary>The outcome of a merge: the duplicates merged (deleted), and the related records moved to the master.</summary>
public sealed record SalesforceMergeResult(
    [property: JsonPropertyName("success")] bool IsSuccess,
    [property: JsonPropertyName("masterId")] string? MasterId,
    [property: JsonPropertyName("mergedIds")] IReadOnlyList<string>? MergedIds,
    [property: JsonPropertyName("updatedRelatedIds")] IReadOnlyList<string>? UpdatedRelatedIds,
    [property: JsonPropertyName("errors")] IReadOnlyList<SalesforceHelperError>? Errors);

/// <summary>Why a conversion or merge failed (a Database.Error).</summary>
public sealed record SalesforceHelperError(
    [property: JsonPropertyName("statusCode")] string? StatusCode,
    [property: JsonPropertyName("message")] string? Message,
    [property: JsonPropertyName("fields")] IReadOnlyList<string>? Fields);

internal sealed record SalesforceMergeRequest(
    [property: JsonPropertyName("masterId")] string MasterId,
    [property: JsonPropertyName("duplicateIds")] IReadOnlyList<string> DuplicateIds);

/// <summary>
/// Lead conversion and record merges, which Salesforce's REST API doesn't have, through the Apex helper
/// <c>SussmanRecordService</c> (deploy it once per org: <c>tooling.DeploySussmanHelpersAsync()</c>).
/// </summary>
public static class SalesforceRecordHelperExtensions
{
    /// <summary>The most duplicates one merge takes (with its master: three records).</summary>
    public const int MaxMergeDuplicates = 2;

    /// <summary>
    /// Converts leads into accounts, contacts and (by default) opportunities, as the API user: one result per lead, in
    /// order; leads Salesforce refuses (e.g. converted already) don't throw: check <see cref="SalesforceLeadConvertResult.IsSuccess"/>.
    /// </summary>
    public static async Task<IReadOnlyList<SalesforceLeadConvertResult>> ConvertLeadsAsync(
        this ISalesforceClient client, IReadOnlyList<SalesforceLeadConvert> leads, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(leads);
        if (leads.Count is 0 or > 100)
        {
            throw new ArgumentException($"A conversion takes between 1 and 100 leads, but {leads.Count} were given.", nameof(leads));
        }

        foreach (var lead in leads)
        {
            CheckId(lead?.LeadId, nameof(leads));
        }

        var results = await CallAsync<List<SalesforceLeadConvertResult>>(client, "sussman/v1/leads/convert", leads.ToList(), cancellationToken).ConfigureAwait(false);
        return results is { } list && list.Count == leads.Count
            ? list
            : throw new InvalidOperationException($"The Sussman helper returned {results?.Count ?? 0} results for {leads.Count} leads.");
    }

    /// <summary>
    /// Merges up to two duplicates into <paramref name="masterId"/> (records of one object: leads, contacts, accounts or
    /// cases), as the API user, all or nothing: the duplicates are deleted, and their related records move to the master.
    /// A merge Salesforce refuses (nothing merged) doesn't throw: check <see cref="SalesforceMergeResult.IsSuccess"/>.
    /// </summary>
    public static async Task<SalesforceMergeResult> MergeAsync(
        this ISalesforceClient client, string masterId, IReadOnlyList<string> duplicateIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        CheckId(masterId, nameof(masterId));
        ArgumentNullException.ThrowIfNull(duplicateIds);
        if (duplicateIds.Count is 0 or > MaxMergeDuplicates)
        {
            throw new ArgumentException($"A merge takes 1 to {MaxMergeDuplicates} duplicates, but {duplicateIds.Count} were given.", nameof(duplicateIds));
        }

        foreach (var id in duplicateIds)
        {
            CheckId(id, nameof(duplicateIds));
        }

        return await CallAsync<SalesforceMergeResult>(client, "sussman/v1/merge", new SalesforceMergeRequest(masterId, duplicateIds.ToList()), cancellationToken).ConfigureAwait(false)
               ?? throw new InvalidOperationException("The Sussman helper returned no merge result.");
    }

    private static async Task<T?> CallAsync<T>(ISalesforceClient client, string path, object body, CancellationToken cancellationToken)
    {
        try
        {
            return await client.CallApexAsync<T>(HttpMethod.Post, path, body, cancellationToken).ConfigureAwait(false);
        }
        catch (SalesforceApiException e) when (e.StatusCode == HttpStatusCode.NotFound && e.ErrorCode == "NOT_FOUND")
        {
            // Salesforce's own: no Apex REST resource at the URL.
            throw new InvalidOperationException(
                "The org doesn't have the Sussman Apex helper (SussmanRecordService), which converts leads and merges records: deploy it once with "
                + "tooling.DeploySussmanHelpersAsync() (Sussman.Salesforce.Tooling), or through your release process.", e);
        }
        catch (SalesforceApiException e) when (e.ErrorCode == "SUSSMAN_UNKNOWN_ENDPOINT")
        {
            // The helper's own: an older version, without this endpoint.
            throw new InvalidOperationException(
                "The org's Sussman Apex helper (SussmanRecordService) is older than this client: deploy the current one with "
                + "tooling.DeploySussmanHelpersAsync(), or through your release process.", e);
        }
    }

    private static void CheckId(string? id, string parameter)
    {
        if (id is not { Length: 15 or 18 } || !id.All(char.IsAsciiLetterOrDigit))
        {
            throw new ArgumentException($"'{id}' isn't a Salesforce record Id (15 or 18 letters and digits).", parameter);
        }
    }
}
