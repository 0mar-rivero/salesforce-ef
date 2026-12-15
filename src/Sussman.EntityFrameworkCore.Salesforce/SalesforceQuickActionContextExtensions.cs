using Sussman.EntityFrameworkCore.Salesforce;
using Sussman.Salesforce.Rest;

namespace Microsoft.EntityFrameworkCore;

/// <summary>Quick actions on records, by entity (see <see cref="ISalesforceClient.InvokeQuickActionAsync"/>).</summary>
public static class SalesforceQuickActionContextExtensions
{
    /// <summary>
    /// Runs a quick action on <paramref name="entity"/>'s record, as the API user, e.g.
    /// <c>await context.InvokeQuickActionAsync(account, "LogACall", new Dictionary&lt;string, object?&gt; { ["Subject"] = "Call" })</c>:
    /// a global action (<c>LogACall</c>, <c>NewTask</c>) or one of its object's (<c>Account.Update_Rating</c>), with the
    /// fields of <paramref name="record"/>. Returns the created or updated record's Id.
    /// </summary>
    /// <remarks>
    /// The action's default values aren't filled in (see <see cref="ISalesforceClient.GetQuickActionDefaultsAsync"/>). An
    /// action that updates the entity's record changes it in Salesforce only: reload the entity to see it.
    /// </remarks>
    public static Task<SalesforceQuickActionResult> InvokeQuickActionAsync(
        this DbContext context,
        object entity,
        string actionName,
        IReadOnlyDictionary<string, object?>? record = null,
        CancellationToken cancellationToken = default)
    {
        var recordId = SalesforceEntityIds.RecordId(context, entity, "no quick action can run on it");
        ArgumentException.ThrowIfNullOrWhiteSpace(actionName);
        return context.Database.GetSalesforceClient().InvokeQuickActionAsync(
            actionName, recordId, record ?? new Dictionary<string, object?>(), cancellationToken);
    }
}
