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

    /// <summary>Gets the Salesforce field API name the property is mapped to.</summary>
    public static string GetSalesforceFieldName(this IReadOnlyProperty property)
        => property.FindAnnotation(SalesforceAnnotationNames.FieldName)?.Value as string
           ?? property.Name;
}
