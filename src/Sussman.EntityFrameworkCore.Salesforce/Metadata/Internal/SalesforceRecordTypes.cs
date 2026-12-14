using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Sussman.EntityFrameworkCore.Salesforce.Metadata.Internal;

/// <summary>
/// Record types as entity types: an entity mapped with <c>HasSalesforceRecordType</c>, alone or in an inheritance
/// hierarchy (TPH) whose discriminator is the record's <c>RecordType.DeveloperName</c>.
/// </summary>
/// <remarks>
/// In a hierarchy, every concrete type other than the root has a record type. A concrete root without one holds the
/// records of every other record type (and none), so its queries aren't filtered.
/// </remarks>
public static class SalesforceRecordTypes
{
    /// <summary>The shadow property holding a record type hierarchy's discriminator.</summary>
    public const string DiscriminatorPropertyName = "SalesforceRecordType";

    /// <summary>The field the discriminator of a record type hierarchy is read from.</summary>
    public const string DiscriminatorField = "RecordType.DeveloperName";

    /// <summary>The discriminator value of a hierarchy's root when it has no record type: records of any other type.</summary>
    public const string OtherRecordTypes = "";

    /// <summary>Marks the discriminator property of a record type hierarchy.</summary>
    public const string DiscriminatorAnnotation = SalesforceAnnotationNames.Prefix + "RecordTypeDiscriminator";

    private const string LayoutAnnotation = SalesforceAnnotationNames.Prefix + "Layout";
    private const string KnownValuesAnnotation = SalesforceAnnotationNames.Prefix + "KnownRecordTypes";

    /// <summary>Whether the entity type is part of an inheritance hierarchy.</summary>
    public static bool IsInHierarchy(IReadOnlyEntityType entityType)
        => entityType.BaseType != null || entityType.GetDirectlyDerivedTypes().Any();

    /// <summary>
    /// The developer names the entity type's records can have, or <c>null</c> when it's unrestricted (an entity without a
    /// record type, or a hierarchy root holding other record types).
    /// </summary>
    public static IReadOnlyList<string>? Filter(IReadOnlyEntityType entityType)
    {
        if (!IsInHierarchy(entityType))
        {
            return entityType.GetSalesforceRecordType() is { } recordType ? [recordType] : null;
        }

        var values = new List<string>();
        foreach (var type in entityType.GetDerivedTypesInclusive().Where(t => !t.IsAbstract()))
        {
            if (type.GetSalesforceRecordType() is not { } recordType)
            {
                return null;
            }

            values.Add(recordType);
        }

        return values;
    }

    /// <summary>
    /// The order of an entity's fields in a query: its properties (inherited ones included), then the properties
    /// declared by its derived types, so that one row can be materialized as any type of the hierarchy.
    /// </summary>
    public static IReadOnlyList<IProperty> Layout(IEntityType entityType)
        => entityType.GetOrAddRuntimeAnnotationValue(
            LayoutAnnotation,
            static type => (IReadOnlyList<IProperty>)type!.GetFlattenedProperties().OrderBy(p => p.GetIndex())
                .Concat(type.GetDerivedTypes().SelectMany(d => d.GetFlattenedDeclaredProperties().OrderBy(p => p.GetIndex())))
                .ToList(),
            entityType);

    /// <summary>The position of a property in <see cref="Layout"/>, or -1.</summary>
    public static int Position(IEntityType entityType, IProperty property)
    {
        var layout = Layout(entityType);
        for (var i = 0; i < layout.Count; i++)
        {
            if (layout[i] == property)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>Whether the property is the discriminator of a record type hierarchy.</summary>
    public static bool IsDiscriminator(IReadOnlyProperty property)
        => property.FindAnnotation(DiscriminatorAnnotation)?.Value is true;

    /// <summary>
    /// The discriminator value of a record read from Salesforce: its record type's developer name when an entity type
    /// of the hierarchy has it, and otherwise (another record type, or none) the root's value.
    /// </summary>
    public static string? NormalizeDiscriminator(IProperty property, string? developerName)
    {
        var root = (IEntityType)property.DeclaringType;
        var known = root.GetOrAddRuntimeAnnotationValue(
            KnownValuesAnnotation,
            static type => type!.GetDerivedTypesInclusive()
                .Where(t => !t.IsAbstract() && t.GetSalesforceRecordType() != null)
                .Select(t => t.GetSalesforceRecordType()!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase),
            root);

        if (developerName != null && known.TryGetValue(developerName, out var canonical))
        {
            return canonical;
        }

        return root.IsAbstract() || root.GetSalesforceRecordType() != null ? developerName : OtherRecordTypes;
    }
}
