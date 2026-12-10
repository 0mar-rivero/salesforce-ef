using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

// ReSharper disable once CheckNamespace
namespace Salesforce.EntityFrameworkCore;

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
    public const string FieldPrefix = Prefix + "FieldPrefix";
    public const string Polymorphic = Prefix + "Polymorphic";
}

/// <summary>
/// Model-building and metadata extensions for mapping entities to Salesforce objects and fields.
/// </summary>
public static class SalesforceModelExtensions
{
    /// <summary>
    /// Maps the entity to a Salesforce object (sObject) API name, e.g. <c>Account</c> or <c>Invoice__c</c>.
    /// Defaults to the CLR type name.
    /// </summary>
    public static EntityTypeBuilder ToSalesforceObject(this EntityTypeBuilder builder, string objectName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objectName);
        builder.HasAnnotation(SalesforceAnnotationNames.ObjectName, objectName);
        return builder;
    }

    /// <inheritdoc cref="ToSalesforceObject(EntityTypeBuilder, string)" />
    public static EntityTypeBuilder<TEntity> ToSalesforceObject<TEntity>(this EntityTypeBuilder<TEntity> builder, string objectName)
        where TEntity : class
        => (EntityTypeBuilder<TEntity>)ToSalesforceObject((EntityTypeBuilder)builder, objectName);

    /// <summary>
    /// Maps the property to a Salesforce field API name, e.g. <c>Industry</c> or <c>Amount__c</c>.
    /// Relationship paths such as <c>Owner.Name</c> are supported for reading; such fields are never written.
    /// Defaults to the property name.
    /// </summary>
    public static PropertyBuilder HasSalesforceFieldName(this PropertyBuilder builder, string fieldName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fieldName);
        builder.HasAnnotation(SalesforceAnnotationNames.FieldName, fieldName);
        return builder;
    }

    /// <inheritdoc cref="HasSalesforceFieldName(PropertyBuilder, string)" />
    public static PropertyBuilder<TProperty> HasSalesforceFieldName<TProperty>(this PropertyBuilder<TProperty> builder, string fieldName)
        => (PropertyBuilder<TProperty>)HasSalesforceFieldName((PropertyBuilder)builder, fieldName);

    /// <summary>
    /// Marks the property as the Salesforce external Id field used by <c>DbSet.Upsert(...)</c> to match existing
    /// records, e.g. <c>Account_Number__c</c>. The field must be an External ID field in Salesforce.
    /// </summary>
    public static PropertyBuilder IsSalesforceExternalId(this PropertyBuilder builder)
    {
        builder.HasAnnotation(SalesforceAnnotationNames.ExternalId, true);
        return builder;
    }

    /// <inheritdoc cref="IsSalesforceExternalId(PropertyBuilder)" />
    public static PropertyBuilder<TProperty> IsSalesforceExternalId<TProperty>(this PropertyBuilder<TProperty> builder)
        => (PropertyBuilder<TProperty>)IsSalesforceExternalId((PropertyBuilder)builder);

    /// <summary>Whether the property is the entity's Salesforce external Id.</summary>
    public static bool IsSalesforceExternalId(this IReadOnlyProperty property)
        => property.FindAnnotation(SalesforceAnnotationNames.ExternalId)?.Value is true;

    /// <summary>Gets the property marked with <c>IsSalesforceExternalId()</c>, if any.</summary>
    public static IReadOnlyProperty? FindSalesforceExternalIdProperty(this IReadOnlyEntityType entityType)
        => entityType.GetProperties().FirstOrDefault(p => p.IsSalesforceExternalId());

    /// <inheritdoc cref="FindSalesforceExternalIdProperty(IReadOnlyEntityType)" />
    public static IProperty? FindSalesforceExternalIdProperty(this IEntityType entityType)
        => entityType.GetProperties().FirstOrDefault(p => p.IsSalesforceExternalId());

    /// <summary>
    /// Sets the Salesforce relationship name used to traverse this navigation in SOQL: the parent relationship
    /// (e.g. <c>Account</c>, <c>Parent__r</c>) for a reference navigation, or the child relationship
    /// (e.g. <c>Contacts</c>, <c>Line_Items__r</c>) for a collection navigation.
    /// </summary>
    public static NavigationBuilder HasSalesforceRelationshipName(this NavigationBuilder builder, string relationshipName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relationshipName);
        builder.HasAnnotation(SalesforceAnnotationNames.RelationshipName, relationshipName);
        return builder;
    }

    /// <inheritdoc cref="HasSalesforceRelationshipName(NavigationBuilder, string)" />
    public static NavigationBuilder<TSource, TTarget> HasSalesforceRelationshipName<TSource, TTarget>(
        this NavigationBuilder<TSource, TTarget> builder, string relationshipName)
        where TSource : class
        where TTarget : class
        => (NavigationBuilder<TSource, TTarget>)HasSalesforceRelationshipName((NavigationBuilder)builder, relationshipName);

    /// <summary>
    /// Marks the relationship's lookup field as polymorphic (it can point at several objects, like <c>OwnerId</c> or
    /// <c>WhatId</c>). Needed when only one of the possible parents is mapped; with several, it's detected.
    /// </summary>
    public static ReferenceCollectionBuilder<TPrincipal, TDependent> IsSalesforcePolymorphic<TPrincipal, TDependent>(
        this ReferenceCollectionBuilder<TPrincipal, TDependent> builder)
        where TPrincipal : class
        where TDependent : class
    {
        builder.HasAnnotation(SalesforceAnnotationNames.Polymorphic, true);
        return builder;
    }

    /// <summary>Whether the relationship's lookup field is polymorphic (configured, or shared by several relationships).</summary>
    public static bool IsSalesforcePolymorphic(this IReadOnlyForeignKey foreignKey)
        => foreignKey.FindAnnotation(SalesforceAnnotationNames.Polymorphic)?.Value is true
           || foreignKey.Properties[0].GetContainingForeignKeys()
               .Select(fk => fk.PrincipalEntityType)
               .Distinct()
               .Count() > 1;

    /// <summary>
    /// Gets the parent relationship name used to reach the principal from the dependent, e.g. <c>Account</c> for
    /// <c>AccountId</c> or <c>Parent__r</c> for <c>Parent__c</c>.
    /// </summary>
    public static string GetSalesforceParentRelationshipName(this IReadOnlyForeignKey foreignKey)
    {
        if (foreignKey.DependentToPrincipal?.FindAnnotation(SalesforceAnnotationNames.RelationshipName)?.Value is string name)
        {
            return name;
        }

        var field = foreignKey.Properties[0].GetSalesforceFieldName();
        if (field.EndsWith("__c", StringComparison.OrdinalIgnoreCase))
        {
            return field[..^3] + "__r";
        }

        if (field.Length > 2 && field.EndsWith("Id", StringComparison.Ordinal))
        {
            return field[..^2];
        }

        return foreignKey.DependentToPrincipal?.Name
               ?? throw new InvalidOperationException(
                   $"Cannot infer the Salesforce relationship name for foreign key field '{field}'. Configure it with HasSalesforceRelationshipName().");
    }

    /// <summary>
    /// Gets the child relationship name used to reach the dependents from the principal, e.g. <c>Contacts</c>.
    /// Defaults to the collection navigation's name.
    /// </summary>
    public static string GetSalesforceChildRelationshipName(this IReadOnlyNavigationBase navigation)
        => navigation.FindAnnotation(SalesforceAnnotationNames.RelationshipName)?.Value as string ?? navigation.Name;

    /// <summary>Gets the Salesforce object API name the entity type is mapped to.</summary>
    public static string GetSalesforceObjectName(this IReadOnlyEntityType entityType)
        => entityType.FindAnnotation(SalesforceAnnotationNames.ObjectName)?.Value as string
           ?? entityType.ClrType.Name;

    /// <summary>
    /// Maps the members of a complex property to fields named with this prefix: with <c>"Billing"</c>, an
    /// <c>Address</c> with <c>Street</c> and <c>City</c> maps to <c>BillingStreet</c> and <c>BillingCity</c>. Members
    /// configured with <c>HasSalesforceFieldName</c> keep that name.
    /// </summary>
    public static ComplexPropertyBuilder HasSalesforceFieldPrefix(this ComplexPropertyBuilder builder, string prefix)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        builder.HasPropertyAnnotation(SalesforceAnnotationNames.FieldPrefix, prefix);
        return builder;
    }

    /// <inheritdoc cref="HasSalesforceFieldPrefix(ComplexPropertyBuilder, string)" />
    public static ComplexPropertyBuilder<TComplex> HasSalesforceFieldPrefix<TComplex>(this ComplexPropertyBuilder<TComplex> builder, string prefix)
        where TComplex : notnull
        => (ComplexPropertyBuilder<TComplex>)HasSalesforceFieldPrefix((ComplexPropertyBuilder)builder, prefix);

    /// <summary>Gets the Salesforce field API name the property is mapped to.</summary>
    public static string GetSalesforceFieldName(this IReadOnlyProperty property)
    {
        if (property.FindAnnotation(SalesforceAnnotationNames.FieldName)?.Value is string name)
        {
            return name;
        }

        // A complex type member: prefixed by its complex property's prefix, if any.
        return property.DeclaringType is IReadOnlyComplexType { ComplexProperty: var complexProperty }
               && complexProperty.FindAnnotation(SalesforceAnnotationNames.FieldPrefix)?.Value is string prefix
            ? prefix + property.Name
            : property.Name;
    }
}
