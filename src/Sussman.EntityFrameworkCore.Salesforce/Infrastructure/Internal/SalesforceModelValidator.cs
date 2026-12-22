using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Sussman.EntityFrameworkCore.Salesforce.Metadata.Internal;

namespace Sussman.EntityFrameworkCore.Salesforce.Infrastructure.Internal;

/// <summary>
/// Rejects model shapes the Salesforce provider cannot read or write, while the model is built, with messages
/// explaining how to fix them.
/// </summary>
public class SalesforceModelValidator(ModelValidatorDependencies dependencies) : ModelValidator(dependencies)
{
    /// <summary>Fields that can be used for optimistic concurrency through <c>If-Unmodified-Since</c>.</summary>
    public static readonly IReadOnlySet<string> ConcurrencyTokenFields =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "LastModifiedDate", "SystemModstamp" };

    public override void Validate(IModel model, IDiagnosticsLogger<DbLoggerCategory.Model.Validation> logger)
    {
        // Before EF Core's checks, which would report a missing record type as a duplicate discriminator value.
        foreach (var entityType in model.GetEntityTypes().Where(Metadata.Internal.SalesforceRecordTypes.IsInHierarchy))
        {
            ValidateRecordTypeHierarchy(entityType);
        }

        base.Validate(model, logger);

        foreach (var entityType in model.GetEntityTypes())
        {
            ValidateEntityType(entityType);
            ValidateMappingAttributes(entityType);
        }
    }

    /// <summary>Mapping attributes where they'd have no effect: said, not ignored.</summary>
    protected virtual void ValidateMappingAttributes(IEntityType entityType)
    {
        var type = entityType.ClrType;
        if (entityType.BaseType != null && Attribute.IsDefined(type, typeof(SalesforceObjectAttribute), inherit: false))
        {
            throw new InvalidOperationException(
                $"[SalesforceObject] on '{entityType.DisplayName()}' has no effect: a derived type (a record type) maps to its root's object. "
                + $"Put it on '{entityType.GetRootType().DisplayName()}'.");
        }

        foreach (var member in DeclaredMembers(type))
        {
            var attributes = MappingAttributes(member);
            if (attributes.Count == 0 || entityType.FindProperty(member.Name) != null)
            {
                continue;
            }

            var name = $"'{entityType.DisplayName()}.{member.Name}'";
            if (entityType.FindComplexProperty(member.Name) is { } complex)
            {
                ThrowIfOnComplexProperty(attributes, name, complex);
                continue;
            }

            var what = entityType.FindNavigation(member.Name) != null
                ? "a navigation: name its relationship with HasSalesforceRelationshipName"
                : BackedProperty(member, entityType.GetProperties()) is { } backed
                ? $"the backing field of '{backed}': put {(attributes.Count == 1 ? "it" : "them")} on the property"
                : "not mapped as a property";
            throw new InvalidOperationException($"{Describe(attributes)} on {name} {HaveNoEffect(attributes)}: it's {what}.");
        }

        foreach (var complex in entityType.GetDeclaredComplexProperties())
        {
            ValidateComplexMembers(complex.ComplexType);
        }

        foreach (var complex in entityType.GetComplexProperties())
        {
            if (Attribute.IsDefined(complex.ClrType, typeof(SalesforceObjectAttribute), inherit: false))
            {
                throw new InvalidOperationException(
                    $"[SalesforceObject] on '{complex.ClrType.Name}' has no effect: it's a complex type, whose members are fields of '{entityType.DisplayName()}'.");
            }
        }
    }

    // A complex type's members: their attributes apply like an entity's (and so have no effect where they wouldn't).
    private static void ValidateComplexMembers(IComplexType complexType)
    {
        for (var type = complexType.ClrType; type != null && type != typeof(object); type = type.BaseType)
        {
            foreach (var member in DeclaredMembers(type))
            {
                var attributes = MappingAttributes(member);
                if (attributes.Count == 0 || complexType.FindProperty(member.Name) != null)
                {
                    continue;
                }

                var name = $"'{complexType.ClrType.Name}.{member.Name}'";
                if (complexType.FindComplexProperty(member.Name) is { } nested)
                {
                    ThrowIfOnComplexProperty(attributes, name, nested);
                    continue;
                }

                throw new InvalidOperationException(
                    $"{Describe(attributes)} on {name} {HaveNoEffect(attributes)}: it's "
                    + (BackedProperty(member, complexType.GetProperties()) is { } backed
                        ? $"the backing field of '{backed}': put {(attributes.Count == 1 ? "it" : "them")} on the property."
                        : $"not mapped as a property of the complex type '{complexType.DisplayName()}'."));
            }
        }

        foreach (var nested in complexType.GetComplexProperties())
        {
            ValidateComplexMembers(nested.ComplexType);
        }
    }

    // [SalesforceField] on a complex property is left alone; the markers of a single field mean nothing there.
    private static void ThrowIfOnComplexProperty(List<string> attributes, string name, IComplexProperty complex)
    {
        var misplaced = attributes.Where(a => a != "[SalesforceField]").ToList();
        if (misplaced.Count == 0)
        {
            return;
        }

        var members = complex.ComplexType.GetProperties()
            .Where(p => (Nullable.GetUnderlyingType(p.ClrType) ?? p.ClrType) == typeof(string))
            .Select(p => $"'{complex.ComplexType.ClrType.Name}.{p.Name}'")
            .ToList();
        throw new InvalidOperationException(
            $"{Describe(misplaced)} on {name} {HaveNoEffect(misplaced)}: it's a complex property, whose members are the fields. Put "
            + (misplaced.Count == 1 ? "it" : "them") + " on the members mapped to the fields instead"
            + (members.Count > 0 ? $" (its string members: {string.Join(", ", members)})." : "."));
    }

    private static IEnumerable<System.Reflection.MemberInfo> DeclaredMembers(Type type)
    {
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
                                                     | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly;
        return type.GetProperties(flags).Cast<System.Reflection.MemberInfo>()
            .Concat(type.GetFields(flags).Where(f => !Attribute.IsDefined(f, typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute))));
    }

    // EF Core reads attributes on a backing field only for a property without a CLR property (one mapped to the field,
    // found by its name): the property whose backing field it is otherwise.
    private static string? BackedProperty(System.Reflection.MemberInfo member, IEnumerable<IReadOnlyPropertyBase> properties)
        => member is System.Reflection.FieldInfo field && properties.FirstOrDefault(p => p.FieldInfo == field) is { } property
            ? $"{property.DeclaringType.DisplayName()}.{property.Name}"
            : null;

    private static List<string> MappingAttributes(System.Reflection.MemberInfo member)
    {
        var attributes = new List<string>();
        if (Attribute.IsDefined(member, typeof(SalesforceFieldAttribute)))
        {
            attributes.Add("[SalesforceField]");
        }

        if (Attribute.IsDefined(member, typeof(SalesforceExternalIdAttribute)))
        {
            attributes.Add("[SalesforceExternalId]");
        }

        if (Attribute.IsDefined(member, typeof(SalesforcePicklistAttribute)))
        {
            attributes.Add("[SalesforcePicklist]");
        }

        if (Attribute.IsDefined(member, typeof(SalesforceGroupableAttribute)))
        {
            attributes.Add("[SalesforceGroupable]");
        }

        if (Attribute.IsDefined(member, typeof(SalesforceFilterableAttribute)))
        {
            attributes.Add("[SalesforceFilterable]");
        }

        if (Attribute.IsDefined(member, typeof(SalesforceSortableAttribute)))
        {
            attributes.Add("[SalesforceSortable]");
        }

        if (Attribute.IsDefined(member, typeof(SalesforceReferenceAttribute)))
        {
            attributes.Add("[SalesforceReference]");
        }

        return attributes;
    }

    private static string Describe(List<string> attributes)
        => attributes.Count == 1 ? attributes[0] : string.Join(", ", attributes[..^1]) + " and " + attributes[^1];

    private static string HaveNoEffect(List<string> attributes)
        => attributes.Count == 1 ? "has no effect" : "have no effect";

    /// <summary>
    /// Inheritance maps record types (TPH on <c>RecordType.DeveloperName</c>): one object, a record type per concrete
    /// type below the root, each used once.
    /// </summary>
    protected virtual void ValidateRecordTypeHierarchy(IEntityType entityType)
    {
        var name = entityType.DisplayName();
        var root = entityType.GetRootType();
        const string help = "Inheritance maps record types: give each concrete derived type HasSalesforceRecordType(\"DeveloperName\").";

        if (entityType.BaseType == null)
        {
            if (entityType.FindDiscriminatorProperty() is not { } discriminator
                || !Metadata.Internal.SalesforceRecordTypes.IsDiscriminator(discriminator)
                || discriminator.GetSalesforceFieldName() != Metadata.Internal.SalesforceRecordTypes.DiscriminatorField)
            {
                throw new InvalidOperationException(
                    $"The discriminator of '{name}' must be a string read from RecordType.DeveloperName. Remove its HasDiscriminator() "
                    + "configuration: the provider configures it. " + help);
            }

            foreach (var type in entityType.GetDerivedTypesInclusive().Where(t => !t.IsAbstract()))
            {
                var expected = type.GetSalesforceRecordType() ?? Metadata.Internal.SalesforceRecordTypes.OtherRecordTypes;
                if (!Equals(type.GetDiscriminatorValue(), expected))
                {
                    throw new InvalidOperationException(
                        $"The discriminator value of '{type.DisplayName()}' is '{type.GetDiscriminatorValue()}', but the record type hierarchy's "
                        + $"values are the record types' developer names ('{expected}'). Remove the HasDiscriminator() configuration. " + help);
                }
            }

            var duplicate = entityType.GetDerivedTypesInclusive()
                .Where(t => !t.IsAbstract() && t.GetSalesforceRecordType() != null)
                .GroupBy(t => t.GetSalesforceRecordType(), StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault(g => g.Count() > 1);
            if (duplicate != null)
            {
                throw new InvalidOperationException(
                    $"The entity types {string.Join(" and ", duplicate.Select(t => $"'{t.DisplayName()}'"))} are mapped to the same "
                    + $"record type '{duplicate.Key}'. Each record type maps to one entity type of the hierarchy.");
            }

            return;
        }

        if (entityType.FindAnnotation(SalesforceAnnotationNames.ObjectName)?.Value is string objectName
            && !string.Equals(objectName, root.GetSalesforceObjectName(), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"'{name}' is mapped to '{objectName}', but its base type '{root.DisplayName()}' to '{root.GetSalesforceObjectName()}'. "
                + "The types of an inheritance hierarchy are record types of one object. " + help);
        }

        if (!entityType.IsAbstract() && entityType.GetSalesforceRecordType() == null)
        {
            throw new InvalidOperationException($"'{name}' derives from '{entityType.BaseType!.DisplayName()}' but has no record type. " + help);
        }
    }

    protected virtual void ValidateEntityType(IEntityType entityType)
    {
        var name = entityType.DisplayName();


        if (entityType.IsOwned())
        {
            throw new InvalidOperationException(
                $"The entity type '{name}' is an owned type, which the Salesforce provider does not support. "
                + "Map its fields as properties of the owning entity instead.");
        }

        // Complex types map their members to fields of the object (e.g. an Address on BillingStreet, BillingCity, ...).
        if (entityType.GetFlattenedComplexProperties().FirstOrDefault(c => c.IsCollection || c.IsNullable) is { } complexProperty)
        {
            throw new InvalidOperationException(
                $"The complex property '{name}.{complexProperty.Name}' is {(complexProperty.IsCollection ? "a collection" : "optional")}, "
                + "which the Salesforce provider doesn't support. Complex properties must be required single values whose members "
                + "map to fields of the object.");
        }

        if (entityType.GetSkipNavigations().FirstOrDefault() is { } skipNavigation)
        {
            throw new InvalidOperationException(
                $"The many-to-many navigation '{name}.{skipNavigation.Name}' is not supported by the Salesforce provider. "
                + "Map the junction object as its own entity type with two reference navigations instead.");
        }

        foreach (var foreignKey in entityType.GetForeignKeys())
        {
            ValidateRelationship(foreignKey);
        }

        foreach (var property in entityType.GetProperties())
        {
            // Shadow foreign keys (e.g. AccountId when only Contact.Account is declared) are fine: they map to a field.
            if (property.IsShadowProperty() && !property.IsForeignKey() && !Metadata.Internal.SalesforceRecordTypes.IsDiscriminator(property))
            {
                throw new InvalidOperationException(
                    $"The shadow property '{name}.{property.Name}' is not supported by the Salesforce provider. "
                    + "Add a CLR property for it, or remove it from the model.");
            }
        }

        if (entityType.GetFlattenedProperties()
                .GroupBy(p => p.GetSalesforceFieldName(), StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault(g => g.Count() > 1) is { } duplicate)
        {
            throw new InvalidOperationException(
                $"The properties {string.Join(", ", duplicate.Select(p => $"'{p.DeclaringType.DisplayName()}.{p.Name}'"))} are all mapped to the "
                + $"Salesforce field '{duplicate.Key}'. Map each property to a different field.");
        }

        if (entityType.FindPrimaryKey()?.Properties.FirstOrDefault(p => p.GetSalesforceFieldName().Contains('.')) is { } dottedKey)
        {
            throw new InvalidOperationException(
                $"The key property '{name}.{dottedKey.Name}' is mapped to the relationship path '{dottedKey.GetSalesforceFieldName()}'. "
                + "Keys must be fields of the object itself.");
        }

        ValidateConcurrencyTokens(entityType);
        ValidateExternalId(entityType);

        // IsSalesforcePicklist() ([SalesforcePicklist]) refuses text ranges: it means nothing on a number or a date.
        if (entityType.GetFlattenedProperties().FirstOrDefault(p => p.IsSalesforcePicklist()
                && (p.GetTypeMapping().Converter?.ProviderClrType ?? p.ClrType) is var stored
                && (Nullable.GetUnderlyingType(stored) ?? stored) is var type && type != typeof(string) && !type.IsEnum) is { } picklist)
        {
            throw new InvalidOperationException(
                $"The property '{picklist.DeclaringType.DisplayName()}.{picklist.Name}' is marked as a picklist ([SalesforcePicklist] or "
                + "IsSalesforcePicklist()), but it isn't stored as text. Only a string property mapped to a picklist field needs the marker "
                + "(an enum picklist's ranges are refused anyway): remove it.");
        }

        // IsSalesforcePicklist("Hot", "Warm", ...) ([SalesforcePicklist(...)]) orders a string picklist by its values.
        foreach (var property in entityType.GetFlattenedProperties())
        {
            if (property.GetSalesforcePicklistValues() is not { } values)
            {
                continue;
            }

            var stored = property.GetTypeMapping().Converter?.ProviderClrType ?? property.ClrType;
            var problem = (Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType) != typeof(string) || stored != typeof(string)
                ? "but only a string property stored as text has its values listed (an enum's members give its order): remove them"
                : values.Any(string.IsNullOrEmpty)
                    ? "but one of them is null or empty: list the picklist's values, as its API names"
                    : values.GroupBy(v => v, Query.Internal.SalesforceCaseMapping.Comparer).FirstOrDefault(g => g.Count() > 1) is { } repeated
                        ? $"but '{repeated.Key}' is listed twice (Salesforce compares picklist values ignoring case, as SOQL's = does): list each value once, in the field's order"
                        : null;
            if (problem != null)
            {
                throw new InvalidOperationException(
                    $"The property '{property.DeclaringType.DisplayName()}.{property.Name}' lists picklist values ([SalesforcePicklist(...)] or "
                    + $"IsSalesforcePicklist(...)), {problem}.");
            }
        }

        // IsSalesforceReference() ([SalesforceReference]) says how text is compared: Ids or text.
        foreach (var property in entityType.GetFlattenedProperties())
        {
            if (property.FindAnnotation(SalesforceAnnotationNames.Reference)?.Value is not bool reference)
            {
                continue;
            }

            var stored = property.GetTypeMapping().Converter?.ProviderClrType ?? property.ClrType;
            if ((Nullable.GetUnderlyingType(stored) ?? stored) != typeof(string))
            {
                throw new InvalidOperationException(
                    $"The property '{name}.{MemberPath(property)}' is marked as {(reference ? "" : "not ")}a lookup ([SalesforceReference] or "
                    + "IsSalesforceReference()), but it isn't stored as text. Lookup fields hold record Ids, read as strings: remove the marker.");
            }

            if (!reference && (property.IsPrimaryKey() || property.IsForeignKey()))
            {
                throw new InvalidOperationException(
                    $"The property '{name}.{MemberPath(property)}' is marked as not a lookup ([SalesforceReference(false)] or IsSalesforceReference(false)), "
                    + $"but it's {(property.IsPrimaryKey() ? "the key" : "a foreign key")}, whose values are record Ids: remove the marker.");
            }
        }
    }

    // A complex type's member as Address.City; a property as its name.
    private static string MemberPath(IReadOnlyProperty property)
    {
        var path = property.Name;
        for (var type = property.DeclaringType; type is IReadOnlyComplexType complex; type = complex.ComplexProperty.DeclaringType)
        {
            path = complex.ComplexProperty.Name + "." + path;
        }

        return path;
    }

    protected virtual void ValidateExternalId(IEntityType entityType)
    {
        var externalIds = entityType.GetProperties().Where(p => p.IsSalesforceExternalId()).ToList();
        if (externalIds.Count == 0)
        {
            return;
        }

        var name = entityType.DisplayName();
        if (externalIds.Count > 1)
        {
            throw new InvalidOperationException(
                $"The entity type '{name}' has more than one Salesforce external Id ({string.Join(", ", externalIds.Select(p => p.Name))}). "
                + "Upserts match on a single field.");
        }

        var property = externalIds[0];
        var type = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
        if (property.IsPrimaryKey() || property.GetSalesforceFieldName().Contains('.')
            || !(type == typeof(string) || type == typeof(int) || type == typeof(long) || type == typeof(decimal)))
        {
            throw new InvalidOperationException(
                $"The external Id '{name}.{property.Name}' must be a string or number property mapped to a field of the "
                + "object itself (not its key or a relationship path).");
        }
    }

    protected virtual void ValidateRelationship(IForeignKey foreignKey)
    {
        var dependent = foreignKey.DeclaringEntityType.DisplayName();
        var principal = foreignKey.PrincipalEntityType.DisplayName();

        if (foreignKey.Properties is not [var fkProperty]
            || fkProperty.ClrType != typeof(string)
            || fkProperty.GetSalesforceFieldName().Contains('.'))
        {
            throw new InvalidOperationException(
                $"The relationship from '{dependent}' to '{principal}' must use a single string foreign key property mapped to a "
                + "lookup or master-detail field (e.g. AccountId or Parent__c).");
        }

        if (!foreignKey.PrincipalKey.IsPrimaryKey()
            || foreignKey.PrincipalKey.Properties is not [var principalKey]
            || !string.Equals(principalKey.GetSalesforceFieldName(), "Id", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"The relationship from '{dependent}' to '{principal}' must reference '{principal}'s Id. Salesforce "
                + "relationships always point at the parent record's Id.");
        }
    }

    protected virtual void ValidateConcurrencyTokens(IEntityType entityType)
    {
        var tokens = entityType.GetProperties().Where(p => p.IsConcurrencyToken).ToList();
        if (tokens.Count == 0)
        {
            return;
        }

        var name = entityType.DisplayName();

        if (tokens.Count > 1)
        {
            throw new InvalidOperationException(
                $"The entity type '{name}' has more than one concurrency token ({string.Join(", ", tokens.Select(t => t.Name))}). "
                + "The Salesforce provider supports a single token mapped to LastModifiedDate or SystemModstamp.");
        }

        var token = tokens[0];
        var type = Nullable.GetUnderlyingType(token.ClrType) ?? token.ClrType;

        if (!ConcurrencyTokenFields.Contains(token.GetSalesforceFieldName())
            || (type != typeof(DateTime) && type != typeof(DateTimeOffset))
            || token.GetTypeMapping().Converter != null)
        {
            throw new InvalidOperationException(
                $"The concurrency token '{name}.{token.Name}' is not supported. Salesforce checks concurrency with the "
                + "If-Unmodified-Since header, so the token must be a DateTime or DateTimeOffset property mapped to the "
                + "LastModifiedDate or SystemModstamp field, without a value converter.");
        }
    }
}
