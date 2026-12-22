namespace Sussman.Salesforce.Soap;

/// <summary>A lead to convert (see <see cref="ISalesforceSoapClient.ConvertLeadsAsync"/>).</summary>
/// <param name="LeadId">The lead's Id.</param>
public sealed record SalesforceLeadConvert(string LeadId)
{
    /// <summary>An existing account to convert into (null: a new one, named after the lead's company).</summary>
    public string? AccountId { get; init; }

    /// <summary>An existing contact (on <see cref="AccountId"/>) to merge the lead into (null: a new one).</summary>
    public string? ContactId { get; init; }

    /// <summary>The new records' owner (null: the lead's).</summary>
    public string? OwnerId { get; init; }

    /// <summary>
    /// The converted status's API name (<c>LeadStatus.ApiName</c>, not its label; null: the org's first converted status).
    /// </summary>
    public string? ConvertedStatus { get; init; }

    /// <summary>Whether an opportunity is created too (Salesforce's default).</summary>
    public bool CreateOpportunity { get; init; } = true;

    /// <summary>The new opportunity's name (null: the company's).</summary>
    public string? OpportunityName { get; init; }

    /// <summary>Whether the new owner gets an email.</summary>
    public bool SendNotificationEmail { get; init; }

    /// <summary>Whether the lead's source replaces an existing contact's.</summary>
    public bool OverwriteLeadSource { get; init; }
}

/// <summary>The outcome of converting a lead: the account, contact and opportunity it became, or why it wasn't converted.</summary>
public sealed record SalesforceLeadConvertResult
{
    public required string LeadId { get; init; }

    public bool IsSuccess { get; init; }

    public string? AccountId { get; init; }

    public string? ContactId { get; init; }

    public string? OpportunityId { get; init; }

    public IReadOnlyList<SalesforceError> Errors { get; init; } = [];
}

/// <summary>A merge: up to two duplicates of one object (leads, contacts, accounts or cases) into a master record.</summary>
/// <param name="ObjectName">The records' object, e.g. <c>Account</c>.</param>
/// <param name="MasterId">The record kept.</param>
/// <param name="DuplicateIds">The records merged into it (deleted, their related records moved to the master).</param>
public sealed record SalesforceMerge(string ObjectName, string MasterId, IReadOnlyList<string> DuplicateIds);

/// <summary>The outcome of a merge: the duplicates merged, and the related records moved to the master.</summary>
public sealed record SalesforceMergeResult(
    string MasterId, bool IsSuccess, IReadOnlyList<string> MergedIds, IReadOnlyList<string> UpdatedRelatedIds, IReadOnlyList<SalesforceError> Errors);

/// <summary>The outcome of restoring a record from the Recycle Bin.</summary>
public sealed record SalesforceUndeleteResult(string Id, bool IsSuccess, IReadOnlyList<SalesforceError> Errors);

/// <summary>What the org's duplicate rules say about one record (see <see cref="ISalesforceSoapClient.FindDuplicatesAsync"/>).</summary>
/// <param name="IsSuccess">Whether the rules ran (not: whether duplicates were found).</param>
/// <param name="Rules">The active duplicate rules that apply to the record, each with its matches.</param>
public sealed record SalesforceDuplicateResult(bool IsSuccess, IReadOnlyList<SalesforceDuplicateRule> Rules, IReadOnlyList<SalesforceError> Errors)
{
    /// <summary>The records matched, by any rule.</summary>
    public IReadOnlyList<SalesforceDuplicateMatch> Matches => Rules.SelectMany(r => r.Matches).ToList();
}

/// <summary>A duplicate rule's verdict on a record.</summary>
/// <param name="Name">The rule's developer name, e.g. <c>Standard_Account_Duplicate_Rule</c>.</param>
/// <param name="ObjectName">The object it applies to.</param>
/// <param name="AllowSave">Whether the rule lets the record be saved despite its matches (it alerts rather than blocks).</param>
/// <param name="Message">The rule's message to users, if any.</param>
/// <param name="Matches">The records its matching rules found.</param>
public sealed record SalesforceDuplicateRule(string Name, string? ObjectName, bool AllowSave, string? Message, IReadOnlyList<SalesforceDuplicateMatch> Matches);

/// <summary>A record a matching rule found as a duplicate.</summary>
/// <param name="Id">The matching record's Id.</param>
/// <param name="ObjectName">Its object.</param>
/// <param name="MatchingRule">The matching rule's developer name, e.g. <c>Standard_Account_Match_Rule_v1_0</c>.</param>
/// <param name="Confidence">How sure the match is, from 0 to 100 (fuzzy rules), if given.</param>
public sealed record SalesforceDuplicateMatch(string Id, string? ObjectName, string? MatchingRule, double? Confidence);
