using System.Text.Json;
using Sussman.EntityFrameworkCore.Salesforce;
using Sussman.Salesforce.Rest;

namespace Microsoft.EntityFrameworkCore;

/// <summary>Approval processes on records, by entity: submit, approve and reject (see <see cref="ISalesforceClient.ProcessApprovalsAsync"/>).</summary>
public static class SalesforceApprovalContextExtensions
{
    /// <summary>
    /// Submits <paramref name="entity"/>'s record for approval, as the API user, e.g.
    /// <c>await context.SubmitForApprovalAsync(opportunity, "Discount over 20%")</c>: to the first of its object's active
    /// approval processes whose entry criteria it meets, or to <paramref name="process"/> (its developer name or Id).
    /// </summary>
    /// <remarks>
    /// Fails with Salesforce's error (a <c>SalesforceApiException</c>, e.g. <c>NO_APPLICABLE_PROCESS</c>) when no process
    /// applies. Submitting may lock the record and run field updates: reload the entity to see them.
    /// </remarks>
    /// <param name="skipEntryCriteria">With <paramref name="process"/>, submits even if the record doesn't meet its entry criteria.</param>
    /// <param name="nextApproverIds">The first approver, where the process lets the submitter choose.</param>
    public static async Task<SalesforceApprovalResult> SubmitForApprovalAsync(
        this DbContext context,
        object entity,
        string? comments = null,
        string? process = null,
        bool skipEntryCriteria = false,
        IReadOnlyList<string>? nextApproverIds = null,
        CancellationToken cancellationToken = default)
    {
        if (skipEntryCriteria && string.IsNullOrWhiteSpace(process))
        {
            throw new ArgumentException("skipEntryCriteria needs the process to submit to: pass its developer name or Id.", nameof(skipEntryCriteria));
        }

        var recordId = SalesforceEntityIds.RecordId(context, entity, "it can't be submitted for approval");
        var request = new SalesforceApprovalRequest
        {
            Action = SalesforceApprovalAction.Submit,
            ContextId = recordId,
            Comments = comments,
            NextApproverIds = nextApproverIds ?? [],
            ProcessDefinitionNameOrId = process,
            SkipEntryCriteria = skipEntryCriteria ? true : null
        };
        return await ProcessAsync(context, request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Approves <paramref name="entity"/>'s pending approval step, as the API user, which must be able to (its assigned
    /// approver, or an administrator), e.g. <c>await context.ApproveAsync(opportunity, "OK")</c>.
    /// </summary>
    /// <remarks>
    /// A step with several approvers (each with a work item) needs <paramref name="workitemId"/>: the one to act on, from
    /// <see cref="GetPendingApprovalsAsync"/>. Fails with an <see cref="InvalidOperationException"/> when nothing is pending,
    /// or with Salesforce's error when it refuses.
    /// </remarks>
    /// <param name="nextApproverIds">The next step's approver, where the process lets the approver choose.</param>
    public static async Task<SalesforceApprovalResult> ApproveAsync(
        this DbContext context, object entity, string? comments = null, IReadOnlyList<string>? nextApproverIds = null, string? workitemId = null,
        CancellationToken cancellationToken = default)
    {
        workitemId ??= await PendingWorkitemAsync(context, entity, "approved", cancellationToken).ConfigureAwait(false);
        var request = new SalesforceApprovalRequest
        {
            Action = SalesforceApprovalAction.Approve,
            ContextId = workitemId,
            Comments = comments,
            NextApproverIds = nextApproverIds ?? []
        };
        return await ProcessAsync(context, request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Rejects <paramref name="entity"/>'s pending approval step, as the API user (see <see cref="ApproveAsync"/>).</summary>
    public static async Task<SalesforceApprovalResult> RejectAsync(
        this DbContext context, object entity, string? comments = null, string? workitemId = null, CancellationToken cancellationToken = default)
    {
        workitemId ??= await PendingWorkitemAsync(context, entity, "rejected", cancellationToken).ConfigureAwait(false);
        var request = new SalesforceApprovalRequest { Action = SalesforceApprovalAction.Reject, ContextId = workitemId, Comments = comments };
        return await ProcessAsync(context, request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// <paramref name="entity"/>'s pending approval steps, one per approver (its work items), oldest first: empty when
    /// nothing is pending (or the API user can't see it).
    /// </summary>
    public static async Task<IReadOnlyList<SalesforceApprovalWorkitem>> GetPendingApprovalsAsync(
        this DbContext context, object entity, CancellationToken cancellationToken = default)
    {
        var recordId = SalesforceEntityIds.RecordId(context, entity, "it has no approvals");
        var soql = "SELECT Id, ActorId, CreatedDate FROM ProcessInstanceWorkitem WHERE ProcessInstance.TargetObjectId = '" + recordId
                   + "' AND ProcessInstance.Status = 'Pending' ORDER BY CreatedDate, Id";
        var result = await context.Database.GetSalesforceClient().ExecuteSoqlAsync(soql, cancellationToken).ConfigureAwait(false);
        return result.Records
            .Where(r => String(r, "Id") != null)
            .Select(r => new SalesforceApprovalWorkitem(
                String(r, "Id")!,
                String(r, "ActorId"),
                String(r, "CreatedDate") is { } created
                && DateTimeOffset.TryParse(created.Replace("+0000", "Z", StringComparison.Ordinal), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var date)
                    ? date
                    : default))
            .ToList();

        static string? String(JsonElement record, string name)
            => record.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    // One request: refused (success false), it fails with Salesforce's errors as the API's own refusals do.
    private static async Task<SalesforceApprovalResult> ProcessAsync(DbContext context, SalesforceApprovalRequest request, CancellationToken cancellationToken)
    {
        var result = (await context.Database.GetSalesforceClient().ProcessApprovalsAsync([request], cancellationToken).ConfigureAwait(false)).Single();
        return result.IsSuccess
            ? result
            : throw new Sussman.Salesforce.SalesforceApiException(null,
                result.Errors.Count > 0 ? result.Errors : [new Sussman.Salesforce.SalesforceError("APPROVAL_FAILED", "Salesforce didn't apply the approval request, and gave no reason.")]);
    }

    private static async Task<string> PendingWorkitemAsync(DbContext context, object entity, string action, CancellationToken cancellationToken)
    {
        var pending = await GetPendingApprovalsAsync(context, entity, cancellationToken).ConfigureAwait(false);
        return pending switch
        {
            [var only] => only.Id,
            [] => throw new InvalidOperationException(
                $"The '{context.Entry(entity).Metadata.DisplayName()}' record has no pending approval to be {action}: submit it first "
                + "(SubmitForApprovalAsync), or check that the API user can see its approval."),
            _ => throw new InvalidOperationException(
                $"The '{context.Entry(entity).Metadata.DisplayName()}' record's pending step has {pending.Count} approvers' work items "
                + $"({string.Join(", ", pending.Select(w => $"{w.Id} for {w.ActorId}"))}): pass the one to act on (workitemId).")
        };
    }
}
