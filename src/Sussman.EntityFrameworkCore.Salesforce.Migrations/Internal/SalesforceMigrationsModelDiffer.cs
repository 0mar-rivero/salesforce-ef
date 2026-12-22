using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Sussman.EntityFrameworkCore.Salesforce.Migrations.Internal;

/// <summary>EF Core's differences, with what a Salesforce org can't do put another way.</summary>
public class SalesforceMigrationsModelDiffer : IMigrationsModelDiffer
{
    public bool HasDifferences(IRelationalModel? source, IRelationalModel? target) => GetDifferences(source, target).Count > 0;

    public IReadOnlyList<MigrationOperation> GetDifferences(IRelationalModel? source, IRelationalModel? target)
    {
        var differ = SchemaModel.Services.CreateDiffer(out var owner);
        using var _ = owner;
        var operations = new List<MigrationOperation>();
        var replaced = new HashSet<(string, string)>();
        foreach (var operation in differ.GetDifferences(source, target))
        {
            switch (operation)
            {
                // A standard object exists in every org: only its custom fields are the model's.
                case CreateTableOperation create when !SchemaModel.IsCustomObject(create.Name):
                    operations.AddRange(create.Columns.Where(c => c.Name != "Id"));
                    operations.AddRange(create.ForeignKeys);
                    break;
                case DropTableOperation drop when !SchemaModel.IsCustomObject(drop.Name):
                    operations.AddRange(source!.FindTable(drop.Name, null)!.Columns.Where(c => c.Name != "Id")
                        .Select(c => new DropColumnOperation { Table = drop.Name, Name = c.Name, IsDestructiveChange = true }));
                    break;

                // EF Core guesses a rename from a removed and an added column of one type. An API name can't be changed by a
                // deployment: it's a removed and an added field, and so data loss, which the migration must show.
                case RenameColumnOperation rename:
                    replaced.Add((rename.Table, rename.NewName));
                    operations.Add(new DropColumnOperation { Table = rename.Table, Name = rename.Name, IsDestructiveChange = true });
                    operations.Add(AddColumn(target!.FindTable(rename.Table, null)!.FindColumn(rename.NewName)!));
                    break;
                case AlterColumnOperation alter when replaced.Contains((alter.Table, alter.Name)):
                    break;
                default:
                    operations.Add(operation);
                    break;
            }
        }

        return operations;
    }

    private static AddColumnOperation AddColumn(IColumn column)
    {
        var property = column.PropertyMappings.First().Property;
        var operation = new AddColumnOperation
        {
            Table = column.Table.Name, Name = column.Name, ColumnType = column.StoreType, IsNullable = column.IsNullable,
            ClrType = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType
        };
        if (!column.IsNullable && operation.ClrType == typeof(bool))
        {
            operation.DefaultValue = false;
        }

        operation.AddAnnotations(column.GetAnnotations());
        return operation;
    }
}
