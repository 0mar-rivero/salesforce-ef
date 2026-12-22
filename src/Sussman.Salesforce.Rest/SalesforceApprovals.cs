using System.Text.Json.Serialization;

namespace Sussman.Salesforce.Rest;

/// <summary>What an approval request does (see <see cref="ISalesforceClient.ProcessApprovalsAsync"/>).</summary>
public enum SalesforceApprovalAction
{
    /// <summary>Submits a record for approval (its <see cref="SalesforceApprovalRequest.ContextId"/> is the record's Id).</summary>
    Submit,

    /// <summary>Approves a pending work item (its <see cref="SalesforceApprovalRequest.ContextId"/> is the work item's Id, <c>04i...</c>).</summary>
    Approve,

    /// <summary>Rejects a pending work item.</summary>
    Reject
}

/// <summary>
/// An approval request: submit a record, or approve or reject a work item, e.g.
/// <c>new SalesforceApprovalRequest { Action = SalesforceApprovalAction.Submit, ContextId = opportunityId }</c>.
/// </summary>
public sealed record SalesforceApprovalRequest
{
    /// <summary>Submit, Approve or Reject.</summary>
    public required SalesforceApprovalAction Action { get; init; }

    /// <summary>The record's Id to submit; the work item's (<c>ProcessInstanceWorkitem</c>) to approve or reject.</summary>
    public required string ContextId { get; init; }

    /// <summary>The comments, as approvers see them.</summary>
    public string? Comments { get; init; }

    /// <summary>The next approver, where the process lets the submitter or approver choose; empty (not sent) otherwise.</summary>
    public IReadOnlyList<string> NextApproverIds { get; init; } = [];

    /// <summary>The approval process to submit to (its developer name or Id), rather than the first whose criteria the record meets.</summary>
    public string? ProcessDefinitionNameOrId { get; init; }

    /// <summary>With <see cref="ProcessDefinitionNameOrId"/>, submits even if the record doesn't meet the process's criteria.</summary>
    public bool? SkipEntryCriteria { get; init; }
}

/// <summary>The outcome of an approval request.</summary>
public sealed record SalesforceApprovalResult
{
    /// <summary>Whether it was applied.</summary>
    public bool IsSuccess { get; init; }

    /// <summary>The record's Id.</summary>
    public string? EntityId { get; init; }

    /// <summary>The approval's process instance (<c>04g...</c>).</summary>
    public string? InstanceId { get; init; }

    /// <summary>Its status after the request: <c>Pending</c>, <c>Approved</c>, <c>Rejected</c>, ...</summary>
    public string? InstanceStatus { get; init; }

    /// <summary>The work items it created (the next step's, for its approvers).</summary>
    public IReadOnlyList<string> NewWorkitemIds { get; init; } = [];

    /// <summary>The users (or queues) the new work items are assigned to.</summary>
    public IReadOnlyList<string> ActorIds { get; init; } = [];

    /// <summary>Why it wasn't applied.</summary>
    public IReadOnlyList<SalesforceError> Errors { get; init; } = [];
}

/// <summary>A record's pending approval step for one approver (a <c>ProcessInstanceWorkitem</c>).</summary>
/// <param name="Id">The work item's Id (<c>04i...</c>), which approval requests take.</param>
/// <param name="ActorId">The user or queue it's assigned to.</param>
/// <param name="CreatedDate">When the step was reached.</param>
public sealed record SalesforceApprovalWorkitem(string Id, string? ActorId, DateTimeOffset CreatedDate);

/// <summary>An active approval process (see <see cref="ISalesforceClient.GetApprovalProcessesAsync"/>).</summary>
/// <param name="Id">Its Id (<c>04a...</c>, 15 characters), as <see cref="SalesforceApprovalRequest.ProcessDefinitionNameOrId"/> takes it.</param>
/// <param name="Name">Its label, as Setup shows it: not its developer name, and not accepted by <see cref="SalesforceApprovalRequest.ProcessDefinitionNameOrId"/> (pass <paramref name="Id"/>).</param>
/// <param name="Object">The object whose records it approves.</param>
/// <param name="SortOrder">The order in which Salesforce tries the object's processes on submission.</param>
/// <param name="Description">Its description.</param>
public sealed record SalesforceApprovalProcess(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("object")] string Object,
    [property: JsonPropertyName("sortOrder")] int SortOrder = 0,
    [property: JsonPropertyName("description")] string? Description = null);
