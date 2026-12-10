using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Microsoft.EntityFrameworkCore.Metadata.Conventions.Infrastructure;

namespace Salesforce.EntityFrameworkCore.Metadata.Conventions;

public class SalesforceConventionSetBuilder(ProviderConventionSetBuilderDependencies dependencies)
    : ProviderConventionSetBuilder(dependencies)
{
    public override ConventionSet CreateConventionSet()
    {
        var conventionSet = base.CreateConventionSet();
        conventionSet.ModelFinalizingConventions.Add(new SalesforceIdConvention());
        conventionSet.ModelFinalizingConventions.Add(new SalesforceSystemFieldConvention());
        conventionSet.ModelFinalizingConventions.Add(new SalesforceDeleteBehaviorConvention());
        return conventionSet;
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
/// as store-generated (unless configured explicitly), so they are never sent and are refreshed after saving.
/// </summary>
public class SalesforceSystemFieldConvention : IModelFinalizingConvention
{
    private static readonly HashSet<string> SetOnCreate = new(StringComparer.OrdinalIgnoreCase) { "CreatedDate", "CreatedById" };

    private static readonly HashSet<string> SetOnEveryChange =
        new(StringComparer.OrdinalIgnoreCase) { "LastModifiedDate", "LastModifiedById", "SystemModstamp" };

    public void ProcessModelFinalizing(IConventionModelBuilder modelBuilder, IConventionContext<IConventionModelBuilder> context)
    {
        foreach (var entityType in modelBuilder.Metadata.GetEntityTypes())
        {
            foreach (var property in entityType.GetDeclaredProperties())
            {
                var fieldName = property.GetSalesforceFieldName();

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
