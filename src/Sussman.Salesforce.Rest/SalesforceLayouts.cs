using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sussman.Salesforce.Rest;

/// <summary>A record page layout of an object (see <see cref="ISalesforceClient.DescribeLayoutAsync"/>).</summary>
/// <param name="Id">The layout's Id (<c>00h...</c>).</param>
/// <param name="DetailSections">Its sections when a record is viewed, in order (with read-only ones such as "System Information").</param>
/// <param name="EditSections">Its sections when a record is created or edited, in order.</param>
public sealed record SalesforceLayout(
    string Id,
    IReadOnlyList<SalesforceLayoutSection> DetailSections,
    IReadOnlyList<SalesforceLayoutSection> EditSections);

/// <summary>A section of a page layout, or a quick action's form.</summary>
/// <param name="Heading">Its heading, e.g. "Account Information"; <c>null</c> for a quick action's form.</param>
/// <param name="Columns">How many columns it lays its fields out in.</param>
/// <param name="Items">Its fields, row by row. Blank spaces and items without fields (custom links, canvas apps) are left out.</param>
public sealed record SalesforceLayoutSection(string? Heading, int Columns, IReadOnlyList<SalesforceLayoutItem> Items);

/// <summary>A labelled item of a layout: usually one field.</summary>
/// <param name="Label">Its label, e.g. "Account Name".</param>
/// <param name="FieldNames">
/// The API names of the fields it shows, e.g. <c>Name</c>; several for a combined item (<c>CreatedById</c> and <c>CreatedDate</c>
/// in "Created By"). An address is its compound field, e.g. <c>BillingAddress</c>.
/// </param>
/// <param name="Required">Whether the layout requires a value.</param>
/// <param name="ReadOnly">Whether the layout shows it but can't change it, neither when creating nor editing (e.g. <c>CreatedById</c>, the owner).</param>
public sealed record SalesforceLayoutItem(string? Label, IReadOnlyList<string> FieldNames, bool Required, bool ReadOnly);

/// <summary>A quick action available on an object (see <see cref="ISalesforceClient.GetQuickActionsAsync"/>).</summary>
/// <param name="Name">
/// Its name, which the other quick action methods take: a global action's, e.g. <c>LogACall</c> or <c>NewTask</c>, or
/// an object-specific one's, prefixed by its object, e.g. <c>Account.Update_Rating</c>.
/// </param>
/// <param name="Label">Its label, e.g. "Log a Call".</param>
/// <param name="Type">What it does: <c>Create</c>, <c>Update</c>, <c>LogACall</c>, <c>SendEmail</c>, <c>Flow</c>, <c>Post</c>, ...</param>
public sealed record SalesforceQuickAction(string Name, string Label, string Type);

/// <summary>A quick action's definition (see <see cref="ISalesforceClient.DescribeQuickActionAsync"/>).</summary>
public sealed record SalesforceQuickActionDescription
{
    /// <summary>Its name.</summary>
    public required string Name { get; init; }

    /// <summary>Its label.</summary>
    public required string Label { get; init; }

    /// <summary>What it does (see <see cref="SalesforceQuickAction.Type"/>).</summary>
    public required string Type { get; init; }

    /// <summary>The object of the record it creates or updates, e.g. <c>Task</c>; <c>null</c> for actions that don't save one.</summary>
    public string? TargetObjectName { get; init; }

    /// <summary>The object it's defined on, for an object-specific action; <c>null</c> for a global one.</summary>
    public string? ContextObjectName { get; init; }

    /// <summary>The field of the target record that it sets to the context record, e.g. <c>AccountId</c>, where it has one.</summary>
    public string? TargetParentField { get; init; }

    /// <summary>The fields of its form, row by row.</summary>
    public IReadOnlyList<SalesforceLayoutItem> Fields { get; init; } = [];
}

/// <summary>The result of running a quick action (see <see cref="ISalesforceClient.InvokeQuickActionAsync"/>).</summary>
public sealed record SalesforceQuickActionResult
{
    /// <summary>The Id of the record it created or updated.</summary>
    public string? Id { get; init; }

    /// <summary>Whether it succeeded (a refused action fails the call with Salesforce's error instead).</summary>
    public bool IsSuccess { get; init; }

    /// <summary>Whether it created the record (<c>false</c> when it updated one).</summary>
    public bool Created { get; init; }

    /// <summary>Salesforce's message, e.g. "Task created.".</summary>
    public string? SuccessMessage { get; init; }

    /// <summary>The Chatter feed items it posted, e.g. for a logged call.</summary>
    public IReadOnlyList<string> FeedItemIds { get; init; } = [];

    /// <summary>Its errors, if any.</summary>
    public IReadOnlyList<SalesforceError> Errors { get; init; } = [];
}

public sealed partial class SalesforceClient
{
    public async Task<SalesforceLayout> DescribeLayoutAsync(string objectName, string? recordTypeId = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objectName);
        if (recordTypeId != null)
        {
            RequireId(recordTypeId, nameof(recordTypeId));
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"sobjects/{EscapeSegment(objectName)}/describe/layouts/{EscapeSegment(recordTypeId)}");
            using var response = await SendAsync(request, sync: false, cancellationToken).ConfigureAwait(false);
            var layout = await ReadJsonAsync<LayoutDto>(response, sync: false, cancellationToken).ConfigureAwait(false)
                         ?? throw new InvalidOperationException($"Received an empty layout of '{objectName}' from Salesforce.");
            return ToLayout(layout);
        }

        // Every layout the API user has (one per record type assigned to it): the default record type's.
        using (var request = new HttpRequestMessage(HttpMethod.Get, $"sobjects/{EscapeSegment(objectName)}/describe/layouts/"))
        {
            using var response = await SendAsync(request, sync: false, cancellationToken).ConfigureAwait(false);
            var layouts = await ReadJsonAsync<LayoutsDto>(response, sync: false, cancellationToken).ConfigureAwait(false);
            var all = layouts?.Layouts ?? [];
            var defaultId = layouts?.RecordTypeMappings?.FirstOrDefault(m => m.DefaultRecordTypeMapping)?.LayoutId;
            var layout = all.FirstOrDefault(l => defaultId != null && l.Id == defaultId) ?? all.FirstOrDefault()
                         ?? throw new InvalidOperationException($"'{objectName}' has no page layout the API user can see.");
            return ToLayout(layout);
        }
    }

    public async Task<IReadOnlyList<SalesforceQuickAction>> GetQuickActionsAsync(string objectName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objectName);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"sobjects/{EscapeSegment(objectName)}/quickActions");
        using var response = await SendAsync(request, sync: false, cancellationToken).ConfigureAwait(false);
        var actions = await ReadJsonAsync<List<QuickActionDto>>(response, sync: false, cancellationToken).ConfigureAwait(false) ?? [];
        // The Chatter publisher's actions (FeedItem.TextPost, ...) are listed without resources: none of their paths exists.
        return actions
            .Where(a => !string.IsNullOrEmpty(a.Name) && a.Urls is { Count: > 0 })
            .Select(a => new SalesforceQuickAction(a.Name!, a.Label ?? a.Name!, a.Type ?? ""))
            .ToList();
    }

    public async Task<SalesforceQuickActionDescription> DescribeQuickActionAsync(string actionName, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, QuickActionPath(actionName) + "/describe");
        using var response = await SendAsync(request, sync: false, cancellationToken).ConfigureAwait(false);
        var action = await ReadJsonAsync<QuickActionDescriptionDto>(response, sync: false, cancellationToken).ConfigureAwait(false)
                     ?? throw new InvalidOperationException($"Received an empty description of quick action '{actionName}' from Salesforce.");
        return new SalesforceQuickActionDescription
        {
            Name = action.Name ?? actionName,
            Label = action.Label ?? actionName,
            Type = action.Type ?? "",
            TargetObjectName = action.TargetSobjectType,
            ContextObjectName = action.ContextSobjectType,
            TargetParentField = action.TargetParentField,
            Fields = action.Layout is { } layout ? ToSection(layout).Items : []
        };
    }

    public async Task<IReadOnlyDictionary<string, JsonElement>> GetQuickActionDefaultsAsync(
        string actionName, string? contextId = null, CancellationToken cancellationToken = default)
    {
        var path = QuickActionPath(actionName) + "/defaultValues";
        if (contextId != null)
        {
            RequireId(contextId, nameof(contextId));
            path += "/" + EscapeSegment(contextId);
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        using var response = await SendAsync(request, sync: false, cancellationToken).ConfigureAwait(false);
        var record = await ReadJsonAsync<Dictionary<string, JsonElement>>(response, sync: false, cancellationToken).ConfigureAwait(false) ?? [];
        record.Remove("attributes");
        return record;
    }

    public async Task<SalesforceQuickActionResult> InvokeQuickActionAsync(
        string actionName, string? contextId, IReadOnlyDictionary<string, object?> record, CancellationToken cancellationToken = default)
    {
        var path = QuickActionPath(actionName);
        ArgumentNullException.ThrowIfNull(record);
        if (contextId != null)
        {
            RequireId(contextId, nameof(contextId));
        }
        else if (actionName.Contains('.', StringComparison.Ordinal))
        {
            // Its defaults can be read without one (verified against an org); it can only run on a record.
            throw new ArgumentException(
                $"'{actionName}' is an action of the {actionName[..actionName.IndexOf('.', StringComparison.Ordinal)]} object: pass the record to run it on (contextId).",
                nameof(contextId));
        }

        // A POST: never retried (a lost response may have run the action already).
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(new QuickActionRequestDto(contextId, record), QuickActionSerializerOptions.Info<QuickActionRequestDto>())
        };
        using var response = await SendAsync(request, sync: false, cancellationToken).ConfigureAwait(false);
        var result = await ReadJsonAsync<QuickActionResultDto>(response, sync: false, cancellationToken).ConfigureAwait(false)
                     ?? throw new InvalidOperationException($"Received an empty result of quick action '{actionName}' from Salesforce.");
        return new SalesforceQuickActionResult
        {
            Id = result.Id,
            IsSuccess = result.Success,
            Created = result.Created ?? false,
            SuccessMessage = result.SuccessMessage,
            FeedItemIds = result.FeedItemIds ?? [],
            Errors = Errors(result.Errors)
        };
    }

    // contextId isn't sent for a global action run without a record (the record's own null fields still are).
    private static readonly JsonSerializerOptions QuickActionSerializerOptions = SalesforceJson.Options(
        RestJsonContext.Default, new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull });

    /// <summary>
    /// A quick action's resource: a global action's is <c>quickActions/{name}</c>, an object-specific one's
    /// (<c>Account.Update_Rating</c>) <c>sobjects/Account/quickActions/Update_Rating</c>. Verified against an org: neither
    /// is found under the other's path. The Chatter publisher's global actions (<c>FeedItem.TextPost</c>, ...) have no
    /// resource at all (<c>quickActions/FeedItem.TextPost</c>, <c>sobjects/FeedItem/quickActions/TextPost</c>: 404).
    /// </summary>
    private static string QuickActionPath(string actionName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actionName);
        var parts = actionName.Split('.');
        if (parts.Length > 2 || parts.Any(p => p.Length == 0 || !p.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')))
        {
            throw new ArgumentException(
                $"'{actionName}' isn't a quick action's name: name a global action (e.g. 'LogACall') or an object's, prefixed by its object "
                + "(e.g. 'Account.Update_Rating'), as GetQuickActionsAsync lists them.", nameof(actionName));
        }

        if (parts.Length == 2 && string.Equals(parts[0], "FeedItem", StringComparison.OrdinalIgnoreCase))
        {
            throw new NotSupportedException(
                $"'{actionName}' is a Chatter publisher action, which the REST API's quick action resources don't offer: post to the "
                + "record's feed with the 'standard/chatterPost' invocable action (InvokeActionAsync) or the Connect API (chatter/feed-elements).");
        }

        return parts.Length == 2 ? $"sobjects/{parts[0]}/quickActions/{parts[1]}" : $"quickActions/{parts[0]}";
    }

    private static void RequireId(string id, string name)
    {
        if (id.Length is not (15 or 18) || !id.All(char.IsAsciiLetterOrDigit))
        {
            throw new ArgumentException($"'{id}' isn't a Salesforce Id (15 or 18 letters and digits).", name);
        }
    }

    private static SalesforceLayout ToLayout(LayoutDto layout)
        => new(layout.Id ?? "",
            (layout.DetailLayoutSections ?? []).Select(ToSection).ToList(),
            (layout.EditLayoutSections ?? []).Select(ToSection).ToList());

    private static SalesforceLayoutSection ToSection(LayoutSectionDto section)
        => new(section.Heading, section.Columns,
            (section.LayoutRows ?? [])
            .SelectMany(r => r.LayoutItems ?? [])
            .Select(i => (Item: i, Fields: (i.LayoutComponents ?? [])
                .Where(c => c.Type == "Field" && !string.IsNullOrEmpty(c.Value))
                .Select(c => c.Value!)
                .ToList()))
            .Where(i => !i.Item.Placeholder && i.Fields.Count > 0)
            .Select(i => new SalesforceLayoutItem(
                i.Item.Label is { Length: > 0 } label ? label : null,
                i.Fields,
                i.Item.Required,
                // A page layout says "Readonly"; a quick action's form says nothing, only what it can edit.
                i.Item.UiBehavior == "Readonly" || (!i.Item.EditableForNew && !i.Item.EditableForUpdate)))
            .ToList());

    private sealed record LayoutsDto(
        [property: JsonPropertyName("layouts")] IReadOnlyList<LayoutDto>? Layouts,
        [property: JsonPropertyName("recordTypeMappings")] IReadOnlyList<RecordTypeMappingDto>? RecordTypeMappings);

    private sealed record RecordTypeMappingDto(
        [property: JsonPropertyName("layoutId")] string? LayoutId,
        [property: JsonPropertyName("defaultRecordTypeMapping")] bool DefaultRecordTypeMapping);

    private sealed record LayoutDto(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("detailLayoutSections")] IReadOnlyList<LayoutSectionDto>? DetailLayoutSections,
        [property: JsonPropertyName("editLayoutSections")] IReadOnlyList<LayoutSectionDto>? EditLayoutSections);

    private sealed record LayoutSectionDto(
        [property: JsonPropertyName("heading")] string? Heading,
        [property: JsonPropertyName("columns")] int Columns,
        [property: JsonPropertyName("layoutRows")] IReadOnlyList<LayoutRowDto>? LayoutRows);

    private sealed record LayoutRowDto([property: JsonPropertyName("layoutItems")] IReadOnlyList<LayoutItemDto>? LayoutItems);

    private sealed record LayoutItemDto(
        [property: JsonPropertyName("label")] string? Label,
        [property: JsonPropertyName("required")] bool Required,
        [property: JsonPropertyName("placeholder")] bool Placeholder,
        [property: JsonPropertyName("uiBehavior")] string? UiBehavior,
        [property: JsonPropertyName("editableForNew")] bool EditableForNew,
        [property: JsonPropertyName("editableForUpdate")] bool EditableForUpdate,
        [property: JsonPropertyName("layoutComponents")] IReadOnlyList<LayoutComponentDto>? LayoutComponents);

    private sealed record LayoutComponentDto(
        [property: JsonPropertyName("type")] string? Type,
        [property: JsonPropertyName("value")] string? Value);

    private sealed record QuickActionDto(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("label")] string? Label,
        [property: JsonPropertyName("type")] string? Type,
        [property: JsonPropertyName("urls")] Dictionary<string, string>? Urls);

    private sealed record QuickActionDescriptionDto(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("label")] string? Label,
        [property: JsonPropertyName("type")] string? Type,
        [property: JsonPropertyName("targetSobjectType")] string? TargetSobjectType,
        [property: JsonPropertyName("contextSobjectType")] string? ContextSobjectType,
        [property: JsonPropertyName("targetParentField")] string? TargetParentField,
        [property: JsonPropertyName("layout")] LayoutSectionDto? Layout);

    private sealed record QuickActionRequestDto(
        [property: JsonPropertyName("contextId")] string? ContextId,
        [property: JsonPropertyName("record")] IReadOnlyDictionary<string, object?> Record);

    private sealed record QuickActionResultDto(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("success")] bool Success,
        [property: JsonPropertyName("created")] bool? Created,
        [property: JsonPropertyName("successMessage")] string? SuccessMessage,
        [property: JsonPropertyName("feedItemIds")] IReadOnlyList<string>? FeedItemIds,
        [property: JsonPropertyName("errors")] IReadOnlyList<ResultErrorDto>? Errors);
}
