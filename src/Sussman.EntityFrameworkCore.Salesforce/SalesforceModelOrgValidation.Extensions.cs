using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore;
using Sussman.EntityFrameworkCore.Salesforce.Infrastructure.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;
using Sussman.EntityFrameworkCore.Salesforce;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;
using Sussman.Salesforce;
using System.Net;
using Sussman.EntityFrameworkCore.Salesforce.Metadata.Internal;

namespace Microsoft.EntityFrameworkCore;

public static partial class SalesforceDatabaseFacadeExtensions
{
    /// <summary>
    /// Compares the model with the org's metadata (the describe API) and reports every mismatch at once: missing
    /// objects and fields, incompatible types, writes to read-only fields, wrong relationship names, and more.
    /// Call it at startup or in a test to catch mapping mistakes before the first query fails.
    /// </summary>
    /// <remarks>Makes one describe request per mapped object.</remarks>
    public static async Task<SalesforceModelValidationResult> ValidateSalesforceModelAsync(
        this DatabaseFacade database,
        CancellationToken cancellationToken = default)
    {
        var client = database.GetService<ISalesforceClient>();
        var model = database.GetService<ICurrentDbContext>().Context.Model;
        // Whether lookups and text are told apart: only where text is compared on the client (CompareTextOnClient).
        var comparesTextOnClient = SalesforceOptionsExtension.ComparesTextOnClientOf(database.GetService<IDbContextOptions>());

        var descriptions = new Dictionary<string, SalesforceObjectDescription?>(StringComparer.OrdinalIgnoreCase);
        var issues = new List<SalesforceModelIssue>();

        async Task<SalesforceObjectDescription?> DescribeAsync(string objectName)
        {
            if (!descriptions.TryGetValue(objectName, out var description))
            {
                try
                {
                    description = await client.DescribeAsync(objectName, cancellationToken).ConfigureAwait(false);
                }
                catch (SalesforceApiException e) when (e.StatusCode == HttpStatusCode.NotFound || e.ErrorCode == "NOT_FOUND")
                {
                    description = null;
                }

                descriptions[objectName] = description;
            }

            return description;
        }

        foreach (var entityType in model.GetEntityTypes())
        {
            var objectName = entityType.GetSalesforceObjectName();
            var description = await DescribeAsync(objectName).ConfigureAwait(false);

            if (description == null)
            {
                issues.Add(Error(entityType, null,
                    $"The object '{objectName}' doesn't exist, or the API user can't access it. Check ToSalesforceObject(...) and the user's permissions."));
                continue;
            }

            // A derived type (record type) of a hierarchy: only what it adds, its base type checks the rest.
            var isDerived = entityType.BaseType != null;
            var ungroupable = new List<(string Member, string Text)>();
            foreach (var property in isDerived ? entityType.GetFlattenedDeclaredProperties() : entityType.GetFlattenedProperties())
            {
                CheckProperty(entityType, property, description, issues, comparesTextOnClient, ungroupable);
            }

            // One issue for all of them: unmarked date/times and currencies are many in a hand-written model.
            if (ungroupable.Count > 0)
            {
                issues.Add(Warning(entityType, ungroupable.Count == 1 ? ungroupable[0].Member : null,
                    $"Salesforce can't group by {string.Join(", ", ungroupable.Select(u => u.Text))} "
                    + "(not groupable in the describe), so a GroupBy with aggregates or a Distinct of "
                    + (ungroupable.Count == 1 ? "it" : "them") + " fails in Salesforce (\"can not be grouped in a query call\"). Mark "
                    + (ungroupable.Count == 1 ? "it" : "them") + " with IsSalesforceGroupable(false) or [SalesforceGroupable(false)], so that the "
                    + "provider (and the in-memory org) refuses such queries up front, saying what to write instead."));
            }

            if (entityType.GetSalesforceRecordType() is { } recordType)
            {
                CheckRecordType(entityType, recordType, description, issues);
            }

            foreach (var foreignKey in isDerived ? entityType.GetDeclaredForeignKeys() : entityType.GetForeignKeys())
            {
                CheckParentRelationship(entityType, foreignKey, description, issues);
            }

            foreach (var navigation in (isDerived ? entityType.GetDeclaredNavigations() : entityType.GetNavigations()).Where(n => n.IsCollection))
            {
                CheckChildRelationship(entityType, navigation, description, issues);
            }
        }

        return new SalesforceModelValidationResult(issues);
    }

    /// <summary>How a string picklist's listed values differ from the field's active values (in its order), or null.</summary>
    private static string? PicklistValuesDiffer(IReadOnlyList<string> listed, SalesforceFieldDescription field)
    {
        var active = (field.PicklistValues ?? []).Where(v => v.Active).Select(v => v.Value).ToList();
        // Matched as SOQL's = matches text.
        var comparer = Sussman.EntityFrameworkCore.Salesforce.Query.Internal.SalesforceCaseMapping.Comparer;
        var missing = active.Except(listed, comparer).ToList();
        var extra = listed.Except(active, comparer).ToList();
        var reordered = !listed.Intersect(active, comparer)
            .SequenceEqual(active.Intersect(listed, comparer), comparer);
        var differences = new List<string>();
        if (missing.Count > 0)
        {
            differences.Add($"missing {Quoted(missing)}");
        }

        if (extra.Count > 0)
        {
            differences.Add($"{Quoted(extra)} {(extra.Count == 1 ? "isn't an active value" : "aren't active values")}");
        }

        if (reordered)
        {
            differences.Add($"they're in another order (the org's is {Quoted(active)})");
        }

        return differences.Count == 0 ? null : string.Join("; ", differences);

        // Long lists (a country picklist's 200 values) cut short.
        static string Quoted(IReadOnlyList<string> values)
            => string.Join(", ", values.Take(20).Select(v => $"'{v}'")) + (values.Count > 20 ? $" and {values.Count - 20} more" : "");
    }

    private static void CheckRecordType(
        IEntityType entityType, string developerName, SalesforceObjectDescription description, List<SalesforceModelIssue> issues)
    {
        var recordTypes = (description.RecordTypeInfos ?? []).Where(r => !r.Master).ToList();
        var match = recordTypes.FirstOrDefault(r => string.Equals(r.DeveloperName, developerName, StringComparison.OrdinalIgnoreCase));
        if (match == null)
        {
            issues.Add(Error(entityType, null,
                $"'{description.Name}' has no record type '{developerName}' available to the API user"
                + (recordTypes.Count > 0 ? $" (it has {string.Join(", ", recordTypes.Select(r => r.DeveloperName))})." : ".")));
        }
        else if (!match.Active || !match.Available)
        {
            issues.Add(Warning(entityType, null,
                $"The record type '{developerName}' of '{description.Name}' is {(match.Active ? "not available to the API user" : "inactive")}, so inserts fail."));
        }
    }

    private static void CheckProperty(
        IEntityType entityType, IProperty property, SalesforceObjectDescription description, List<SalesforceModelIssue> issues,
        bool comparesTextOnClient, List<(string Member, string Text)> ungroupable)
    {
        var fieldName = property.GetSalesforceFieldName();

        if (fieldName.Contains('.'))
        {
            // Relationship path such as Owner.Name: check the first hop.
            var relationship = fieldName[..fieldName.IndexOf('.')];
            if (!description.Fields.Any(f => string.Equals(f.RelationshipName, relationship, StringComparison.OrdinalIgnoreCase)))
            {
                issues.Add(Error(entityType, property.Name,
                    $"'{description.Name}' has no relationship named '{relationship}' (used by field path '{fieldName}')."));
            }

            return;
        }

        var field = description.FindField(fieldName);
        if (field == null)
        {
            issues.Add(Error(entityType, property.Name,
                $"'{description.Name}' has no field '{fieldName}', or the API user can't see it (field-level security). Check HasSalesforceFieldName(...)."));
            return;
        }

        var providerType = property.GetTypeMapping().Converter?.ProviderClrType ?? property.ClrType;
        var clrType = Nullable.GetUnderlyingType(providerType) ?? providerType;
        if (!IsCompatible(field.Type, clrType) && SalesforceMultiSelect.IsFlagsEnum(clrType))
        {
            issues.Add(Error(entityType, property.Name,
                $"The field '{field.Name}' is of Salesforce type '{field.Type}', but '{clrType.Name}' is a [Flags] enum, which maps "
                + "to a multi-select picklist (values separated by ';'). Remove [Flags] to map a single-select picklist."));
        }
        else if (!IsCompatible(field.Type, clrType))
        {
            issues.Add(Error(entityType, property.Name,
                $"The field '{field.Name}' is of Salesforce type '{field.Type}', which can't be mapped to '{clrType.Name}'"
                + (SuggestedTypes(field.Type) is { } suggestion ? $"; use {suggestion}." : "; it isn't supported by the provider.")));
        }

        // Text ranges on picklists are evaluated inconsistently (see IsSalesforcePicklist): a string picklist should be marked
        // so that the provider refuses them. The scaffolder marks the ones it maps to strings.
        // The model's type: an enum (also one stored as text, HasConversion<string>()) has its ranges refused already.
        var isPicklist = field.Type == "picklist";
        if (isPicklist && (Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType) == typeof(string) && !property.IsSalesforcePicklist())
        {
            issues.Add(Warning(entityType, property.Name,
                $"The field '{field.Name}' is a picklist mapped to a string. Salesforce evaluates text ranges on picklists inconsistently "
                + "(nulls, negations), so a range comparison such as string.Compare(x, \"M\") < 0 can return the wrong records. Mark the "
                + "property with [SalesforcePicklist] or IsSalesforcePicklist(), which refuse them (equality and Contains work as usual), "
                + "or map it to an enum."));
        }
        // A multi-select picklist's text ranges aren't verified in an org: the marker is left alone there.
        else if (!isPicklist && field.Type != "multipicklist" && property.IsSalesforcePicklist())
        {
            issues.Add(Warning(entityType, property.Name,
                "The property is marked as a picklist ([SalesforcePicklist] or IsSalesforcePicklist()), but the field "
                + $"'{field.Name}' is of Salesforce type '{field.Type}', "
                + "not a picklist, so its range comparisons are refused needlessly. Remove the marker."));
        }

        // A string picklist's listed values order it on the client and in the in-memory org: they should be the org's.
        if (isPicklist && property.GetSalesforcePicklistValues() is { } listed && PicklistValuesDiffer(listed, field) is { } difference)
        {
            issues.Add(Warning(entityType, MemberPath(property),
                $"The picklist values listed for '{field.Name}' ([SalesforcePicklist(...)] or IsSalesforcePicklist(...)) aren't the org's "
                + $"active values in the field's order: {difference}. Salesforce sorts the picklist in the field's order, but orderings "
                + "computed on the client and the in-memory org (UseSalesforceInMemory) sort it as listed (values not listed after the "
                + "others): list the active values in the field's order (scaffolding with Merge=true writes them so, keeping values the org doesn't have after them)."));
        }

        // An enum (not converted to a number) is taken for a picklist, which Salesforce sorts in its values' order (as the
        // in-memory org sorts the enum); one mapped to a text field sorts as text, and is marked as such.
        if (clrType.IsEnum && !SalesforceMultiSelect.IsFlagsEnum(clrType) && IsTextField(field.Type) && !property.IsSalesforceTextEnum())
        {
            issues.Add(Warning(entityType, property.Name,
                $"The enum is mapped to '{field.Name}', a text field (Salesforce type '{field.Type}'), not a picklist: Salesforce sorts it as text, "
                + "but the in-memory org (UseSalesforceInMemory) sorts it in the enum's order, as Salesforce sorts a picklist. Mark the property "
                + "with IsSalesforcePicklist(false), which says it's a text field."));
        }
        else if (property.IsSalesforceTextEnum() && field.Type == "picklist")
        {
            issues.Add(Warning(entityType, property.Name,
                $"The enum is marked as mapped to a text field (IsSalesforcePicklist(false)), but '{field.Name}' is a picklist, which Salesforce "
                + "sorts in its values' order, as the in-memory org sorts the enum without the marker. Remove IsSalesforcePicklist(false)."));
        }

        if (!field.Groupable && property.IsSalesforceGroupable())
        {
            var path = MemberPath(property);
            ungroupable.Add((path, path == field.Name ? path : $"{path} ('{field.Name}')"));
        }
        else if (field.Groupable && !property.IsSalesforceGroupable())
        {
            issues.Add(Warning(entityType, MemberPath(property),
                $"The property is marked as not groupable (IsSalesforceGroupable(false) or [SalesforceGroupable(false)]), but Salesforce can "
                + $"group by '{field.Name}', so the GroupBy and Distinct of it are refused needlessly. Remove the marker."));
        }

        // Long text areas, some computed fields (Opportunity.HasOpenActivity): their conditions and orderings fail in
        // Salesforce, in a child subquery only once there are parent records.
        var notFilterable = !field.Filterable && property.IsSalesforceFilterable();
        var notSortable = !field.Sortable && property.IsSalesforceSortable();
        if (notFilterable || notSortable)
        {
            var (cant, flag, queries, error, markers) = (notFilterable, notSortable) switch
            {
                (true, true) => ("filter on or sort by", "filterable or sortable", "a Where or an OrderBy", "can not be filtered\" / \"can not be sorted",
                    "IsSalesforceFilterable(false) and IsSalesforceSortable(false) (or [SalesforceFilterable(false), SalesforceSortable(false)])"),
                (true, false) => ("filter on", "filterable", "a Where", "can not be filtered", "IsSalesforceFilterable(false) (or [SalesforceFilterable(false)])"),
                _ => ("sort by", "sortable", "an OrderBy", "can not be sorted", "IsSalesforceSortable(false) (or [SalesforceSortable(false)])")
            };
            issues.Add(Warning(entityType, MemberPath(property),
                $"Salesforce can't {cant} '{field.Name}' (not {flag} in the describe), so {queries} on it fails in Salesforce (\"{error} in a "
                + $"query call\"; in a child subquery only once there are parent records). Mark it with {markers}, so that the provider (and the "
                + "in-memory org) refuses such queries up front, saying what to write instead."));
        }

        if (field.Filterable && !property.IsSalesforceFilterable())
        {
            issues.Add(Warning(entityType, MemberPath(property),
                $"The property is marked as not filterable (IsSalesforceFilterable(false) or [SalesforceFilterable(false)]), but Salesforce can "
                + $"filter on '{field.Name}', so the conditions on it are refused needlessly. Remove the marker."));
        }

        if (field.Sortable && !property.IsSalesforceSortable())
        {
            issues.Add(Warning(entityType, MemberPath(property),
                $"The property is marked as not sortable (IsSalesforceSortable(false) or [SalesforceSortable(false)]), but Salesforce can "
                + $"sort by '{field.Name}', so the orderings by it are refused needlessly. Remove the marker."));
        }

        // Lookups' values are compared as Ids on the client, and text ignoring case (CompareTextOnClient): a string the model
        // takes for the other kind (IsSalesforceReference: unmarked, by its name) is compared differently from Salesforce.
        var isReferenceField = field.Type is "reference" or "id";

        // A string taken for a lookup only by its name (unmarked, not a key or a foreign key): comparisons that differ for
        // lookups and text (Equals with a StringComparison, StartsWith, EndsWith, Contains) are refused on that guess.
        if (clrType == typeof(string) && property.FindAnnotation(SalesforceAnnotationNames.Reference) == null && !property.IsPrimaryKey()
            && !property.IsForeignKey() && property.IsSalesforceReference() && (isReferenceField || IsTextField(field.Type) || field.Type == "picklist"))
        {
            issues.Add(Warning(entityType, property.Name, isReferenceField
                ? $"'{field.Name}' is a lookup, and the property is taken for one only by its name, so its Equals with a StringComparison and its "
                  + "StartsWith, EndsWith and Contains are refused on that guess. Mark it with IsSalesforceReference() or [SalesforceReference] "
                  + "(or map it as a foreign key)."
                : $"'{field.Name}' is a text field (Salesforce type '{field.Type}'), but the property is taken for a lookup by its name (it ends in "
                  + "'Id'), so its Equals with a StringComparison and its StartsWith, EndsWith and Contains are refused, and CompareTextOnClient() "
                  + "compares it as a record Id. Mark it with IsSalesforceReference(false) or [SalesforceReference(false)]."));
        }
        else if (comparesTextOnClient && clrType == typeof(string) && property.IsSalesforceReference() != isReferenceField
            && (isReferenceField || IsTextField(field.Type) || field.Type == "picklist"))
        {
            issues.Add(Warning(entityType, property.Name, isReferenceField
                ? $"'{field.Name}' is a lookup, whose values are record Ids, but the property is compared as text on the client "
                  + "(CompareTextOnClient), so a 15-character Id doesn't match its 18-character form there as it does in Salesforce. Mark it "
                  + "with IsSalesforceReference() or [SalesforceReference]."
                : $"'{field.Name}' is a text field (Salesforce type '{field.Type}'), but the property is compared as a record Id on the client "
                  + "(CompareTextOnClient), as its name ends in 'Id'. Mark it with IsSalesforceReference(false) or [SalesforceReference(false)]."));
        }

        // A blank multi-select picklist reads as a [Flags] enum's 0.
        if (field.Nillable && !property.IsPrimaryKey() && property.ClrType.IsValueType && Nullable.GetUnderlyingType(property.ClrType) == null
            && !SalesforceMultiSelect.IsFlagsEnum(property.ClrType))
        {
            issues.Add(Warning(entityType, property.Name,
                $"The field '{field.Name}' can be blank, but the property is non-nullable, so reading a record where it's blank fails. "
                + $"Make the property nullable ({property.ClrType.Name}?)."));
        }

        var isWritten = !property.IsPrimaryKey() && property.ValueGenerated == ValueGenerated.Never;
        if (isWritten && property.GetBeforeSaveBehavior() == PropertySaveBehavior.Save && !field.Createable)
        {
            issues.Add(Error(entityType, property.Name,
                $"The field '{field.Name}' can't be set when creating records (it's read-only, e.g. a formula or system field), "
                + "but inserts would send it. Configure the property with ValueGeneratedOnAddOrUpdate()."));
        }
        else if (isWritten && property.GetAfterSaveBehavior() == PropertySaveBehavior.Save && !field.Updateable)
        {
            issues.Add(Warning(entityType, property.Name,
                $"The field '{field.Name}' can't be changed after a record is created; saving a change to it fails."));
        }

        if (property.IsSalesforceExternalId() && !field.ExternalId && !field.IdLookup)
        {
            issues.Add(Error(entityType, property.Name,
                $"The property is marked as the external Id, but '{field.Name}' isn't an External ID field, so upserts by it fail."));
        }
    }

    private static void CheckParentRelationship(
        IEntityType entityType, IForeignKey foreignKey, SalesforceObjectDescription description, List<SalesforceModelIssue> issues)
    {
        var field = description.FindField(foreignKey.Properties[0].GetSalesforceFieldName());
        if (field == null)
        {
            return; // Reported as a missing field.
        }

        var expected = foreignKey.GetSalesforceParentRelationshipName();
        var member = foreignKey.DependentToPrincipal?.Name ?? foreignKey.Properties[0].Name;

        if (field.RelationshipName == null)
        {
            issues.Add(Error(entityType, member, $"The field '{field.Name}' isn't a lookup or master-detail field."));
        }
        else if (!string.Equals(field.RelationshipName, expected, StringComparison.OrdinalIgnoreCase))
        {
            issues.Add(Error(entityType, member,
                $"The relationship of field '{field.Name}' is named '{field.RelationshipName}', not '{expected}'. "
                + $"Configure it with HasSalesforceRelationshipName(\"{field.RelationshipName}\")."));
        }

        var principalObject = foreignKey.PrincipalEntityType.GetSalesforceObjectName();
        if (field.ReferenceTo is { Count: > 0 } referenceTo
            && !referenceTo.Contains(principalObject, StringComparer.OrdinalIgnoreCase))
        {
            issues.Add(Warning(entityType, member,
                $"The field '{field.Name}' references {string.Join(", ", referenceTo)}, not '{principalObject}'."));
        }
    }

    private static void CheckChildRelationship(
        IEntityType entityType, INavigation navigation, SalesforceObjectDescription description, List<SalesforceModelIssue> issues)
    {
        var expected = navigation.GetSalesforceChildRelationshipName();
        var children = description.ChildRelationships ?? [];
        if (children.Any(c => string.Equals(c.RelationshipName, expected, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var childObject = navigation.TargetEntityType.GetSalesforceObjectName();
        var childField = navigation.ForeignKey.Properties[0].GetSalesforceFieldName();
        var actual = children.FirstOrDefault(c =>
            string.Equals(c.ChildSObject, childObject, StringComparison.OrdinalIgnoreCase)
            && string.Equals(c.Field, childField, StringComparison.OrdinalIgnoreCase));

        issues.Add(Error(entityType, navigation.Name,
            actual?.RelationshipName is { } name
                ? $"The child relationship is named '{name}', not '{expected}'. Configure it with HasSalesforceRelationshipName(\"{name}\")."
                : $"'{description.Name}' has no child relationship named '{expected}'."));
    }

    // Text fields, which Salesforce compares and sorts as text (not picklists, lookups or Ids).
    private static bool IsTextField(string type)
        => type is "string" or "textarea" or "email" or "phone" or "url" or "combobox" or "encryptedstring";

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

    private static bool IsCompatible(string salesforceType, Type clrType)
        => salesforceType.ToLowerInvariant() switch
        {
            "multipicklist" => clrType == typeof(string) || SalesforceMultiSelect.IsMultiSelect(clrType),
            _ when SalesforceMultiSelect.IsMultiSelect(clrType) => false,
            "string" or "textarea" or "picklist" or "combobox" or "email" or "phone" or "url" or "id"
                or "reference" or "encryptedstring"
                => clrType == typeof(string) || clrType == typeof(char) || clrType.IsEnum || clrType == typeof(Guid),
            "boolean" => clrType == typeof(bool),
            "int" or "long" or "double" or "currency" or "percent" => IsNumber(clrType),
            "date" => clrType == typeof(DateOnly) || clrType == typeof(DateTime) || clrType == typeof(DateTimeOffset),
            "datetime" => clrType == typeof(DateTime) || clrType == typeof(DateTimeOffset),
            "time" => clrType == typeof(TimeOnly) || clrType == typeof(TimeSpan),
            "base64" => clrType == typeof(byte[]),
            _ => false
        };

    private static string? SuggestedTypes(string salesforceType)
        => salesforceType.ToLowerInvariant() switch
        {
            "multipicklist" => "string[] (or another collection of strings, or a [Flags] enum)",
            "string" or "textarea" or "picklist" or "combobox" or "email" or "phone" or "url" or "id"
                or "reference" or "encryptedstring" => "string (or an enum for picklists)",
            "boolean" => "bool",
            "int" => "int or long",
            "long" => "long",
            "double" or "currency" or "percent" => "decimal or double",
            "date" => "DateOnly",
            "datetime" => "DateTime or DateTimeOffset",
            "time" => "TimeOnly or TimeSpan",
            "base64" => "byte[]",
            _ => null
        };

    private static bool IsNumber(Type type)
        => type == typeof(int) || type == typeof(long) || type == typeof(short) || type == typeof(byte)
           || type == typeof(decimal) || type == typeof(double) || type == typeof(float)
           || type == typeof(uint) || type == typeof(ulong) || type == typeof(ushort) || type == typeof(sbyte);

    private static SalesforceModelIssue Error(IEntityType entityType, string? member, string message)
        => new(SalesforceModelIssueSeverity.Error, entityType.DisplayName(), member, message);

    private static SalesforceModelIssue Warning(IEntityType entityType, string? member, string message)
        => new(SalesforceModelIssueSeverity.Warning, entityType.DisplayName(), member, message);
}
