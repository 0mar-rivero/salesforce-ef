using System.Text.Json.Serialization;

namespace Salesforce.Client;

/// <summary>Metadata of a Salesforce object, from <c>sobjects/{Object}/describe</c> (only the parts this library uses).</summary>
public sealed record SalesforceObjectDescription(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("fields")] IReadOnlyList<SalesforceFieldDescription> Fields,
    [property: JsonPropertyName("childRelationships")] IReadOnlyList<SalesforceChildRelationship>? ChildRelationships = null)
{
    public SalesforceFieldDescription? FindField(string name)
        => Fields.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Metadata of a field.</summary>
/// <param name="Type">The field's SOAP type name, e.g. <c>string</c>, <c>picklist</c>, <c>currency</c>, <c>reference</c>.</param>
public sealed record SalesforceFieldDescription(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("nillable")] bool Nillable = true,
    [property: JsonPropertyName("createable")] bool Createable = true,
    [property: JsonPropertyName("updateable")] bool Updateable = true,
    [property: JsonPropertyName("externalId")] bool ExternalId = false,
    [property: JsonPropertyName("idLookup")] bool IdLookup = false,
    [property: JsonPropertyName("relationshipName")] string? RelationshipName = null,
    [property: JsonPropertyName("referenceTo")] IReadOnlyList<string>? ReferenceTo = null);

/// <summary>A relationship from child records of another object to this one, e.g. <c>Contacts</c> on Account.</summary>
public sealed record SalesforceChildRelationship(
    [property: JsonPropertyName("relationshipName")] string? RelationshipName,
    [property: JsonPropertyName("childSObject")] string ChildSObject,
    [property: JsonPropertyName("field")] string Field);
