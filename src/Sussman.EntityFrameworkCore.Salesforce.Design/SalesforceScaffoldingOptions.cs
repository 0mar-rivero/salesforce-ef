namespace Sussman.EntityFrameworkCore.Salesforce.Design;

/// <summary>What to scaffold, and how.</summary>
public sealed class SalesforceScaffoldingOptions
{
    /// <summary>
    /// API names of the objects to scaffold, e.g. <c>Account</c>, <c>Contact</c>, <c>Invoice__c</c>. Names can be patterns
    /// (<c>*</c> for any characters, <c>?</c> for one, e.g. <c>Billing_*__c</c>), matched against the org's queryable
    /// objects, and a name or pattern starting with <c>!</c> excludes what it matches (<c>!*__Share</c>).
    /// </summary>
    public required IReadOnlyList<string> Objects { get; init; }

    /// <summary>Also scaffold every queryable custom object (<c>__c</c>) of the org, except custom settings.</summary>
    public bool AllCustomObjects { get; init; }

    /// <summary>
    /// Map compound address fields (<c>BillingAddress</c>) as their component fields (<c>BillingStreet</c>,
    /// <c>BillingCity</c>, ...) instead of a property of a generated <c>Address</c> complex type.
    /// </summary>
    public bool FlattenAddresses { get; init; }

    /// <summary>
    /// Name of the generated address complex type (<c>Address</c> by default; numbered if an object's class takes it).
    /// Its members are strings (picklists such as <c>CountryCode</c> too, since every address shares the type) and
    /// decimals for coordinates.
    /// </summary>
    public string AddressTypeName { get; init; } = "Address";

    /// <summary>Namespace of the generated classes.</summary>
    public string Namespace { get; init; } = "SalesforceModels";

    /// <summary>Namespace of the generated <c>DbContext</c>, if not <see cref="Namespace"/> (it then imports the entities' namespace).</summary>
    public string? ContextNamespace { get; init; }

    /// <summary>Name of the generated <c>DbContext</c>.</summary>
    public string ContextName { get; init; } = "SalesforceContext";

    /// <summary>
    /// Generate an enum for each picklist field (with <c>[JsonStringEnumMemberName]</c> for values that aren't valid
    /// identifiers), and a <c>[Flags]</c> enum for each multi-select picklist (up to 63 values). Otherwise picklists are
    /// strings and multi-select picklists are <c>string[]</c>. Reading a value missing from the enum fails, so prefer strings for
    /// unrestricted picklists whose values change.
    /// </summary>
    public bool PicklistsAsEnums { get; init; }

    /// <summary>Use <c>LastModifiedDate</c> as an optimistic concurrency token (<c>If-Unmodified-Since</c> on saves).</summary>
    public bool ConcurrencyTokens { get; init; } = true;

    /// <summary>
    /// Generate a class deriving from the object's class for each of its active record types (an inheritance hierarchy
    /// on <c>RecordType.DeveloperName</c>), so records are materialized as their record type's class.
    /// </summary>
    public bool RecordTypes { get; init; }

    /// <summary>
    /// Map names and generated values with attributes on the classes (<c>[SalesforceObject]</c>, <c>[SalesforceField]</c>,
    /// <c>[SalesforceExternalId]</c>, <c>[ConcurrencyCheck]</c>, <c>[DatabaseGenerated]</c>) instead of fluent configuration;
    /// what has no attribute (relationships, insert/update behaviors, address members) stays in the context.
    /// </summary>
    public bool UseDataAnnotations { get; init; }

    /// <summary>
    /// Name classes, properties and navigations after the API names (<c>Invoice__c</c>, <c>Due_Date__c</c>,
    /// <c>Parent__r</c>) instead of C#-style names (<c>Invoice</c>, <c>DueDate</c>, <c>Parent</c>). Names that clash with
    /// <c>System</c> types (<c>Task</c>) are still prefixed.
    /// </summary>
    public bool UseApiNames { get; init; }

    /// <summary>Name the context's sets in the plural (<c>Accounts</c>); otherwise after their classes (<c>Account</c>).</summary>
    public bool PluralizeSets { get; init; } = true;

    /// <summary>Include fields Salesforce marks as deprecated and hidden.</summary>
    public bool IncludeDeprecatedFields { get; init; }
}

/// <summary>A generated source file.</summary>
public sealed record SalesforceScaffoldedFile(string FileName, string Content);
