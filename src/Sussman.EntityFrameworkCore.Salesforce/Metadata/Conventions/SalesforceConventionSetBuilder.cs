using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Microsoft.EntityFrameworkCore.Metadata.Conventions.Infrastructure;
using Sussman.EntityFrameworkCore.Salesforce.Metadata.Internal;

namespace Sussman.EntityFrameworkCore.Salesforce.Metadata.Conventions;

public class SalesforceConventionSetBuilder(ProviderConventionSetBuilderDependencies dependencies)
    : ProviderConventionSetBuilder(dependencies)
{
    public override ConventionSet CreateConventionSet()
    {
        var conventionSet = base.CreateConventionSet();

        // [SalesforceObject], [SalesforceField], [SalesforceExternalId], [SalesforcePicklist], [SalesforceGroupable],
        // [SalesforceFilterable], [SalesforceSortable], [SalesforceReference].
        conventionSet.EntityTypeAddedConventions.Add(new SalesforceObjectAttributeConvention(Dependencies));
        var fieldAttributes = new SalesforceFieldAttributeConvention(Dependencies);
        conventionSet.PropertyAddedConventions.Add(fieldAttributes);
        conventionSet.PropertyFieldChangedConventions.Add(fieldAttributes);
        var externalIdAttributes = new SalesforceExternalIdAttributeConvention(Dependencies);
        conventionSet.PropertyAddedConventions.Add(externalIdAttributes);
        conventionSet.PropertyFieldChangedConventions.Add(externalIdAttributes);
        var picklistAttributes = new SalesforcePicklistAttributeConvention(Dependencies);
        conventionSet.PropertyAddedConventions.Add(picklistAttributes);
        conventionSet.PropertyFieldChangedConventions.Add(picklistAttributes);
        var groupableAttributes = new SalesforceGroupableAttributeConvention(Dependencies);
        conventionSet.PropertyAddedConventions.Add(groupableAttributes);
        conventionSet.PropertyFieldChangedConventions.Add(groupableAttributes);
        var filterableAttributes = new SalesforceFilterableAttributeConvention(Dependencies);
        conventionSet.PropertyAddedConventions.Add(filterableAttributes);
        conventionSet.PropertyFieldChangedConventions.Add(filterableAttributes);
        var sortableAttributes = new SalesforceSortableAttributeConvention(Dependencies);
        conventionSet.PropertyAddedConventions.Add(sortableAttributes);
        conventionSet.PropertyFieldChangedConventions.Add(sortableAttributes);
        var referenceAttributes = new SalesforceReferenceAttributeConvention(Dependencies);
        conventionSet.PropertyAddedConventions.Add(referenceAttributes);
        conventionSet.PropertyFieldChangedConventions.Add(referenceAttributes);

        conventionSet.ModelFinalizingConventions.Add(new SalesforceIdConvention());
        conventionSet.ModelFinalizingConventions.Add(new SalesforceSystemFieldConvention());
        conventionSet.ModelFinalizingConventions.Add(new SalesforceDeleteBehaviorConvention());
        conventionSet.ModelFinalizingConventions.Add(new SalesforceRecordTypeHierarchyConvention());
        // Before the others: relationships it adds are then configured by them like any other.
        var polymorphic = new SalesforcePolymorphicConvention();
        conventionSet.EntityTypeAddedConventions.Add(polymorphic);
        conventionSet.ModelFinalizingConventions.Insert(0, polymorphic);
        return conventionSet;
    }
}

/// <summary>Maps entity classes with <see cref="SalesforceObjectAttribute"/> to their objects.</summary>
public class SalesforceObjectAttributeConvention(ProviderConventionSetBuilderDependencies dependencies)
    : TypeAttributeConventionBase<SalesforceObjectAttribute>(dependencies)
{
    protected override void ProcessEntityTypeAdded(
        IConventionEntityTypeBuilder entityTypeBuilder, SalesforceObjectAttribute attribute, IConventionContext<IConventionEntityTypeBuilder> context)
        => entityTypeBuilder.HasAnnotation(SalesforceAnnotationNames.ObjectName, attribute.Name, fromDataAnnotation: true);
}

/// <summary>Maps properties with <see cref="SalesforceFieldAttribute"/> to their fields.</summary>
public class SalesforceFieldAttributeConvention(ProviderConventionSetBuilderDependencies dependencies)
    : PropertyAttributeConventionBase<SalesforceFieldAttribute>(dependencies)
{
    protected override void ProcessPropertyAdded(
        IConventionPropertyBuilder propertyBuilder, SalesforceFieldAttribute attribute, System.Reflection.MemberInfo clrMember, IConventionContext context)
        => propertyBuilder.HasAnnotation(SalesforceAnnotationNames.FieldName, attribute.Name, fromDataAnnotation: true);
}

/// <summary>Marks properties with <see cref="SalesforceExternalIdAttribute"/> as the external Id.</summary>
public class SalesforceExternalIdAttributeConvention(ProviderConventionSetBuilderDependencies dependencies)
    : PropertyAttributeConventionBase<SalesforceExternalIdAttribute>(dependencies)
{
    protected override void ProcessPropertyAdded(
        IConventionPropertyBuilder propertyBuilder, SalesforceExternalIdAttribute attribute, System.Reflection.MemberInfo clrMember, IConventionContext context)
        => propertyBuilder.HasAnnotation(SalesforceAnnotationNames.ExternalId, true, fromDataAnnotation: true);
}

/// <summary>Marks properties (and complex types' members) with <see cref="SalesforcePicklistAttribute"/> as picklists.</summary>
public class SalesforcePicklistAttributeConvention(ProviderConventionSetBuilderDependencies dependencies)
    : PropertyAttributeConventionBase<SalesforcePicklistAttribute>(dependencies)
{
    protected override void ProcessPropertyAdded(
        IConventionPropertyBuilder propertyBuilder, SalesforcePicklistAttribute attribute, System.Reflection.MemberInfo clrMember, IConventionContext context)
    {
        if (propertyBuilder.HasAnnotation(SalesforceAnnotationNames.Picklist, true, fromDataAnnotation: true) is { } builder
            && attribute.Values.Count > 0)
        {
            builder.HasAnnotation(SalesforceAnnotationNames.PicklistValues, attribute.Values.ToArray(), fromDataAnnotation: true);
        }
    }
}

/// <summary>Marks properties (and complex types' members) with <see cref="SalesforceGroupableAttribute"/> as groupable or not.</summary>
public class SalesforceGroupableAttributeConvention(ProviderConventionSetBuilderDependencies dependencies)
    : PropertyAttributeConventionBase<SalesforceGroupableAttribute>(dependencies)
{
    protected override void ProcessPropertyAdded(
        IConventionPropertyBuilder propertyBuilder, SalesforceGroupableAttribute attribute, System.Reflection.MemberInfo clrMember, IConventionContext context)
        => propertyBuilder.HasAnnotation(SalesforceAnnotationNames.Groupable, attribute.Groupable, fromDataAnnotation: true);
}

/// <summary>Marks properties (and complex types' members) with <see cref="SalesforceFilterableAttribute"/> as filterable or not.</summary>
public class SalesforceFilterableAttributeConvention(ProviderConventionSetBuilderDependencies dependencies)
    : PropertyAttributeConventionBase<SalesforceFilterableAttribute>(dependencies)
{
    protected override void ProcessPropertyAdded(
        IConventionPropertyBuilder propertyBuilder, SalesforceFilterableAttribute attribute, System.Reflection.MemberInfo clrMember, IConventionContext context)
        => propertyBuilder.HasAnnotation(SalesforceAnnotationNames.Filterable, attribute.Filterable, fromDataAnnotation: true);
}

/// <summary>Marks properties (and complex types' members) with <see cref="SalesforceSortableAttribute"/> as sortable or not.</summary>
public class SalesforceSortableAttributeConvention(ProviderConventionSetBuilderDependencies dependencies)
    : PropertyAttributeConventionBase<SalesforceSortableAttribute>(dependencies)
{
    protected override void ProcessPropertyAdded(
        IConventionPropertyBuilder propertyBuilder, SalesforceSortableAttribute attribute, System.Reflection.MemberInfo clrMember, IConventionContext context)
        => propertyBuilder.HasAnnotation(SalesforceAnnotationNames.Sortable, attribute.Sortable, fromDataAnnotation: true);
}

/// <summary>Marks properties with <see cref="SalesforceReferenceAttribute"/> as lookups or not.</summary>
public class SalesforceReferenceAttributeConvention(ProviderConventionSetBuilderDependencies dependencies)
    : PropertyAttributeConventionBase<SalesforceReferenceAttribute>(dependencies)
{
    protected override void ProcessPropertyAdded(
        IConventionPropertyBuilder propertyBuilder, SalesforceReferenceAttribute attribute, System.Reflection.MemberInfo clrMember, IConventionContext context)
        => propertyBuilder.HasAnnotation(SalesforceAnnotationNames.Reference, attribute.Reference, fromDataAnnotation: true);
}

/// <summary>
/// Inheritance maps record types: the hierarchy's discriminator is read from <c>RecordType.DeveloperName</c>, and each
/// concrete type's value is its record type (<c>HasSalesforceRecordType</c>), or, for a root without one, any other.
/// </summary>
public class SalesforceRecordTypeHierarchyConvention : IModelFinalizingConvention
{
    public void ProcessModelFinalizing(IConventionModelBuilder modelBuilder, IConventionContext<IConventionModelBuilder> context)
    {
        foreach (var root in modelBuilder.Metadata.GetEntityTypes().Where(t => t.BaseType == null && t.GetDirectlyDerivedTypes().Any()).ToList())
        {
            // A shadow property of its own: EF Core's default name (Discriminator) could be a mapped CLR property.
            var discriminator = root.Builder.HasDiscriminator(SalesforceRecordTypes.DiscriminatorPropertyName, typeof(string));
            if (discriminator == null || root.FindDiscriminatorProperty() is not { } property || property.ClrType != typeof(string))
            {
                // Configured explicitly with another type: the validator explains.
                continue;
            }

            property.Builder.HasAnnotation(SalesforceAnnotationNames.FieldName, SalesforceRecordTypes.DiscriminatorField);
            property.Builder.HasAnnotation(SalesforceRecordTypes.DiscriminatorAnnotation, true);

            foreach (var type in root.GetDerivedTypesInclusive().Where(t => !t.IsAbstract()))
            {
                // Above EF Core's discriminator convention, which resets values to type names when the property changes;
                // values configured explicitly still win (and are rejected by the validator).
                discriminator.HasValue(type, type.GetSalesforceRecordType() ?? SalesforceRecordTypes.OtherRecordTypes, fromDataAnnotation: true);
            }
        }
    }
}

/// <summary>
/// Salesforce assigns record IDs on insert, so a single-property string key mapped to the <c>Id</c> field is
/// configured as generated on add (unless configured explicitly).
/// </summary>
public class SalesforceIdConvention : IModelFinalizingConvention
{
    public void ProcessModelFinalizing(IConventionModelBuilder modelBuilder, IConventionContext<IConventionModelBuilder> context)
    {
        foreach (var entityType in modelBuilder.Metadata.GetEntityTypes())
        {
            if (entityType.FindPrimaryKey() is { Properties: [var keyProperty] }
                && keyProperty.ClrType == typeof(string)
                && string.Equals(keyProperty.GetSalesforceFieldName(), "Id", StringComparison.OrdinalIgnoreCase))
            {
                keyProperty.Builder.ValueGenerated(ValueGenerated.OnAdd);
            }
        }
    }
}

/// <summary>
/// Salesforce maintains its audit fields itself and rejects writes to them. Properties mapped to them are configured
/// as store-generated (unless configured explicitly), so they are never sent and are refreshed after saving. Those that
/// are date/times (<c>CreatedDate</c>, <c>LastModifiedDate</c>, <c>SystemModstamp</c>), which Salesforce can't group by,
/// are marked as not groupable (<c>IsSalesforceGroupable(false)</c>, unless configured otherwise).
/// </summary>
public class SalesforceSystemFieldConvention : IModelFinalizingConvention
{
    private static readonly HashSet<string> SetOnCreate = new(StringComparer.OrdinalIgnoreCase) { "CreatedDate", "CreatedById" };

    private static readonly HashSet<string> SetOnEveryChange =
        new(StringComparer.OrdinalIgnoreCase) { "LastModifiedDate", "LastModifiedById", "SystemModstamp" };

    // Date/times: "field 'CreatedDate' can not be grouped in a query call" (checked in an org).
    private static readonly HashSet<string> NotGroupable =
        new(StringComparer.OrdinalIgnoreCase) { "CreatedDate", "LastModifiedDate", "SystemModstamp" };

    public void ProcessModelFinalizing(IConventionModelBuilder modelBuilder, IConventionContext<IConventionModelBuilder> context)
    {
        foreach (var entityType in modelBuilder.Metadata.GetEntityTypes())
        {
            foreach (var property in entityType.GetDeclaredProperties())
            {
                var fieldName = property.GetSalesforceFieldName();

                // Also a parent's (Owner.CreatedDate).
                if (NotGroupable.Contains(fieldName[(fieldName.LastIndexOf('.') + 1)..]))
                {
                    property.Builder.HasAnnotation(SalesforceAnnotationNames.Groupable, false);
                }

                if (SetOnCreate.Contains(fieldName))
                {
                    property.Builder.ValueGenerated(ValueGenerated.OnAdd);
                    property.Builder.BeforeSave(PropertySaveBehavior.Ignore);
                    property.Builder.AfterSave(PropertySaveBehavior.Ignore);
                }
                else if (SetOnEveryChange.Contains(fieldName))
                {
                    property.Builder.ValueGenerated(ValueGenerated.OnAddOrUpdate);
                }
            }
        }
    }
}

/// <summary>
/// What happens to child records when their parent is deleted is decided by Salesforce (master-detail and some
/// standard relationships cascade; lookups clear the field or block the delete), not by whether the foreign key
/// property is nullable. Relationships default to <see cref="DeleteBehavior.ClientNoAction"/>, so EF Core leaves
/// tracked children alone; <see cref="DeleteBehavior.Cascade"/> only comes from an explicit <c>OnDelete(...)</c>, which
/// tells the provider that Salesforce deletes the children with their parent.
/// </summary>
public class SalesforceDeleteBehaviorConvention : IModelFinalizingConvention
{
    public void ProcessModelFinalizing(IConventionModelBuilder modelBuilder, IConventionContext<IConventionModelBuilder> context)
    {
        foreach (var foreignKey in modelBuilder.Metadata.GetEntityTypes().SelectMany(e => e.GetDeclaredForeignKeys()))
        {
            // Ownerships must cascade (EF Core 11 validates it); owned types are rejected later with a clearer message.
            if (!foreignKey.IsOwnership
                && foreignKey.GetDeleteBehaviorConfigurationSource() is null or ConfigurationSource.Convention)
            {
                foreignKey.Builder.OnDelete(DeleteBehavior.ClientNoAction);
            }
        }
    }
}

/// <summary>
/// Maps polymorphic lookup properties (of a <see cref="SalesforcePolymorphicAttribute"/> struct or a C# 15 union): the
/// property itself isn't mapped, and its foreign key property (<c>WhatId</c> for <c>What</c>) gets one relationship to
/// each allowed entity type, without a navigation on this side.
/// </summary>
public class SalesforcePolymorphicConvention : IEntityTypeAddedConvention, IModelFinalizingConvention
{
    /// <summary>
    /// Adds the types a polymorphic lookup allows as entity types as soon as its entity is, so that EF Core's conventions
    /// configure them (keys, properties) like any other, and stops the union property from being mapped.
    /// </summary>
    public void ProcessEntityTypeAdded(IConventionEntityTypeBuilder entityTypeBuilder, IConventionContext<IConventionEntityTypeBuilder> context)
    {
        foreach (var polymorphic in SalesforcePolymorphicProperty.FindAll(entityTypeBuilder.Metadata.ClrType))
        {
            entityTypeBuilder.Ignore(polymorphic.Property.Name);
            foreach (var type in polymorphic.Types)
            {
                entityTypeBuilder.ModelBuilder.Entity(type);
            }
        }
    }

    public void ProcessModelFinalizing(IConventionModelBuilder modelBuilder, IConventionContext<IConventionModelBuilder> context)
    {
        foreach (var entityType in modelBuilder.Metadata.GetEntityTypes().ToList())
        {
            var properties = SalesforcePolymorphicProperty.FindAll(entityType.ClrType)
                .Where(p => p.Property.DeclaringType == entityType.ClrType || entityType.BaseType == null)
                .ToList();
            if (properties.Count == 0)
            {
                continue;
            }

            foreach (var polymorphic in properties)
            {
                entityType.Builder.Ignore(polymorphic.Property.Name);

                var foreignKeyProperty = entityType.FindProperty(polymorphic.ForeignKeyPropertyName);
                if (foreignKeyProperty is not { ClrType: var clrType } || clrType != typeof(string))
                {
                    throw new InvalidOperationException(
                        $"The polymorphic lookup '{entityType.DisplayName()}.{polymorphic.Property.Name}' needs a string property "
                        + $"'{polymorphic.ForeignKeyPropertyName}' holding the parent's Id (the lookup field, e.g. WhatId)."
                        + (polymorphic.ForeignKeyPropertyName == polymorphic.Property.Name + "Id"
                            ? " To use another property, name it with [ForeignKey(nameof(...))] on the lookup."
                            : " It's named by [ForeignKey]: check the name, and that the property is a mapped string."));
                }

                foreach (var type in polymorphic.Types)
                {
                    var principal = modelBuilder.Entity(type)?.Metadata
                                    ?? throw new InvalidOperationException(
                                        $"'{type.Name}', allowed by '{entityType.DisplayName()}.{polymorphic.Property.Name}', can't be mapped as an entity type.");

                    if (principal.FindPrimaryKey() == null)
                    {
                        throw new InvalidOperationException(
                            $"'{principal.DisplayName()}', allowed by the polymorphic lookup '{entityType.DisplayName()}.{polymorphic.Property.Name}', "
                            + "has no key. Every allowed type must be an entity with its Id as key.");
                    }

                    // Configured already (e.g. from the parent's side, for a collection such as Account.Tasks).
                    if (entityType.GetForeignKeys().Any(fk => fk.Properties.SequenceEqual([foreignKeyProperty]) && fk.PrincipalEntityType == principal))
                    {
                        continue;
                    }

                    // A foreign key of its own, configured as explicitly as fluent configuration: HasRelationship would reuse
                    // the one another type already has on this property (e.g. Account.Tasks on WhatId), and EF Core removes
                    // convention or attribute relationships that overlap explicit ones.
                    if (((IMutableEntityType)entityType).AddForeignKey(
                            [(IMutableProperty)foreignKeyProperty], ((IMutableEntityType)principal).FindPrimaryKey()!, (IMutableEntityType)principal) == null)
                    {
                        throw new InvalidOperationException(
                            $"The relationship of '{entityType.DisplayName()}.{polymorphic.ForeignKeyPropertyName}' to '{principal.DisplayName()}' "
                            + "conflicts with the model's configuration.");
                    }
                }
            }

            // Names, not the objects: annotations of a compiled model are written as code.
            entityType.Builder.HasAnnotation(SalesforcePolymorphicProperty.AnnotationName, properties.Select(p => p.Property.Name).ToArray());
        }
    }
}
