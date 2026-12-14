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
        var recordId = SalesforceEntityIds.RecordId(context, entity, "it can't be submitted for approval");
        if (skipEntryCriteria && process == null)
        {
            throw new ArgumentException("skipEntryCriteria needs the process to submit to: pass its developer name or Id.", nameof(skipEntryCriteria));
        }

        var request = new SalesforceApprovalRequest(
            SalesforceApprovalAction.Submit, recordId, comments, nextApproverIds, process, skipEntryCriteria ? true : null);
        return await ProcessAsync(context, request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Approves <paramref name="entity"/>'s pending approval step (its oldest pending work item), as the API user, which
    /// must be able to (an assigned approver, or an administrator), e.g. <c>await context.ApproveAsync(opportunity, "OK")</c>.
    /// </summary>
    /// <remarks>Fails with an <see cref="InvalidOperationException"/> when the record has no pending approval.</remarks>
    /// <param name="nextApproverIds">The next step's approver, where the process lets the approver choose.</param>
    public static async Task<SalesforceApprovalResult> ApproveAsync(
        this DbContext context, object entity, string? comments = null, IReadOnlyList<string>? nextApproverIds = null, CancellationToken cancellationToken = default)
    {
        var workitemId = await PendingWorkitemAsync(context, entity, "approved", cancellationToken).ConfigureAwait(false);
        return await ProcessAsync(context, new SalesforceApprovalRequest(SalesforceApprovalAction.Approve, workitemId, comments, nextApproverIds), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Rejects <paramref name="entity"/>'s pending approval step, as the API user (see <see cref="ApproveAsync"/>).</summary>
    public static async Task<SalesforceApprovalResult> RejectAsync(
        this DbContext context, object entity, string? comments = null, CancellationToken cancellationToken = default)
    {
        var workitemId = await PendingWorkitemAsync(context, entity, "rejected", cancellationToken).ConfigureAwait(false);
        return await ProcessAsync(context, new SalesforceApprovalRequest(SalesforceApprovalAction.Reject, workitemId, comments), cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<SalesforceApprovalResult> ProcessAsync(DbContext context, SalesforceApprovalRequest request, CancellationToken cancellationToken)
        => (await context.Database.GetSalesforceClient().ProcessApprovalsAsync([request], cancellationToken).ConfigureAwait(false)).Single();

    private static async Task<string> PendingWorkitemAsync(DbContext context, object entity, string action, CancellationToken cancellationToken)
    {
        var recordId = SalesforceEntityIds.RecordId(context, entity, $"it can't be {action}");
        var soql = "SELECT Id FROM ProcessInstanceWorkitem WHERE ProcessInstance.TargetObjectId = '" + recordId
                   + "' AND ProcessInstance.Status = 'Pending' ORDER BY CreatedDate, Id LIMIT 1";
        var result = await context.Database.GetSalesforceClient().ExecuteSoqlAsync(soql, cancellationToken).ConfigureAwait(false);
        return result.Records.Select(r => r.TryGetProperty("Id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null).FirstOrDefault(id => id != null)
               ?? throw new InvalidOperationException(
                   $"The '{context.Entry(entity).Metadata.DisplayName()}' record '{recordId}' has no pending approval to be {action}: submit it first "
                   + "(SubmitForApprovalAsync), or check that the API user can see its approval.");
    }
}
