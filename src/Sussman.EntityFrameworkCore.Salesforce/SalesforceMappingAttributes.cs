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
/// which Salesforce evaluates inconsistently, are refused: the attribute form of <c>IsSalesforcePicklist</c>. With the
/// picklist's values in the field's order (<c>[SalesforcePicklist("Hot", "Warm", "Cold")]</c>), it sorts in that order
/// on the client and in the in-memory org, as Salesforce sorts it.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, AllowMultiple = false)]
public sealed class SalesforcePicklistAttribute : Attribute
{
    /// <summary>Marks the property as mapped to a picklist field, whose values the model doesn't list.</summary>
    public SalesforcePicklistAttribute() => Values = [];

    /// <summary>Marks the property as mapped to a picklist field with <paramref name="values"/>, in the field's order.</summary>
    public SalesforcePicklistAttribute(params string[] values) => Values = values ?? throw new ArgumentNullException(nameof(values));

    /// <summary>The picklist's values in the field's order; empty when not listed.</summary>
    public IReadOnlyList<string> Values { get; }
}

/// <summary>
/// With <c>false</c>, marks a property (or a complex type's member) as mapped to a field Salesforce can't group by (a
/// date/time, a number with decimals, a long text area, ...), so that queries needing a <c>GROUP BY</c> of it are refused
/// up front: the attribute form of <c>IsSalesforceGroupable</c>, e.g. <c>[SalesforceGroupable(false)]</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, AllowMultiple = false)]
public sealed class SalesforceGroupableAttribute(bool groupable = true) : Attribute
{
    /// <summary>Whether SOQL can group by the field.</summary>
    public bool Groupable { get; } = groupable;
}

/// <summary>
/// With <c>false</c>, marks a property (or a complex type's member) as mapped to a field Salesforce can't filter on (a long
/// text area, some computed fields), so that queries with a condition on it are refused up front: the attribute form of
/// <c>IsSalesforceFilterable</c>, e.g. <c>[SalesforceFilterable(false)]</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, AllowMultiple = false)]
public sealed class SalesforceFilterableAttribute(bool filterable = true) : Attribute
{
    /// <summary>Whether SOQL can filter on the field.</summary>
    public bool Filterable { get; } = filterable;
}

/// <summary>
/// With <c>false</c>, marks a property (or a complex type's member) as mapped to a field Salesforce can't sort by (most long
/// text areas, some computed fields), so that orderings by it are refused up front: the attribute form of
/// <c>IsSalesforceSortable</c>, e.g. <c>[SalesforceSortable(false)]</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, AllowMultiple = false)]
public sealed class SalesforceSortableAttribute(bool sortable = true) : Attribute
{
    /// <summary>Whether SOQL can sort by the field.</summary>
    public bool Sortable { get; } = sortable;
}

/// <summary>
/// Marks a <c>string</c> property as mapped to a lookup field, whose values are record Ids (with <c>false</c>, to a text
/// field though its name ends in <c>Id</c>): the attribute form of <c>IsSalesforceReference</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, AllowMultiple = false)]
public sealed class SalesforceReferenceAttribute(bool reference = true) : Attribute
{
    /// <summary>Whether the field is a lookup.</summary>
    public bool Reference { get; } = reference;
}
