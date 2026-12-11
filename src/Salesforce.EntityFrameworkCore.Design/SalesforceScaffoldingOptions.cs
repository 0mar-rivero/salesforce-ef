namespace Salesforce.EntityFrameworkCore.Design;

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

    /// <summary>Include fields Salesforce marks as deprecated and hidden.</summary>
    public bool IncludeDeprecatedFields { get; init; }
}

/// <summary>A generated source file.</summary>
public sealed record ScaffoldedFile(string FileName, string Content);
