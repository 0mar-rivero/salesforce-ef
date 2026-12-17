using System.Text.Json.Serialization;

namespace Sussman.Salesforce.Rest;

/// <summary>Metadata of a Salesforce object, from <c>sobjects/{Object}/describe</c> (only the parts this library uses).</summary>
public sealed record SalesforceObjectDescription(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("fields")] IReadOnlyList<SalesforceFieldDescription> Fields,
    [property: JsonPropertyName("childRelationships")] IReadOnlyList<SalesforceChildRelationship>? ChildRelationships = null,
    [property: JsonPropertyName("label")] string? Label = null,
    [property: JsonPropertyName("custom")] bool Custom = false,
    [property: JsonPropertyName("recordTypeInfos")] IReadOnlyList<SalesforceRecordTypeInfo>? RecordTypeInfos = null)
{
    public SalesforceFieldDescription? FindField(string name)
        => Fields.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));
}

/// <summary>An object of the org, from the global describe (<c>sobjects</c>).</summary>
public sealed record SalesforceObjectSummary(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("label")] string? Label = null,
    [property: JsonPropertyName("custom")] bool Custom = false,
    [property: JsonPropertyName("customSetting")] bool CustomSetting = false,
    [property: JsonPropertyName("queryable")] bool Queryable = true,
    [property: JsonPropertyName("deprecatedAndHidden")] bool DeprecatedAndHidden = false);

/// <summary>Metadata of a field.</summary>
/// <param name="Type">The field's SOAP type name, e.g. <c>string</c>, <c>picklist</c>, <c>currency</c>, <c>reference</c>.</param>
/// <param name="Groupable">
/// Whether SOQL can group by the field (<c>GROUP BY</c>); date/times, numbers with decimals, currencies, percents and long
/// text areas can't be.
/// </param>
/// <param name="Filterable">
/// Whether SOQL can filter on the field (<c>WHERE</c>, <c>HAVING</c>); long text areas and some computed fields
/// (<c>Opportunity.HasOpenActivity</c>) can't be.
/// </param>
/// <param name="Sortable">
/// Whether SOQL can sort by the field (<c>ORDER BY</c>); most long text areas and some computed fields can't be.
/// </param>
public sealed record SalesforceFieldDescription(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("nillable")] bool Nillable = true,
    [property: JsonPropertyName("createable")] bool Createable = true,
    [property: JsonPropertyName("updateable")] bool Updateable = true,
    [property: JsonPropertyName("externalId")] bool ExternalId = false,
    [property: JsonPropertyName("idLookup")] bool IdLookup = false,
    [property: JsonPropertyName("relationshipName")] string? RelationshipName = null,
    [property: JsonPropertyName("referenceTo")] IReadOnlyList<string>? ReferenceTo = null,
    [property: JsonPropertyName("label")] string? Label = null,
    [property: JsonPropertyName("custom")] bool Custom = false,
    [property: JsonPropertyName("calculated")] bool Calculated = false,
    [property: JsonPropertyName("picklistValues")] IReadOnlyList<SalesforcePicklistValue>? PicklistValues = null,
    [property: JsonPropertyName("restrictedPicklist")] bool RestrictedPicklist = false,
    [property: JsonPropertyName("compoundFieldName")] string? CompoundFieldName = null,
    [property: JsonPropertyName("deprecatedAndHidden")] bool DeprecatedAndHidden = false,
    [property: JsonPropertyName("groupable")] bool Groupable = true,
    [property: JsonPropertyName("filterable")] bool Filterable = true,
    [property: JsonPropertyName("sortable")] bool Sortable = true);

/// <summary>A value of a picklist field.</summary>
public sealed record SalesforcePicklistValue(
    [property: JsonPropertyName("value")] string Value,
    [property: JsonPropertyName("label")] string? Label = null,
    [property: JsonPropertyName("active")] bool Active = true);

/// <summary>A record type of an object (only those available to the API user are listed).</summary>
public sealed record SalesforceRecordTypeInfo(
    [property: JsonPropertyName("developerName")] string DeveloperName,
    [property: JsonPropertyName("recordTypeId")] string RecordTypeId,
    [property: JsonPropertyName("name")] string? Name = null,
    [property: JsonPropertyName("active")] bool Active = true,
    [property: JsonPropertyName("available")] bool Available = true,
    [property: JsonPropertyName("master")] bool Master = false);

/// <summary>A relationship from child records of another object to this one, e.g. <c>Contacts</c> on Account.</summary>
public sealed record SalesforceChildRelationship(
    [property: JsonPropertyName("relationshipName")] string? RelationshipName,
    [property: JsonPropertyName("childSObject")] string ChildSObject,
    [property: JsonPropertyName("field")] string Field,
    [property: JsonPropertyName("cascadeDelete")] bool CascadeDelete = false);
