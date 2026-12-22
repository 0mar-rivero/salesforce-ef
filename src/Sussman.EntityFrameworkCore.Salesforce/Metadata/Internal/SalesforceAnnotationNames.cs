namespace Sussman.EntityFrameworkCore.Salesforce.Metadata.Internal;

/// <summary>
/// Annotation names used by the Salesforce provider.
/// </summary>
public static class SalesforceAnnotationNames
{
    public const string Prefix = "Salesforce:";
    public const string ObjectName = Prefix + "ObjectName";
    public const string FieldName = Prefix + "FieldName";
    public const string RelationshipName = Prefix + "RelationshipName";
    public const string ExternalId = Prefix + "ExternalId";
    public const string Picklist = Prefix + "Picklist";
    public const string PicklistValues = Prefix + "PicklistValues";
    public const string Groupable = Prefix + "Groupable";
    public const string Filterable = Prefix + "Filterable";
    public const string Sortable = Prefix + "Sortable";
    public const string Reference = Prefix + "Reference";
    public const string FieldPrefix = Prefix + "FieldPrefix";
    public const string CompoundField = Prefix + "CompoundField";
    public const string RecordType = Prefix + "RecordType";
}

