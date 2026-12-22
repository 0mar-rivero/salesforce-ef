using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore;
using Sussman.EntityFrameworkCore.Salesforce;
using Sussman.Salesforce;
using Sussman.EntityFrameworkCore.Salesforce.Metadata.Internal;

namespace Microsoft.EntityFrameworkCore;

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
    /// Maps the entity to the records of one record type of its object, by the record type's developer name (e.g.
    /// <c>Enterprise</c>): queries return only those records (<c>RecordType.DeveloperName = 'Enterprise'</c>), and
    /// inserts create records of that type (setting <c>RecordTypeId</c>, looked up once per context, unless the entity
    /// sets it). Map other entity types to the same object for its other record types, or for all of its records.
    /// </summary>
    public static EntityTypeBuilder HasSalesforceRecordType(this EntityTypeBuilder builder, string developerName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(developerName);
        builder.HasAnnotation(SalesforceAnnotationNames.RecordType, developerName);
        return builder;
    }

    /// <inheritdoc cref="HasSalesforceRecordType(EntityTypeBuilder, string)" />
    public static EntityTypeBuilder<TEntity> HasSalesforceRecordType<TEntity>(this EntityTypeBuilder<TEntity> builder, string developerName)
        where TEntity : class
        => (EntityTypeBuilder<TEntity>)HasSalesforceRecordType((EntityTypeBuilder)builder, developerName);

    /// <summary>The developer name of the record type the entity is mapped to with <c>HasSalesforceRecordType</c>, if any.</summary>
    public static string? GetSalesforceRecordType(this IReadOnlyEntityType entityType)
        => entityType.FindAnnotation(SalesforceAnnotationNames.RecordType)?.Value as string;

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
    /// Sets the Salesforce field of a complex type's member, e.g. a custom address's <c>Home_Address__Street__s</c>
    /// (instead of the complex property's prefix plus the member's name).
    /// </summary>
    public static ComplexTypePropertyBuilder HasSalesforceFieldName(this ComplexTypePropertyBuilder builder, string fieldName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fieldName);
        builder.HasAnnotation(SalesforceAnnotationNames.FieldName, fieldName);
        return builder;
    }

    /// <inheritdoc cref="HasSalesforceFieldName(ComplexTypePropertyBuilder, string)" />
    public static ComplexTypePropertyBuilder<TProperty> HasSalesforceFieldName<TProperty>(this ComplexTypePropertyBuilder<TProperty> builder, string fieldName)
        => (ComplexTypePropertyBuilder<TProperty>)HasSalesforceFieldName((ComplexTypePropertyBuilder)builder, fieldName);

    /// <summary>
    /// Marks a <c>string</c> property as mapped to a picklist field, e.g. <c>Industry</c>.
    /// Range comparisons on it (<c>string.Compare(a.Industry, "M") &lt; 0</c>) are then refused: Salesforce evaluates
    /// text ranges on picklists inconsistently (nulls, negations). Equality and <c>Contains</c> on a list of values
    /// translate as usual. The scaffolder marks the picklists it maps to strings, and
    /// <c>ValidateSalesforceModelAsync</c> warns about unmarked ones. An enum property needs no marker.
    /// <see cref="SalesforcePicklistAttribute"/> (<c>[SalesforcePicklist]</c>) is the attribute form;
    /// <c>IsSalesforcePicklist(false)</c> unmarks a property the attribute marks (and drops its values).
    /// </summary>
    public static PropertyBuilder IsSalesforcePicklist(this PropertyBuilder builder, bool picklist = true)
    {
        builder.HasAnnotation(SalesforceAnnotationNames.Picklist, picklist);
        if (!picklist)
        {
            builder.Metadata.RemoveAnnotation(SalesforceAnnotationNames.PicklistValues);
        }

        return builder;
    }

    /// <inheritdoc cref="IsSalesforcePicklist(PropertyBuilder, bool)" />
    public static PropertyBuilder<TProperty> IsSalesforcePicklist<TProperty>(this PropertyBuilder<TProperty> builder, bool picklist = true)
        => (PropertyBuilder<TProperty>)IsSalesforcePicklist((PropertyBuilder)builder, picklist);

    /// <summary>
    /// Marks a <c>string</c> property as mapped to a picklist field (see <see cref="IsSalesforcePicklist(PropertyBuilder, bool)"/>)
    /// whose values are, in the field's order, <paramref name="values"/>: Salesforce sorts a picklist in its values' order
    /// (<c>Industry</c>'s <c>Other</c> after <c>Technology</c>), and so do the in-memory org (<c>UseSalesforceInMemory</c>) and
    /// orderings computed on the client (of a final <c>GroupBy</c>'s groups), with values not listed after the listed
    /// ones, as Salesforce sorts values its picklist doesn't have. The scaffolder lists a picklist's active values, and
    /// <c>ValidateSalesforceModelAsync</c> warns when they differ from the org's. <c>[SalesforcePicklist("Hot", "Warm", "Cold")]</c>
    /// is the attribute form. An enum's members give its order instead.
    /// </summary>
    public static PropertyBuilder IsSalesforcePicklist(this PropertyBuilder builder, params string[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        builder.HasAnnotation(SalesforceAnnotationNames.Picklist, true);
        SetPicklistValues(builder.Metadata, values);
        return builder;
    }

    /// <inheritdoc cref="IsSalesforcePicklist(PropertyBuilder, string[])" />
    public static PropertyBuilder<TProperty> IsSalesforcePicklist<TProperty>(this PropertyBuilder<TProperty> builder, params string[] values)
        => (PropertyBuilder<TProperty>)IsSalesforcePicklist((PropertyBuilder)builder, values);

    /// <summary>
    /// Marks a complex type's <c>string</c> member as mapped to a picklist field, e.g. an address's <c>CountryCode</c>
    /// when the org has state and country picklists. See <see cref="IsSalesforcePicklist(PropertyBuilder, bool)"/>.
    /// </summary>
    public static ComplexTypePropertyBuilder IsSalesforcePicklist(this ComplexTypePropertyBuilder builder, bool picklist = true)
    {
        builder.HasAnnotation(SalesforceAnnotationNames.Picklist, picklist);
        if (!picklist)
        {
            builder.Metadata.RemoveAnnotation(SalesforceAnnotationNames.PicklistValues);
        }

        return builder;
    }

    /// <inheritdoc cref="IsSalesforcePicklist(ComplexTypePropertyBuilder, bool)" />
    public static ComplexTypePropertyBuilder<TProperty> IsSalesforcePicklist<TProperty>(this ComplexTypePropertyBuilder<TProperty> builder, bool picklist = true)
        => (ComplexTypePropertyBuilder<TProperty>)IsSalesforcePicklist((ComplexTypePropertyBuilder)builder, picklist);

    /// <summary>
    /// Marks a complex type's <c>string</c> member as mapped to a picklist field with <paramref name="values"/>, in the
    /// field's order. See <see cref="IsSalesforcePicklist(PropertyBuilder, string[])"/>.
    /// </summary>
    public static ComplexTypePropertyBuilder IsSalesforcePicklist(this ComplexTypePropertyBuilder builder, params string[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        builder.HasAnnotation(SalesforceAnnotationNames.Picklist, true);
        SetPicklistValues(builder.Metadata, values);
        return builder;
    }

    /// <inheritdoc cref="IsSalesforcePicklist(ComplexTypePropertyBuilder, string[])" />
    public static ComplexTypePropertyBuilder<TProperty> IsSalesforcePicklist<TProperty>(this ComplexTypePropertyBuilder<TProperty> builder, params string[] values)
        => (ComplexTypePropertyBuilder<TProperty>)IsSalesforcePicklist((ComplexTypePropertyBuilder)builder, values);

    private static void SetPicklistValues(IMutableProperty property, string[] values)
    {
        if (values.Length == 0)
        {
            property.RemoveAnnotation(SalesforceAnnotationNames.PicklistValues);
        }
        else
        {
            property.SetAnnotation(SalesforceAnnotationNames.PicklistValues, values.ToArray());
        }
    }

    /// <summary>Whether the property is marked with <c>IsSalesforcePicklist()</c> or <c>[SalesforcePicklist]</c>.</summary>
    public static bool IsSalesforcePicklist(this IReadOnlyProperty property)
        => property.FindAnnotation(SalesforceAnnotationNames.Picklist)?.Value is true;

    /// <summary>
    /// The values of a <c>string</c> picklist in the field's order, as given to <c>IsSalesforcePicklist(...)</c> or
    /// <c>[SalesforcePicklist(...)]</c>; null when the model doesn't list them (it then sorts as text on the client).
    /// </summary>
    public static IReadOnlyList<string>? GetSalesforcePicklistValues(this IReadOnlyProperty property)
        => property.FindAnnotation(SalesforceAnnotationNames.Picklist)?.Value is true
           && property.FindAnnotation(SalesforceAnnotationNames.PicklistValues)?.Value is string[] { Length: > 0 } values
            ? values
            : null;

    /// <summary>
    /// Whether an enum property is marked with <c>IsSalesforcePicklist(false)</c>: mapped to a text field, which Salesforce
    /// sorts as text, not to a picklist, which it sorts in the values' order.
    /// </summary>
    internal static bool IsSalesforceTextEnum(this IReadOnlyProperty property)
        => property.FindAnnotation(SalesforceAnnotationNames.Picklist)?.Value is false
           && (Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType).IsEnum;

    /// <summary>
    /// Marks the property as mapped to a field Salesforce can't group by (<c>groupable</c> is false in the describe): a
    /// date/time, a number with decimals, a currency, a percent, a long text area, an auto-number. SOQL's <c>GROUP BY</c>
    /// of it fails in Salesforce ("field can not be grouped"), so the provider refuses the queries that need one up front:
    /// a <c>GroupBy</c> by it with a <c>Select</c> of aggregates, <c>Distinct</c> of it, <c>Rollup</c>/<c>Cube</c>.
    /// Functions of it still group (<c>o.CreatedDate.Year</c>), and a final <c>GroupBy</c> (returning the groups) groups
    /// on the client. The scaffolder marks the fields the org describes as not groupable, properties mapped to
    /// <c>CreatedDate</c>, <c>LastModifiedDate</c> and <c>SystemModstamp</c> are marked by convention, and
    /// <c>ValidateSalesforceModelAsync</c> reports unmarked ones. <see cref="SalesforceGroupableAttribute"/>
    /// (<c>[SalesforceGroupable(false)]</c>) is the attribute form.
    /// </summary>
    public static PropertyBuilder IsSalesforceGroupable(this PropertyBuilder builder, bool groupable = true)
    {
        builder.HasAnnotation(SalesforceAnnotationNames.Groupable, groupable);
        return builder;
    }

    /// <inheritdoc cref="IsSalesforceGroupable(PropertyBuilder, bool)" />
    public static PropertyBuilder<TProperty> IsSalesforceGroupable<TProperty>(this PropertyBuilder<TProperty> builder, bool groupable = true)
        => (PropertyBuilder<TProperty>)IsSalesforceGroupable((PropertyBuilder)builder, groupable);

    /// <summary>
    /// Marks a complex type's member as mapped to a field Salesforce can't group by, e.g. an address's <c>Latitude</c>. See
    /// <see cref="IsSalesforceGroupable(PropertyBuilder, bool)"/>.
    /// </summary>
    public static ComplexTypePropertyBuilder IsSalesforceGroupable(this ComplexTypePropertyBuilder builder, bool groupable = true)
    {
        builder.HasAnnotation(SalesforceAnnotationNames.Groupable, groupable);
        return builder;
    }

    /// <inheritdoc cref="IsSalesforceGroupable(ComplexTypePropertyBuilder, bool)" />
    public static ComplexTypePropertyBuilder<TProperty> IsSalesforceGroupable<TProperty>(this ComplexTypePropertyBuilder<TProperty> builder, bool groupable = true)
        => (ComplexTypePropertyBuilder<TProperty>)IsSalesforceGroupable((ComplexTypePropertyBuilder)builder, groupable);

    /// <summary>
    /// Whether SOQL can group by the property's field: true unless it's marked with <c>IsSalesforceGroupable(false)</c> or
    /// <c>[SalesforceGroupable(false)]</c> (or by convention).
    /// </summary>
    public static bool IsSalesforceGroupable(this IReadOnlyProperty property)
        => property.FindAnnotation(SalesforceAnnotationNames.Groupable)?.Value is not false;

    /// <summary>
    /// Marks the property as mapped to a field Salesforce can't filter on (<c>filterable</c> is false in the describe): a
    /// long text area (<c>Description</c>), some computed fields (<c>Opportunity.HasOpenActivity</c>). A condition on it in
    /// SOQL's <c>WHERE</c> or <c>HAVING</c> fails in Salesforce ("field 'Description' can not be filtered in a query
    /// call"; in a child subquery only when there are parent records), so the provider refuses the queries that would send
    /// one up front: a <c>Where</c> on it (also of a parent's field, of children in <c>Any</c>, <c>Count</c> or a
    /// projection, of groups), <c>Count</c>/<c>Any</c>/<c>First</c> with such a condition. Filter on the client after
    /// <c>AsEnumerable()</c>; a <c>Where</c> of a final <c>GroupBy</c>'s groups on such a key is applied on the client. The
    /// scaffolder marks the fields the org describes as not filterable, and <c>ValidateSalesforceModelAsync</c> reports
    /// unmarked ones. <see cref="SalesforceFilterableAttribute"/> (<c>[SalesforceFilterable(false)]</c>) is the attribute
    /// form.
    /// </summary>
    public static PropertyBuilder IsSalesforceFilterable(this PropertyBuilder builder, bool filterable = true)
    {
        builder.HasAnnotation(SalesforceAnnotationNames.Filterable, filterable);
        return builder;
    }

    /// <inheritdoc cref="IsSalesforceFilterable(PropertyBuilder, bool)" />
    public static PropertyBuilder<TProperty> IsSalesforceFilterable<TProperty>(this PropertyBuilder<TProperty> builder, bool filterable = true)
        => (PropertyBuilder<TProperty>)IsSalesforceFilterable((PropertyBuilder)builder, filterable);

    /// <summary>
    /// Marks a complex type's member as mapped to a field Salesforce can't filter on. See
    /// <see cref="IsSalesforceFilterable(PropertyBuilder, bool)"/>.
    /// </summary>
    public static ComplexTypePropertyBuilder IsSalesforceFilterable(this ComplexTypePropertyBuilder builder, bool filterable = true)
    {
        builder.HasAnnotation(SalesforceAnnotationNames.Filterable, filterable);
        return builder;
    }

    /// <inheritdoc cref="IsSalesforceFilterable(ComplexTypePropertyBuilder, bool)" />
    public static ComplexTypePropertyBuilder<TProperty> IsSalesforceFilterable<TProperty>(this ComplexTypePropertyBuilder<TProperty> builder, bool filterable = true)
        => (ComplexTypePropertyBuilder<TProperty>)IsSalesforceFilterable((ComplexTypePropertyBuilder)builder, filterable);

    /// <summary>
    /// Whether SOQL can filter on the property's field: true unless it's marked with <c>IsSalesforceFilterable(false)</c>
    /// or <c>[SalesforceFilterable(false)]</c>.
    /// </summary>
    public static bool IsSalesforceFilterable(this IReadOnlyProperty property)
        => property.FindAnnotation(SalesforceAnnotationNames.Filterable)?.Value is not false;

    /// <summary>
    /// Marks the property as mapped to a field Salesforce can't sort by (<c>sortable</c> is false in the describe): most
    /// long text areas (<c>Description</c>; <c>Case.Comments</c> sorts), some computed fields
    /// (<c>Opportunity.HasOpenActivity</c>). SOQL's <c>ORDER BY</c> of it fails in Salesforce ("field 'Description' can not
    /// be sorted in a query call"; in a child subquery only when there are parent records), so the provider refuses an
    /// <c>OrderBy</c>/<c>ThenBy</c> by it up front (also of a parent's field, of children, of groups, and before
    /// <c>Last</c>, which reverses the ordering). Sort on the client after <c>AsEnumerable()</c>. The scaffolder marks the
    /// fields the org describes as not sortable, and <c>ValidateSalesforceModelAsync</c> reports unmarked ones.
    /// <see cref="SalesforceSortableAttribute"/> (<c>[SalesforceSortable(false)]</c>) is the attribute form.
    /// </summary>
    public static PropertyBuilder IsSalesforceSortable(this PropertyBuilder builder, bool sortable = true)
    {
        builder.HasAnnotation(SalesforceAnnotationNames.Sortable, sortable);
        return builder;
    }

    /// <inheritdoc cref="IsSalesforceSortable(PropertyBuilder, bool)" />
    public static PropertyBuilder<TProperty> IsSalesforceSortable<TProperty>(this PropertyBuilder<TProperty> builder, bool sortable = true)
        => (PropertyBuilder<TProperty>)IsSalesforceSortable((PropertyBuilder)builder, sortable);

    /// <summary>
    /// Marks a complex type's member as mapped to a field Salesforce can't sort by. See
    /// <see cref="IsSalesforceSortable(PropertyBuilder, bool)"/>.
    /// </summary>
    public static ComplexTypePropertyBuilder IsSalesforceSortable(this ComplexTypePropertyBuilder builder, bool sortable = true)
    {
        builder.HasAnnotation(SalesforceAnnotationNames.Sortable, sortable);
        return builder;
    }

    /// <inheritdoc cref="IsSalesforceSortable(ComplexTypePropertyBuilder, bool)" />
    public static ComplexTypePropertyBuilder<TProperty> IsSalesforceSortable<TProperty>(this ComplexTypePropertyBuilder<TProperty> builder, bool sortable = true)
        => (ComplexTypePropertyBuilder<TProperty>)IsSalesforceSortable((ComplexTypePropertyBuilder)builder, sortable);

    /// <summary>
    /// Whether SOQL can sort by the property's field: true unless it's marked with <c>IsSalesforceSortable(false)</c> or
    /// <c>[SalesforceSortable(false)]</c>.
    /// </summary>
    public static bool IsSalesforceSortable(this IReadOnlyProperty property)
        => property.FindAnnotation(SalesforceAnnotationNames.Sortable)?.Value is not false;

    /// <summary>
    /// Marks a <c>string</c> property as mapped to a lookup field (<c>reference</c> in the describe), whose values are
    /// record Ids, e.g. a custom lookup without a relationship in the model (<c>Partner__c</c>); with <c>false</c>, as
    /// mapped to a text field though its name ends in <c>Id</c> (<c>JigsawContactId</c>). Where text is compared on the
    /// client (<c>CompareTextOnClient()</c>), a lookup's values are compared as Salesforce compares Ids (a 15-character Id
    /// matches its 18-character form), and text's ignoring case. Unmarked, the key and foreign keys are lookups, and so are
    /// fields whose names end in <c>Id</c> (<c>OwnerId</c>). The scaffolder marks the fields that rule gets wrong, and
    /// <c>ValidateSalesforceModelAsync</c> reports them in a context that compares text on the client.
    /// <see cref="SalesforceReferenceAttribute"/> (<c>[SalesforceReference]</c>) is the attribute form.
    /// </summary>
    public static PropertyBuilder IsSalesforceReference(this PropertyBuilder builder, bool reference = true)
    {
        builder.HasAnnotation(SalesforceAnnotationNames.Reference, reference);
        return builder;
    }

    /// <inheritdoc cref="IsSalesforceReference(PropertyBuilder, bool)" />
    public static PropertyBuilder<TProperty> IsSalesforceReference<TProperty>(this PropertyBuilder<TProperty> builder, bool reference = true)
        => (PropertyBuilder<TProperty>)IsSalesforceReference((PropertyBuilder)builder, reference);

    /// <summary>
    /// Whether the property's values are record Ids, compared as Salesforce compares Ids: a key or foreign key stored as
    /// text, a property marked with <c>IsSalesforceReference()</c> or <c>[SalesforceReference]</c>, or, unmarked, one stored
    /// as text and mapped to a field whose name ends in <c>Id</c> (<c>OwnerId</c>).
    /// </summary>
    public static bool IsSalesforceReference(this IReadOnlyProperty property)
        => (property.GetValueConverter()?.ProviderClrType ?? property.GetProviderClrType() ?? property.ClrType) is var stored
           && (Nullable.GetUnderlyingType(stored) ?? stored) == typeof(string)
           && (property.IsPrimaryKey() || property.IsForeignKey()
               || (property.FindAnnotation(SalesforceAnnotationNames.Reference)?.Value is bool reference
                   ? reference
                   : property.GetSalesforceFieldName().EndsWith("Id", StringComparison.Ordinal)));

    /// <summary>
    /// Marks the property as the Salesforce external Id field used by <c>DbSet.Upsert(...)</c> to match existing
    /// records, e.g. <c>Account_Number__c</c>. The field must be an External ID field in Salesforce.
    /// </summary>
    public static PropertyBuilder IsSalesforceExternalId(this PropertyBuilder builder)
    {
        // Fluent configuration takes over from another property's [SalesforceExternalId] (two fluent ones are an error).
        foreach (var other in builder.Metadata.DeclaringType.GetProperties().Where(p => p != builder.Metadata).Cast<IConventionProperty>())
        {
            if (other.FindAnnotation(SalesforceAnnotationNames.ExternalId)?.GetConfigurationSource() == ConfigurationSource.DataAnnotation)
            {
                other.RemoveAnnotation(SalesforceAnnotationNames.ExternalId);
            }
        }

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
    /// Sets the parent relationship name of a lookup field, for a foreign key without a navigation to configure it on: a
    /// polymorphic lookup's (<c>b.Property(e =&gt; e.Regarding__c).HasSalesforceRelationshipName("Related_Record__r")</c>).
    /// By default it's inferred from the field (<c>WhatId</c> → <c>What</c>, <c>Regarding__c</c> → <c>Regarding__r</c>).
    /// </summary>
    public static PropertyBuilder HasSalesforceRelationshipName(this PropertyBuilder builder, string relationshipName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relationshipName);
        builder.HasAnnotation(SalesforceAnnotationNames.RelationshipName, relationshipName);
        return builder;
    }

    /// <inheritdoc cref="HasSalesforceRelationshipName(PropertyBuilder, string)" />
    public static PropertyBuilder<TProperty> HasSalesforceRelationshipName<TProperty>(this PropertyBuilder<TProperty> builder, string relationshipName)
        => (PropertyBuilder<TProperty>)HasSalesforceRelationshipName((PropertyBuilder)builder, relationshipName);

    /// <summary>
    /// Whether the relationship's lookup field is polymorphic: the foreign key of a polymorphic lookup property (see
    /// <see cref="SalesforcePolymorphicAttribute"/>), or shared by relationships to several objects.
    /// </summary>
    internal static bool IsSalesforcePolymorphic(this IReadOnlyForeignKey foreignKey)
        => Sussman.EntityFrameworkCore.Salesforce.Metadata.Internal.SalesforcePolymorphicProperty.For(foreignKey.DeclaringEntityType)
               .Any(p => p.ForeignKeyPropertyName == foreignKey.Properties[0].Name)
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
        if ((foreignKey.DependentToPrincipal?.FindAnnotation(SalesforceAnnotationNames.RelationshipName)
             ?? foreignKey.Properties[0].FindAnnotation(SalesforceAnnotationNames.RelationshipName))?.Value is string name)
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
           // Types of an inheritance hierarchy (record types) map to the root's object.
           ?? (entityType.BaseType != null ? entityType.GetRootType().GetSalesforceObjectName() : entityType.ClrType.Name);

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

    /// <summary>
    /// Maps a complex property to a geolocation field, e.g. <c>Store_Location__c</c>: its members <c>Latitude</c> and
    /// <c>Longitude</c> map to <c>Store_Location__Latitude__s</c> and <c>Store_Location__Longitude__s</c>, and
    /// <c>EF.Functions.Distance</c> uses the field. A <see cref="SalesforceGeolocation"/> property maps to the custom
    /// field named after it without this.
    /// </summary>
    public static ComplexPropertyBuilder HasSalesforceGeolocation(this ComplexPropertyBuilder builder, string fieldName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fieldName);
        if (!fieldName.EndsWith("__c", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"'{fieldName}' isn't a custom geolocation field (Name__c). For a standard compound field, name its members with "
                + "HasSalesforceFieldPrefix or HasSalesforceFieldName.",
                nameof(fieldName));
        }

        builder.HasPropertyAnnotation(SalesforceAnnotationNames.CompoundField, fieldName);
        return builder;
    }

    /// <inheritdoc cref="HasSalesforceGeolocation(ComplexPropertyBuilder, string)" />
    public static ComplexPropertyBuilder<TComplex> HasSalesforceGeolocation<TComplex>(this ComplexPropertyBuilder<TComplex> builder, string fieldName)
        where TComplex : notnull
        => (ComplexPropertyBuilder<TComplex>)HasSalesforceGeolocation((ComplexPropertyBuilder)builder, fieldName);

    /// <summary>
    /// The compound field a complex property maps to, as <c>EF.Functions.Distance</c> names it: the geolocation field
    /// (<c>HasSalesforceGeolocation</c>, or a <see cref="SalesforceGeolocation"/> property's <c>Name__c</c>), or the
    /// address of a prefix (<c>Billing</c> → <c>BillingAddress</c>); null when there's none.
    /// </summary>
    public static string? GetSalesforceCompoundFieldName(this IReadOnlyComplexProperty complexProperty)
    {
        if (complexProperty.FindAnnotation(SalesforceAnnotationNames.CompoundField)?.Value is string name)
        {
            return name;
        }

        if (complexProperty.FindAnnotation(SalesforceAnnotationNames.FieldPrefix)?.Value is string prefix)
        {
            return prefix + "Address";
        }

        return complexProperty.ClrType == typeof(SalesforceGeolocation)
            ? complexProperty.Name.EndsWith("__c", StringComparison.OrdinalIgnoreCase) ? complexProperty.Name : complexProperty.Name + "__c"
            : null;
    }

    /// <summary>Gets the Salesforce field API name the property is mapped to.</summary>
    public static string GetSalesforceFieldName(this IReadOnlyProperty property)
    {
        if (property.FindAnnotation(SalesforceAnnotationNames.FieldName)?.Value is string name)
        {
            return name;
        }

        if (property.DeclaringType is not IReadOnlyComplexType { ComplexProperty: var complexProperty })
        {
            return property.Name;
        }

        // A complex type member: prefixed by its complex property's prefix, if any.
        if (complexProperty.FindAnnotation(SalesforceAnnotationNames.FieldPrefix)?.Value is string prefix)
        {
            return prefix + property.Name;
        }

        // A custom geolocation's (or address's) component: Location__c's Latitude is Location__Latitude__s.
        return complexProperty.GetSalesforceCompoundFieldName() is { } compound && compound.EndsWith("__c", StringComparison.OrdinalIgnoreCase)
            ? compound[..^3] + "__" + property.Name + "__s"
            : property.Name;
    }
}
