namespace Sussman.EntityFrameworkCore.Salesforce;

/// <summary>
/// Maps an entity class to a Salesforce object, e.g. <c>[SalesforceObject("Invoice__c")]</c>: the attribute form of
/// <c>ToSalesforceObject</c> (which wins over it).
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class SalesforceObjectAttribute(string name) : Attribute
{
    /// <summary>The object's API name.</summary>
    public string Name { get; } = !string.IsNullOrWhiteSpace(name) ? name : throw new ArgumentException("The object's API name is required.", nameof(name));
}

/// <summary>
/// Maps a property to a Salesforce field, e.g. <c>[SalesforceField("Due_Date__c")]</c>: the attribute form of
/// <c>HasSalesforceFieldName</c> (which wins over it).
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, AllowMultiple = false)]
public sealed class SalesforceFieldAttribute(string name) : Attribute
{
    /// <summary>The field's API name.</summary>
    public string Name { get; } = !string.IsNullOrWhiteSpace(name) ? name : throw new ArgumentException("The field's API name is required.", nameof(name));
}

/// <summary>Marks the property mapped to the External ID field upserts match on: the attribute form of <c>IsSalesforceExternalId</c>.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, AllowMultiple = false)]
public sealed class SalesforceExternalIdAttribute : Attribute;

/// <summary>
/// Marks a <c>string</c> property (or a complex type's member) as mapped to a picklist field, so that its text ranges,
/// which Salesforce evaluates inconsistently, are refused: the attribute form of <c>IsSalesforcePicklist</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, AllowMultiple = false)]
public sealed class SalesforcePicklistAttribute : Attribute;
