using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace Sussman.Salesforce.Tooling;

/// <summary>A custom field to create (<c>CreateCustomFieldAsync</c>).</summary>
/// <param name="ObjectName">The object, e.g. <c>Account</c> or <c>Invoice__c</c>.</param>
/// <param name="FieldName">The field's API name, ending with <c>__c</c>, e.g. <c>External_Key__c</c>.</param>
/// <param name="Label">The field's label.</param>
/// <param name="Type">The metadata type: <c>Text</c>, <c>Number</c>, <c>Checkbox</c>, <c>Date</c>, <c>DateTime</c>, <c>Email</c>, ...</param>
public sealed record SalesforceCustomField(string ObjectName, string FieldName, string Label, string Type = "Text")
{
    /// <summary>Text length (Text fields: 1 to 255).</summary>
    public int? Length { get; init; }

    /// <summary>Digits and decimals (Number, Currency, Percent fields).</summary>
    public int? Precision { get; init; }

    public int? Scale { get; init; }

    /// <summary>An External ID field: indexed, and usable to upsert by.</summary>
    public bool ExternalId { get; init; }

    public bool Unique { get; init; }

    public bool Required { get; init; }

    /// <summary>Checkbox default (<c>"false"</c>, <c>"true"</c>).</summary>
    public string? DefaultValue { get; init; }

    public string? Description { get; init; }

    /// <summary>Other field metadata (<c>CustomField</c> metadata API names), sent as given.</summary>
    public IReadOnlyDictionary<string, object?>? Metadata { get; init; }
}

/// <summary>Setup tasks over the Tooling API: Change Data Capture, custom fields, field access.</summary>
public static class SalesforceToolingExtensions
{
    private const string ChangeEventsChannel = "ChangeEvents";

    /// <summary>An object's change event entity: <c>Account</c> → <c>AccountChangeEvent</c>, <c>Invoice__c</c> → <c>Invoice__ChangeEvent</c>.</summary>
    internal static string ChangeEventName(string objectName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objectName);
        return objectName.EndsWith("__c", StringComparison.OrdinalIgnoreCase) ? objectName[..^1] + "ChangeEvent" : objectName + "ChangeEvent";
    }

    /// <summary>Whether Change Data Capture is enabled for the object (it's a member of the <c>ChangeEvents</c> channel).</summary>
    public static async Task<bool> IsChangeDataCaptureEnabledAsync(
        this ISalesforceToolingClient tooling, string objectName, CancellationToken cancellationToken = default)
        => await FindChannelMemberAsync(tooling, objectName, cancellationToken).ConfigureAwait(false) != null;

    /// <summary>
    /// Enables Change Data Capture for the object, so its changes are published to <c>/data/{Object}ChangeEvent</c>
    /// (and <c>/data/ChangeEvents</c>). Does nothing if it's enabled already. Orgs have a limit on the number of objects.
    /// </summary>
    /// <returns>True if it was enabled now (events start flowing shortly after), false if it was already.</returns>
    public static async Task<bool> EnableChangeDataCaptureAsync(
        this ISalesforceToolingClient tooling, string objectName, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tooling);
        if (await FindChannelMemberAsync(tooling, objectName, cancellationToken).ConfigureAwait(false) != null)
        {
            return false;
        }

        var entity = ChangeEventName(objectName);
        await tooling.CreateAsync("PlatformEventChannelMember", new Dictionary<string, object?>
        {
            ["FullName"] = $"{ChangeEventsChannel}_{entity}",
            ["Metadata"] = new Dictionary<string, object> { ["eventChannel"] = ChangeEventsChannel, ["selectedEntity"] = entity }
        }, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>Disables Change Data Capture for the object. Does nothing if it isn't enabled.</summary>
    public static async Task DisableChangeDataCaptureAsync(
        this ISalesforceToolingClient tooling, string objectName, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tooling);
        if (await FindChannelMemberAsync(tooling, objectName, cancellationToken).ConfigureAwait(false) is { } id)
        {
            await tooling.DeleteAsync("PlatformEventChannelMember", id, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<string?> FindChannelMemberAsync(ISalesforceToolingClient tooling, string objectName, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tooling);
        var records = await tooling.QueryAsync(
            $"SELECT Id FROM PlatformEventChannelMember WHERE EventChannel = '{ChangeEventsChannel}' AND SelectedEntity = '{Literal(ChangeEventName(objectName))}'",
            cancellationToken).ConfigureAwait(false);
        return records.Select(r => r.GetProperty("Id").GetString()).FirstOrDefault();
    }

    /// <summary>The Id of a managed event subscription (by developer name), or null if it doesn't exist.</summary>
    [Experimental(SalesforceExperimental.ManagedSubscriptions, UrlFormat = SalesforceExperimental.UrlFormat)]
    public static async Task<string?> FindManagedEventSubscriptionAsync(
        this ISalesforceToolingClient tooling, string developerName, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tooling);
        ArgumentException.ThrowIfNullOrWhiteSpace(developerName);
        var records = await tooling.QueryAsync(
            $"SELECT Id FROM ManagedEventSubscription WHERE DeveloperName = '{Literal(developerName)}'", cancellationToken).ConfigureAwait(false);
        return records.Select(r => r.GetProperty("Id").GetString()).FirstOrDefault();
    }

    /// <summary>
    /// Creates a managed event subscription to a topic (<c>/event/Order_Shipped__e</c>, <c>/data/AccountChangeEvent</c>),
    /// for <c>SubscribeManagedAsync</c>: Salesforce then stores the subscription's position. It starts at the latest event
    /// (or the earliest retained one with <paramref name="fromEarliest"/>). Returns its Id.
    /// </summary>
    [Experimental(SalesforceExperimental.ManagedSubscriptions, UrlFormat = SalesforceExperimental.UrlFormat)]
    public static Task<string> CreateManagedEventSubscriptionAsync(
        this ISalesforceToolingClient tooling, string developerName, string topicName, bool fromEarliest = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tooling);
        ArgumentException.ThrowIfNullOrWhiteSpace(developerName);
        ArgumentException.ThrowIfNullOrWhiteSpace(topicName);
        var replay = fromEarliest ? "EARLIEST" : "LATEST";
        return tooling.CreateAsync("ManagedEventSubscription", new Dictionary<string, object?>
        {
            ["FullName"] = developerName,
            ["Metadata"] = new Dictionary<string, object>
            {
                ["label"] = developerName.Replace('_', ' '),
                ["topicName"] = topicName,
                ["defaultReplay"] = replay,
                ["errorRecoveryReplay"] = replay,
                ["state"] = "RUN"
            }
        }, cancellationToken);
    }

    /// <summary>The Id of a custom field (<c>Account</c>, <c>External_Key__c</c>), or null if it doesn't exist.</summary>
    public static async Task<string?> FindCustomFieldAsync(
        this ISalesforceToolingClient tooling, string objectName, string fieldName, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tooling);
        ArgumentException.ThrowIfNullOrWhiteSpace(objectName);
        var (namespacePrefix, developerName) = SplitFieldName(fieldName);

        // Standard objects are named in TableEnumOrId; custom objects by their Id.
        var objects = await tooling.QueryAsync(
            $"SELECT DurableId FROM EntityDefinition WHERE QualifiedApiName = '{Literal(objectName)}'", cancellationToken).ConfigureAwait(false);
        var tables = objects.Select(o => o.GetProperty("DurableId").GetString()).Append(objectName).Distinct().Select(t => $"'{Literal(t!)}'");
        var fields = await tooling.QueryAsync(
            $"SELECT Id FROM CustomField WHERE DeveloperName = '{Literal(developerName)}' AND TableEnumOrId IN ({string.Join(", ", tables)}) "
            + (namespacePrefix == null ? "AND NamespacePrefix = null" : $"AND NamespacePrefix = '{Literal(namespacePrefix)}'"),
            cancellationToken).ConfigureAwait(false);
        return fields.Select(f => f.GetProperty("Id").GetString()).FirstOrDefault();
    }

    /// <summary>
    /// Creates a custom field and returns its Id. New fields are hidden from users until their profile or a permission
    /// set grants access: see <see cref="GrantFieldAccessAsync"/>.
    /// </summary>
    public static Task<string> CreateCustomFieldAsync(
        this ISalesforceToolingClient tooling, SalesforceCustomField field, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tooling);
        ArgumentNullException.ThrowIfNull(field);
        SplitFieldName(field.FieldName);

        var metadata = new Dictionary<string, object?> { ["label"] = field.Label, ["type"] = field.Type };
        void Set(string name, object? value)
        {
            if (value != null)
            {
                metadata[name] = value;
            }
        }

        Set("length", field.Length ?? (string.Equals(field.Type, "Text", StringComparison.OrdinalIgnoreCase) ? 255 : null));
        Set("precision", field.Precision);
        Set("scale", field.Scale);
        Set("externalId", field.ExternalId ? true : null);
        Set("unique", field.Unique ? true : null);
        Set("required", field.Required ? true : null);
        Set("defaultValue", field.DefaultValue ?? (string.Equals(field.Type, "Checkbox", StringComparison.OrdinalIgnoreCase) ? "false" : null));
        Set("description", field.Description);
        foreach (var (name, value) in field.Metadata ?? new Dictionary<string, object?>())
        {
            metadata[name] = value;
        }

        return tooling.CreateAsync("CustomField", new Dictionary<string, object?>
        {
            ["FullName"] = $"{field.ObjectName}.{field.FieldName}",
            ["Metadata"] = metadata
        }, cancellationToken);
    }

    /// <summary>
    /// Grants read (and with <paramref name="edit"/>, edit) access to a field through a permission set, creating the
    /// permission set (by API name) if needed. Assign the permission set with <see cref="AssignPermissionSetAsync"/>.
    /// </summary>
    public static async Task GrantFieldAccessAsync(
        this ISalesforceToolingClient tooling, string permissionSetName, string objectName, string fieldName, bool edit = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tooling);
        var permissionSetId = await EnsurePermissionSetAsync(tooling, permissionSetName, cancellationToken).ConfigureAwait(false);
        var field = $"{objectName}.{fieldName}";
        var existing = await DataQueryAsync(tooling,
            $"SELECT Id FROM FieldPermissions WHERE ParentId = '{Literal(permissionSetId)}' AND Field = '{Literal(field)}'", cancellationToken).ConfigureAwait(false);
        var permissions = new Dictionary<string, object> { ["PermissionsRead"] = true, ["PermissionsEdit"] = edit };
        if (existing.FirstOrDefault() is { ValueKind: JsonValueKind.Object } record)
        {
            await tooling.SendDataAsync(HttpMethod.Patch, $"sobjects/FieldPermissions/{record.GetProperty("Id").GetString()}", permissions, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        permissions["ParentId"] = permissionSetId;
        permissions["SobjectType"] = objectName;
        permissions["Field"] = field;
        await tooling.SendDataAsync(HttpMethod.Post, "sobjects/FieldPermissions", permissions, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Grants read, create, edit and delete access to an object through a permission set, creating the permission set (by
    /// API name) if needed. Assign the permission set with <see cref="AssignPermissionSetAsync"/>.
    /// </summary>
    public static async Task GrantObjectAccessAsync(
        this ISalesforceToolingClient tooling, string permissionSetName, string objectName, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tooling);
        ArgumentException.ThrowIfNullOrWhiteSpace(objectName);
        var permissionSetId = await EnsurePermissionSetAsync(tooling, permissionSetName, cancellationToken).ConfigureAwait(false);
        var existing = await DataQueryAsync(tooling,
            $"SELECT Id FROM ObjectPermissions WHERE ParentId = '{Literal(permissionSetId)}' AND SobjectType = '{Literal(objectName)}'", cancellationToken).ConfigureAwait(false);
        var permissions = new Dictionary<string, object>
        {
            ["PermissionsRead"] = true, ["PermissionsCreate"] = true, ["PermissionsEdit"] = true, ["PermissionsDelete"] = true
        };
        if (existing.FirstOrDefault() is { ValueKind: JsonValueKind.Object } record)
        {
            await tooling.SendDataAsync(HttpMethod.Patch, $"sobjects/ObjectPermissions/{record.GetProperty("Id").GetString()}", permissions, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        permissions["ParentId"] = permissionSetId;
        permissions["SobjectType"] = objectName;
        await tooling.SendDataAsync(HttpMethod.Post, "sobjects/ObjectPermissions", permissions, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Assigns a permission set (by API name) to a user, the API user by default. Does nothing if it's assigned already.</summary>
    public static async Task AssignPermissionSetAsync(
        this ISalesforceToolingClient tooling, string permissionSetName, string? userId = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tooling);
        var permissionSetId = await EnsurePermissionSetAsync(tooling, permissionSetName, cancellationToken).ConfigureAwait(false);
        userId ??= await tooling.GetUserIdAsync(cancellationToken).ConfigureAwait(false);
        var existing = await DataQueryAsync(tooling,
            $"SELECT Id FROM PermissionSetAssignment WHERE PermissionSetId = '{Literal(permissionSetId)}' AND AssigneeId = '{Literal(userId)}'",
            cancellationToken).ConfigureAwait(false);
        if (existing.Count == 0)
        {
            await tooling.SendDataAsync(HttpMethod.Post, "sobjects/PermissionSetAssignment",
                new Dictionary<string, object> { ["PermissionSetId"] = permissionSetId, ["AssigneeId"] = userId }, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<string> EnsurePermissionSetAsync(ISalesforceToolingClient tooling, string name, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var existing = await DataQueryAsync(tooling, $"SELECT Id FROM PermissionSet WHERE Name = '{Literal(name)}'", cancellationToken).ConfigureAwait(false);
        if (existing.FirstOrDefault() is { ValueKind: JsonValueKind.Object } record)
        {
            return record.GetProperty("Id").GetString()!;
        }

        var created = await tooling.SendDataAsync(HttpMethod.Post, "sobjects/PermissionSet",
            new Dictionary<string, object> { ["Name"] = name, ["Label"] = name.Replace('_', ' ') }, cancellationToken).ConfigureAwait(false);
        return created is { ValueKind: JsonValueKind.Object } body && body.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
            ? id.GetString()!
            : throw new SalesforceException($"Salesforce didn't return the new permission set '{name}''s Id.");
    }

    private static async Task<IReadOnlyList<JsonElement>> DataQueryAsync(ISalesforceToolingClient tooling, string soql, CancellationToken cancellationToken)
    {
        var all = new List<JsonElement>();
        var next = "query?q=" + Uri.EscapeDataString(soql);
        while (next != null)
        {
            var result = await tooling.SendDataAsync(HttpMethod.Get, next, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (result is not { } body || !body.TryGetProperty("records", out var records))
            {
                break;
            }

            all.AddRange(records.EnumerateArray());

            // nextRecordsUrl is server-relative (/services/data/v67.0/query/01g...-2000): relative to the data API, it's query/....
            next = body.TryGetProperty("nextRecordsUrl", out var url) && url.GetString() is { } nextUrl && nextUrl.IndexOf("/query/", StringComparison.Ordinal) is var at and >= 0
                ? nextUrl[(at + 1)..]
                : null;
        }

        return all;
    }

    /// <summary>A custom field's namespace (<c>acme</c> in <c>acme__Key__c</c>, null without one) and developer name (<c>Key</c>).</summary>
    private static (string? Namespace, string DeveloperName) SplitFieldName(string fieldName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fieldName);
        if (!fieldName.EndsWith("__c", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"'{fieldName}' isn't a custom field name: custom fields end with __c.", nameof(fieldName));
        }

        var parts = fieldName[..^3].Split("__");
        return parts.Length == 2 ? (parts[0], parts[1]) : (null, fieldName[..^3]);
    }

    private static string Literal(string value) => value.Replace("\\", "\\\\").Replace("'", "\\'");
}
