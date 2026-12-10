using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Salesforce.EntityFrameworkCore.Infrastructure.Internal;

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
        base.Validate(model, logger);

        foreach (var entityType in model.GetEntityTypes())
        {
            ValidateEntityType(entityType);
        }
    }

    protected virtual void ValidateEntityType(IEntityType entityType)
    {
        var name = entityType.DisplayName();

        if (entityType.BaseType != null || entityType.GetDirectlyDerivedTypes().Any())
        {
            throw new InvalidOperationException(
                $"The entity type '{name}' is part of an inheritance hierarchy, which the Salesforce provider does not support. "
                + "Map each Salesforce object to a separate entity type without a mapped base type.");
        }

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
            if (property.IsShadowProperty() && !property.IsForeignKey())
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
