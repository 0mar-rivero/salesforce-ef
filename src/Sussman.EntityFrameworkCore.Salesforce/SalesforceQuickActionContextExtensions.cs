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
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentException.ThrowIfNullOrWhiteSpace(actionName);
        if (actionName.IndexOf('.', StringComparison.Ordinal) is > 0 and var dot
            && context.Model.FindEntityType(entity.GetType()) is { } entityType
            && entityType.GetSalesforceObjectName() is var objectName
            && !string.Equals(actionName[..dot], objectName, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"'{actionName}' is an action of the {actionName[..dot]} object, but '{entityType.DisplayName()}' is a {objectName}: "
                + $"run one of {objectName}'s actions ('{objectName}.Name') or a global one (e.g. 'LogACall').", nameof(actionName));
        }

        var recordId = SalesforceEntityIds.RecordId(context, entity, "no quick action can run on it");
        return context.Database.GetSalesforceClient().InvokeQuickActionAsync(
            actionName, recordId, record ?? new Dictionary<string, object?>(), cancellationToken);
    }
}
