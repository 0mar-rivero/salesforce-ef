using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using SchemaPlan = Microsoft.EntityFrameworkCore.SalesforceSchemaExtensions.SchemaPlan;

namespace Sussman.EntityFrameworkCore.Salesforce.Migrations.Internal;

/// <summary>A migration's operations as one Metadata API deployment, with its history record and the permission set.</summary>
public static partial class MigrationDeployment
{
    private static readonly XNamespace Metadata = SalesforceSchemaExtensions.Metadata;

    public static IReadOnlyDictionary<string, string> Create(
        IReadOnlyList<MigrationOperation> operations, string migrationId, bool revert, IModel? resultingModel, string permissionSet, string apiVersion)
    {
        var plan = new SchemaPlan(new(StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase));
        var deletedFields = new List<string>();
        var deletedObjects = new List<string>();
        foreach (var operation in operations)
        {
            switch (operation)
            {
                case CreateTableOperation create when SchemaModel.IsCustomObject(create.Name):
                    plan.AddObject(create.Name, SchemaPlan.Humanize(SchemaPlan.StripSuffix(create.Name)));
                    foreach (var column in create.Columns.Where(c => c.Name != "Id"))
                    {
                        plan.AddFieldToNewObject(create.Name, column.Name, Definition(column));
                    }

                    break;
                case AddColumnOperation add:
                    plan.AddFieldToExistingObject(add.Table, add.Name, Definition(add));
                    break;
                case AlterColumnOperation alter:
                    plan.AddFieldToExistingObject(alter.Table, alter.Name, Definition(alter));
                    break;
                case DropColumnOperation drop:
                    deletedFields.Add($"{drop.Table}.{drop.Name}");
                    break;
                case DropTableOperation drop when SchemaModel.IsCustomObject(drop.Name):
                    deletedObjects.Add(drop.Name);
                    break;
                case AddForeignKeyOperation or DropForeignKeyOperation:
                    break; // Part of the lookup's column (its Salesforce:ReferenceTo annotation).
                default:
                    throw new NotSupportedException(
                        $"The migration '{migrationId}' has a {operation.GetType().Name}, which has no Metadata API deployment. API names can't be renamed, "
                        + "and there's no SQL to run: add a new field or object, copy the data and drop the old one in a later migration, or make the change in Setup.");
            }
        }

        var files = plan.ToFiles(apiVersion);
        var package = XElement.Parse(files["package.xml"][files["package.xml"].IndexOf("<Package", StringComparison.Ordinal)..]);
        var history = "EFMigrationsHistory." + RecordName(migrationId);
        AddMembers(package, "PermissionSet", permissionSet);
        AddMembers(package, "CustomObject", SalesforceHistoryRepository.TypeName);
        files[$"objects/{SalesforceHistoryRepository.TypeName}.object"] = SchemaPlan.Xml(new XElement(Metadata + "CustomObject",
            Element("label", "EF Migrations History"), Element("pluralLabel", "EF Migrations History"), Element("visibility", "Public"),
            TextField("MigrationId__c", "Migration Id", 255), TextField("ProductVersion__c", "Product Version", 32)));
        if (!revert)
        {
            AddMembers(package, "CustomMetadata", history);
            files[$"customMetadata/{history}.md"] = Record(migrationId);
        }

        files[$"permissionsets/{permissionSet}.permissionset"] = SchemaPlan.Xml(PermissionSet(permissionSet, resultingModel));

        var destructive = new XElement(Metadata + "Package");
        AddMembers(destructive, "CustomField", [.. deletedFields]);
        AddMembers(destructive, "CustomObject", [.. deletedObjects]);
        if (revert)
        {
            AddMembers(destructive, "CustomMetadata", history);
        }

        if (destructive.HasElements)
        {
            files["destructiveChangesPost.xml"] = SchemaPlan.Xml(destructive);
        }

        files["package.xml"] = SchemaPlan.Xml(package);
        return files;
    }

    /// <summary>A field's definition from its column: the reverse of <see cref="SchemaModel"/>'s.</summary>
    private static List<(string Name, object Value)> Definition(ColumnOperation column)
    {
        var match = ColumnType().Match(column.ColumnType ?? "");
        var (type, first, second) = (match.Groups[1].Value, match.Groups[2].Value, match.Groups[3].Value);
        List<(string, object)> external = column[SchemaModel.ExternalId] is true ? [("externalId", "true"), ("unique", "true")] : [];
        switch (type)
        {
            case "Text":
                return [("type", type), ("length", first), .. external];
            case "LongTextArea":
                return [("type", type), ("length", first), ("visibleLines", "3")];
            case "Number":
                return [("type", type), ("precision", first), ("scale", second), .. external];
            case "Checkbox":
                return [("type", type), ("defaultValue", column.DefaultValue is true ? "true" : "false")];
            case "Date" or "DateTime" or "Time":
                return [("type", type)];
            case "Location":
                return [("type", type), ("displayLocationInDecimal", "true"), ("scale", "6")];
            case "Lookup" when column[SchemaModel.ReferenceTo] is string principal && column[SchemaModel.RelationshipName] is string relationship:
                return
                [
                    ("type", type), ("referenceTo", principal), ("relationshipName", relationship),
                    ("relationshipLabel", SchemaPlan.Humanize(relationship)), ("deleteConstraint", "SetNull")
                ];
            case "Picklist" or "MultiselectPicklist" when column[SchemaModel.PicklistValues] is string[] values:
                var valueSet = new XElement(Metadata + "valueSet", Element("restricted", "true"),
                    new XElement(Metadata + "valueSetDefinition", Element("sorted", "false"),
                        values.Select(v => new XElement(Metadata + "value", Element("fullName", v), Element("default", "false"), Element("label", v)))));
                return type == "Picklist" ? [("type", type), ("valueSet", valueSet)] : [("type", type), ("visibleLines", "4"), ("valueSet", valueSet)];
            default:
                throw new NotSupportedException($"The column '{column.Table}.{column.Name}' has the type '{column.ColumnType}', which isn't a custom field type migrations can create.");
        }
    }

    private static XElement PermissionSet(string name, IModel? model)
    {
        var element = new XElement(Metadata + "PermissionSet", Element("label", name.Replace('_', ' ')), Element("hasActivationRequired", "false"),
            new XElement(Metadata + "customMetadataTypeAccesses", Element("enabled", "true"), Element("name", SalesforceHistoryRepository.TypeName)));
        foreach (var entity in model?.GetEntityTypes() ?? [])
        {
            if (SchemaModel.IsCustomObject(entity.Name))
            {
                element.Add(new XElement(Metadata + "objectPermissions", Element("allowCreate", "true"), Element("allowDelete", "true"), Element("allowEdit", "true"),
                    Element("allowRead", "true"), Element("modifyAllRecords", "false"), Element("object", entity.Name), Element("viewAllRecords", "false")));
            }

            element.Add(entity.GetProperties().Where(p => p.Name != "Id").Select(p => new XElement(Metadata + "fieldPermissions",
                Element("editable", "true"), Element("field", $"{entity.Name}.{p.Name}"), Element("readable", "true"))));
        }

        return element;
    }

    private static string Record(string migrationId)
    {
        XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance", xsd = "http://www.w3.org/2001/XMLSchema";
        return new XDeclaration("1.0", "UTF-8", null) + Environment.NewLine + new XElement(Metadata + "CustomMetadata",
            new XAttribute(XNamespace.Xmlns + "xsi", xsi), new XAttribute(XNamespace.Xmlns + "xsd", xsd),
            Element("label", RecordName(migrationId)), Element("protected", "false"),
            Value("MigrationId__c", migrationId), Value("ProductVersion__c", ProductInfo.GetVersion()));

        XElement Value(string field, string value)
            => new(Metadata + "values", Element("field", field), new XElement(Metadata + "value", new XAttribute(xsi + "type", "xsd:string"), value));
    }

    /// <summary>A developer name (40 characters, letters, digits and single underscores) that sorts as the migration does.</summary>
    private static string RecordName(string migrationId)
    {
        var name = "M" + Underscores().Replace(NotInNames().Replace(migrationId, "_"), "_");
        return (name.Length > 40 ? name[..40] : name).TrimEnd('_');
    }

    private static XElement TextField(string name, string label, int length)
        => new(Metadata + "fields", Element("fullName", name), Element("fieldManageability", "DeveloperControlled"), Element("label", label),
            Element("length", length.ToString(System.Globalization.CultureInfo.InvariantCulture)), Element("required", "false"), Element("type", "Text"));

    private static XElement Element(string name, string value) => new(Metadata + name, value);

    private static void AddMembers(XElement package, string type, params string[] members)
    {
        if (members.Length == 0)
        {
            return;
        }

        var types = package.Elements(Metadata + "types").FirstOrDefault(t => (string?)t.Element(Metadata + "name") == type);
        if (types == null)
        {
            package.Add(types = new XElement(Metadata + "types", Element("name", type)));
        }

        types.Add(members.Select(m => Element("members", m)));
    }

    [GeneratedRegex(@"^(\w+)(?:\((\d+)(?:,(\d+))?\))?$")]
    private static partial Regex ColumnType();

    [GeneratedRegex("[^A-Za-z0-9]")]
    private static partial Regex NotInNames();

    [GeneratedRegex("_+")]
    private static partial Regex Underscores();
}
