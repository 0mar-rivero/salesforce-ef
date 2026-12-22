using System.Text.Json.Serialization;

namespace Sussman.Salesforce.Rest;

/// <summary>Metadata of a Salesforce object, from <c>sobjects/{Object}/describe</c> (only the parts this library uses).</summary>
public sealed record SalesforceObjectDescription
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("fields")]
    public IReadOnlyList<SalesforceFieldDescription> Fields { get; init => field = value ?? []; } = [];

    [JsonPropertyName("childRelationships")]
    public IReadOnlyList<SalesforceChildRelationship>? ChildRelationships { get; init; }

    [JsonPropertyName("label")]
    public string? Label { get; init; }

    [JsonPropertyName("custom")]
    public bool Custom { get; init; }

    [JsonPropertyName("recordTypeInfos")]
    public IReadOnlyList<SalesforceRecordTypeInfo>? RecordTypeInfos { get; init; }

    public SalesforceFieldDescription? FindField(string name)
        => Fields.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));
}

/// <summary>An object of the org, from the global describe (<c>sobjects</c>).</summary>
public sealed record SalesforceObjectSummary
{
    public SalesforceObjectSummary()
    {
    }

    // The source-generated JSON metadata sets init properties to their type's default when the JSON doesn't have them, not
    // to these values: it needs them as a constructor's.
    [JsonConstructor]
    internal SalesforceObjectSummary(bool queryable = true)
    {
        Queryable = queryable;
    }

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("label")]
    public string? Label { get; init; }

    [JsonPropertyName("custom")]
    public bool Custom { get; init; }

    [JsonPropertyName("customSetting")]
    public bool CustomSetting { get; init; }

    [JsonPropertyName("queryable")]
    public bool Queryable { get; init; } = true;

    [JsonPropertyName("deprecatedAndHidden")]
    public bool DeprecatedAndHidden { get; init; }
}

/// <summary>Metadata of a field.</summary>
public sealed record SalesforceFieldDescription
{
    public SalesforceFieldDescription()
    {
    }

    // The source-generated JSON metadata sets init properties to their type's default when the JSON doesn't have them, not
    // to these values: it needs them as a constructor's.
    [JsonConstructor]
    internal SalesforceFieldDescription(bool nillable = true, bool createable = true, bool updateable = true, bool groupable = true, bool filterable = true, bool sortable = true)
    {
        Nillable = nillable;
        Createable = createable;
        Updateable = updateable;
        Groupable = groupable;
        Filterable = filterable;
        Sortable = sortable;
    }

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    /// <summary>The field's SOAP type name, e.g. <c>string</c>, <c>picklist</c>, <c>currency</c>, <c>reference</c>.</summary>
    [JsonPropertyName("type")]
    public required string Type { get; init; }

    [JsonPropertyName("nillable")]
    public bool Nillable { get; init; } = true;

    [JsonPropertyName("createable")]
    public bool Createable { get; init; } = true;

    [JsonPropertyName("updateable")]
    public bool Updateable { get; init; } = true;

    [JsonPropertyName("externalId")]
    public bool ExternalId { get; init; }

    [JsonPropertyName("idLookup")]
    public bool IdLookup { get; init; }

    [JsonPropertyName("relationshipName")]
    public string? RelationshipName { get; init; }

    [JsonPropertyName("referenceTo")]
    public IReadOnlyList<string>? ReferenceTo { get; init; }

    [JsonPropertyName("label")]
    public string? Label { get; init; }

    [JsonPropertyName("custom")]
    public bool Custom { get; init; }

    [JsonPropertyName("calculated")]
    public bool Calculated { get; init; }

    [JsonPropertyName("picklistValues")]
    public IReadOnlyList<SalesforcePicklistValue>? PicklistValues { get; init; }

    [JsonPropertyName("restrictedPicklist")]
    public bool RestrictedPicklist { get; init; }

    [JsonPropertyName("compoundFieldName")]
    public string? CompoundFieldName { get; init; }

    [JsonPropertyName("deprecatedAndHidden")]
    public bool DeprecatedAndHidden { get; init; }

    /// <summary>
    /// Whether SOQL can group by the field (<c>GROUP BY</c>); date/times, numbers with decimals, currencies, percents and long
    /// text areas can't be.
    /// </summary>
    [JsonPropertyName("groupable")]
    public bool Groupable { get; init; } = true;

    /// <summary>
    /// Whether SOQL can filter on the field (<c>WHERE</c>, <c>HAVING</c>); long text areas and some computed fields
    /// (<c>Opportunity.HasOpenActivity</c>) can't be.
    /// </summary>
    [JsonPropertyName("filterable")]
    public bool Filterable { get; init; } = true;

    /// <summary>
    /// Whether SOQL can sort by the field (<c>ORDER BY</c>); most long text areas and some computed fields can't be.
    /// </summary>
    [JsonPropertyName("sortable")]
    public bool Sortable { get; init; } = true;
}

/// <summary>A value of a picklist field.</summary>
public sealed record SalesforcePicklistValue(
    [property: JsonPropertyName("value")] string Value,
    [property: JsonPropertyName("label")] string? Label = null,
    [property: JsonPropertyName("active")] bool Active = true);

/// <summary>A record type of an object (only those available to the API user are listed).</summary>
public sealed record SalesforceRecordTypeInfo
{
    public SalesforceRecordTypeInfo()
    {
    }

    // The source-generated JSON metadata sets init properties to their type's default when the JSON doesn't have them, not
    // to these values: it needs them as a constructor's.
    [JsonConstructor]
    internal SalesforceRecordTypeInfo(string developerName = "", bool active = true, bool available = true)
    {
        DeveloperName = developerName;
        Active = active;
        Available = available;
    }

    [JsonPropertyName("developerName")]
    public string DeveloperName { get; init; } = "";

    [JsonPropertyName("recordTypeId")]
    public required string RecordTypeId { get; init; }

    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("active")]
    public bool Active { get; init; } = true;

    [JsonPropertyName("available")]
    public bool Available { get; init; } = true;

    [JsonPropertyName("master")]
    public bool Master { get; init; }
}

/// <summary>A relationship from child records of another object to this one, e.g. <c>Contacts</c> on Account.</summary>
public sealed record SalesforceChildRelationship(
    [property: JsonPropertyName("relationshipName")] string? RelationshipName,
    [property: JsonPropertyName("childSObject")] string ChildSObject,
    [property: JsonPropertyName("field")] string Field,
    [property: JsonPropertyName("cascadeDelete")] bool CascadeDelete = false);
