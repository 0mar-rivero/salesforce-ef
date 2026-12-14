using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Salesforce.EntityFrameworkCore.Storage.Internal;
using Salesforce.Rest;
using Salesforce.Tooling;

namespace Salesforce.EntityFrameworkCore;

/// <summary>Options of <see cref="SalesforceDatabaseFacadeExtensions.EnsureSalesforceSchemaAsync"/>.</summary>
public sealed record SalesforceSchemaOptions
{
    /// <summary>
    /// The permission set granting the API user access to what's created (objects and fields are invisible to users
    /// until granted): created if needed, and assigned to the API user.
    /// </summary>
    public string PermissionSetName { get; init; } = "EFCore_Schema";

    /// <summary>Validates the deployment without saving anything: <see cref="SalesforceSchemaResult"/> says what would be created.</summary>
    public bool CheckOnly { get; init; }

    /// <summary>How long to wait for the deployment.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(10);
}

/// <summary>The outcome of <see cref="SalesforceDatabaseFacadeExtensions.EnsureSalesforceSchemaAsync"/>.</summary>
public sealed class SalesforceSchemaResult(
    IReadOnlyList<string> createdObjects, IReadOnlyList<string> createdFields, IReadOnlyList<SalesforceModelIssue> skipped, bool checkOnly)
{
    /// <summary>The custom objects created (or, with <see cref="SalesforceSchemaOptions.CheckOnly"/>, that would be).</summary>
    public IReadOnlyList<string> CreatedObjects { get; } = createdObjects;

    /// <summary>The custom fields created, as <c>Object.Field__c</c> (or that would be).</summary>
    public IReadOnlyList<string> CreatedFields { get; } = createdFields;

    /// <summary>What the model needs but can't be created from it (e.g. a missing standard field, a formula): set it up in the org.</summary>
    public IReadOnlyList<SalesforceModelIssue> Skipped { get; } = skipped;

    public bool CheckOnly { get; } = checkOnly;

    public override string ToString()
        => string.Join(Environment.NewLine,
            CreatedObjects.Select(o => $"{(CheckOnly ? "Would create" : "Created")} object {o}")
                .Concat(CreatedFields.Select(f => $"{(CheckOnly ? "Would create" : "Created")} field {f}"))
                .Concat(Skipped.Select(s => $"Skipped: {s}")));
}

public static partial class SalesforceDatabaseFacadeExtensions
{
    private static readonly XNamespace Metadata = "http://soap.sforce.com/2006/04/metadata";

    /// <summary>Fields every custom object has: they come with it.</summary>
    private static readonly HashSet<string> CustomObjectStandardFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "Id", "Name", "OwnerId", "CreatedDate", "CreatedById", "LastModifiedDate", "LastModifiedById", "SystemModstamp",
        "IsDeleted", "LastActivityDate", "LastViewedDate", "LastReferencedDate"
    };

    /// <summary>
    /// Creates what the model maps and a sandbox or developer org lacks: custom objects (<c>__c</c>) with their fields,
    /// and custom fields on existing objects, typed from the properties (text, number, checkbox, dates, picklists from
    /// enums, lookups from relationships, geolocations), in one Metadata API deployment; and grants the API user access to
    /// them through a permission set. For development and test orgs: a production org is refused.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Additive only: nothing is changed or deleted, and what exists isn't compared (see
    /// <see cref="ValidateSalesforceModelAsync"/>). What can't be created from the model is in
    /// <see cref="SalesforceSchemaResult.Skipped"/>: standard objects and fields that don't exist, formulas and roll-ups
    /// (store-generated properties), binary content, multi-select picklists of strings (no values to define), polymorphic
    /// lookups and record types.
    /// </para>
    /// <para>
    /// <paramref name="tooling"/> must reach the context's org (it's checked). The API user needs Customize Application
    /// and Modify All Data. A deployment that fails throws, listing the components and problems; nothing is created then.
    /// </para>
    /// </remarks>
    public static async Task<SalesforceSchemaResult> EnsureSalesforceSchemaAsync(
        this DatabaseFacade database,
        ISalesforceToolingClient tooling,
        SalesforceSchemaOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(tooling);
        options ??= new SalesforceSchemaOptions();
        ArgumentException.ThrowIfNullOrWhiteSpace(options.PermissionSetName, nameof(options));

        var client = database.GetService<ISalesforceClient>();
        var model = database.GetService<ICurrentDbContext>().Context.Model;
        await CheckDevelopmentOrgAsync(client, tooling, cancellationToken).ConfigureAwait(false);

        var plan = new SchemaPlan();
        foreach (var group in model.GetEntityTypes().GroupBy(e => e.GetSalesforceObjectName(), StringComparer.OrdinalIgnoreCase))
        {
            SalesforceObjectDescription? description;
            try
            {
                description = await client.DescribeAsync(group.Key, cancellationToken).ConfigureAwait(false);
            }
            catch (SalesforceApiException e) when (e.StatusCode == HttpStatusCode.NotFound || e.ErrorCode == "NOT_FOUND")
            {
                description = null;
            }

            plan.Add(group.Key, group.ToList(), description);
        }

        if (plan.IsEmpty)
        {
            return new SalesforceSchemaResult([], [], plan.Skipped, options.CheckOnly);
        }

        var files = plan.ToFiles(options.PermissionSetName, ApiVersion(database));
        var deployment = await tooling.DeployMetadataAsync(files,
            new SalesforceDeployOptions { CheckOnly = options.CheckOnly, Timeout = options.Timeout }, cancellationToken).ConfigureAwait(false);
        if (!deployment.Success)
        {
            throw new InvalidOperationException(
                $"Salesforce refused the schema deployment {deployment.Id} ({deployment.Status}); nothing was created:" + Environment.NewLine
                + string.Join(Environment.NewLine, deployment.Failures.Select(f => $"  {f.ComponentType} {f.FullName}: {f.Problem}")));
        }

        if (!options.CheckOnly)
        {
            await tooling.AssignPermissionSetAsync(options.PermissionSetName, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        return new SalesforceSchemaResult(plan.NewObjects, plan.NewFields, plan.Skipped, options.CheckOnly);
    }

    /// <summary>Only a sandbox or a developer (or scratch) org, and the same org as the context's.</summary>
    private static async Task CheckDevelopmentOrgAsync(ISalesforceClient client, ISalesforceToolingClient tooling, CancellationToken cancellationToken)
    {
        const string soql = "SELECT Id, IsSandbox, OrganizationType FROM Organization";
        var contextOrg = (await client.ExecuteSoqlAsync(soql, cancellationToken).ConfigureAwait(false)).Records.FirstOrDefault();
        var toolingOrg = await tooling.SendDataAsync(HttpMethod.Get, "query?q=" + Uri.EscapeDataString(soql), cancellationToken: cancellationToken)
            .ConfigureAwait(false) is { } body && body.TryGetProperty("records", out var records) && records.GetArrayLength() > 0
            ? records[0]
            : default;

        if (contextOrg.ValueKind != JsonValueKind.Object || toolingOrg.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("The org's type couldn't be read (Organization), so its schema isn't changed.");
        }

        if (!string.Equals(Text(contextOrg, "Id")?[..15], Text(toolingOrg, "Id")?[..15], StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The tooling client reaches another org than the context: pass the tooling client of the context's connection.");
        }

        var isSandbox = contextOrg.TryGetProperty("IsSandbox", out var sandbox) && sandbox.ValueKind == JsonValueKind.True;
        var type = Text(contextOrg, "OrganizationType");
        if (!isSandbox && !string.Equals(type, "Developer Edition", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"EnsureSalesforceSchemaAsync only changes sandboxes and developer orgs, and this is a production org ({type}). "
                + "Deploy schema changes to production through your release process (a change set or a Metadata API deployment).");
        }

        static string? Text(JsonElement record, string name)
            => record.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static string ApiVersion(DatabaseFacade database)
    {
        var options = database.GetService<IDbContextOptions>();
        var extension = options.FindExtension<Infrastructure.Internal.SalesforceOptionsExtension>();
        var application = options.FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider;
        return extension?.Config?.ApiVersion
               ?? (application?.GetService(typeof(Microsoft.Extensions.Options.IOptions<Configuration.SalesforceConfig>))
                   as Microsoft.Extensions.Options.IOptions<Configuration.SalesforceConfig>)?.Value.ApiVersion
               ?? "60.0";
    }

    /// <summary>What's missing, and the metadata creating it.</summary>
    private sealed partial class SchemaPlan
    {
        private readonly Dictionary<string, XElement> _objects = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<XElement>> _fields = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _existingObjects = new(StringComparer.OrdinalIgnoreCase);

        public List<string> NewObjects { get; } = [];
        public List<string> NewFields { get; } = [];
        public List<SalesforceModelIssue> Skipped { get; } = [];

        public bool IsEmpty => NewObjects.Count == 0 && NewFields.Count == 0;

        public void Add(string objectName, List<IEntityType> entityTypes, SalesforceObjectDescription? description)
        {
            var root = entityTypes.FirstOrDefault(e => e.BaseType == null) ?? entityTypes[0];
            if (description == null)
            {
                if (!objectName.EndsWith("__c", StringComparison.OrdinalIgnoreCase))
                {
                    Skipped.Add(Skip(root, null, $"The standard object '{objectName}' doesn't exist in this org (or the API user can't see it): it can't be created."));
                    return;
                }

                var label = Humanize(root.ClrType.Name);
                _objects[objectName] = new XElement(Metadata + "CustomObject",
                    new XElement(Metadata + "deploymentStatus", "Deployed"),
                    new XElement(Metadata + "label", label),
                    new XElement(Metadata + "pluralLabel", Plural(label)),
                    new XElement(Metadata + "nameField", new XElement(Metadata + "label", $"{label} Name"), new XElement(Metadata + "type", "Text")),
                    new XElement(Metadata + "sharingModel", "ReadWrite"));
                NewObjects.Add(objectName);
            }
            else
            {
                _existingObjects.Add(objectName);
            }

            foreach (var entityType in entityTypes)
            {
                if (entityType.GetSalesforceRecordType() is { } recordType && description?.RecordTypeInfos?.Any(r => string.Equals(r.DeveloperName, recordType, StringComparison.OrdinalIgnoreCase)) != true)
                {
                    Skipped.Add(Skip(entityType, null, $"The record type '{recordType}' isn't created: add it in Setup (Object Manager, Record Types)."));
                }

                foreach (var property in entityType.GetFlattenedDeclaredProperties())
                {
                    AddField(objectName, entityType, property, description);
                }
            }
        }

        private void AddField(string objectName, IEntityType entityType, IProperty property, SalesforceObjectDescription? description)
        {
            var fieldName = property.GetSalesforceFieldName();
            if (property.IsPrimaryKey() || fieldName.Contains('.') || string.Equals(fieldName, "RecordTypeId", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            // A geolocation's members (Location__Latitude__s, Location__Longitude__s): its compound field.
            if (GeolocationMember().Match(fieldName) is { Success: true } geolocation)
            {
                fieldName = geolocation.Groups[1].Value + "__c";
                if (description?.FindField(fieldName) != null || HasField(objectName, fieldName))
                {
                    return;
                }

                AddCustomField(objectName, fieldName, Humanize(geolocation.Groups[1].Value),
                    [new("type", "Location"), new("displayLocationInDecimal", "true"), new("scale", "6")]);
                return;
            }

            if (description?.FindField(fieldName) != null || HasField(objectName, fieldName))
            {
                return;
            }

            if (!fieldName.EndsWith("__c", StringComparison.OrdinalIgnoreCase))
            {
                if (!(description == null && CustomObjectStandardFields.Contains(fieldName)))
                {
                    Skipped.Add(Skip(entityType, property.Name, $"'{objectName}' has no field '{fieldName}', a standard field, which can't be created."));
                }

                return;
            }

            if (property.ValueGenerated != ValueGenerated.Never)
            {
                Skipped.Add(Skip(entityType, property.Name,
                    $"'{fieldName}' is store-generated (a formula or roll-up summary?): its definition isn't in the model, so create it in Setup."));
                return;
            }

            if (FieldDefinition(objectName, entityType, property) is { } definition)
            {
                AddCustomField(objectName, fieldName, Humanize(StripSuffix(fieldName)), definition);
            }
        }

        private List<(string Name, object Value)>? FieldDefinition(string objectName, IEntityType entityType, IProperty property)
        {
            if (property.GetContainingForeignKeys().FirstOrDefault() is { } foreignKey)
            {
                var principal = foreignKey.PrincipalEntityType.GetSalesforceObjectName();
                if (entityType.Model.GetEntityTypes().Count(e => e.GetSalesforceObjectName() == entityType.GetSalesforceObjectName()
                                                                 && e.GetForeignKeys().Any(fk => fk.Properties[0].GetSalesforceFieldName() == property.GetSalesforceFieldName()
                                                                                                 && fk.PrincipalEntityType.GetSalesforceObjectName() != principal)) > 0)
                {
                    Skipped.Add(Skip(entityType, property.Name, "A polymorphic lookup (to several objects) can't be created as a custom field."));
                    return null;
                }

                var children = foreignKey.PrincipalToDependent?.GetSalesforceChildRelationshipName() is { } childName
                    ? StripSuffix(childName)
                    : Plural(StripSuffix(objectName).Replace("_", ""));
                return
                [
                    ("type", "Lookup"), ("referenceTo", principal), ("relationshipName", children),
                    ("relationshipLabel", Humanize(children)), ("deleteConstraint", "SetNull")
                ];
            }

            var providerType = property.GetTypeMapping().Converter?.ProviderClrType ?? property.ClrType;
            var type = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
            var external = property.IsSalesforceExternalId()
                ? new List<(string, object)> { ("externalId", "true"), ("unique", "true") }
                : [];

            if (type.IsEnum)
            {
                var multiSelect = SalesforceMultiSelect.IsFlagsEnum(type);
                var values = new XElement(Metadata + "valueSetDefinition", new XElement(Metadata + "sorted", "false"),
                    SalesforcePicklist.Values(type).Select(v => new XElement(Metadata + "value",
                        new XElement(Metadata + "fullName", v), new XElement(Metadata + "default", "false"), new XElement(Metadata + "label", v))));
                var valueSet = new XElement(Metadata + "valueSet", new XElement(Metadata + "restricted", "true"), values);
                return multiSelect
                    ? [("type", "MultiselectPicklist"), ("visibleLines", "4"), ("valueSet", valueSet)]
                    : [("type", "Picklist"), ("valueSet", valueSet)];
            }

            if (SalesforceMultiSelect.IsMultiSelect(property.ClrType))
            {
                Skipped.Add(Skip(entityType, property.Name,
                    "A multi-select picklist of strings has no values in the model: map a [Flags] enum, or create the field in Setup."));
                return null;
            }

            var numeric = Nullable.GetUnderlyingType(providerType) ?? providerType;
            List<(string, object)>? definition = numeric switch
            {
                _ when numeric == typeof(string) || numeric == typeof(char) || numeric == typeof(Guid) => property.GetMaxLength() is > 255 and var length
                    ? [("type", "LongTextArea"), ("length", Math.Min(length, 131072).ToString(CultureInfo.InvariantCulture)), ("visibleLines", "3")]
                    : [("type", "Text"), ("length", (property.GetMaxLength() ?? 255).ToString(CultureInfo.InvariantCulture)), .. external],
                _ when numeric == typeof(bool) => [("type", "Checkbox"), ("defaultValue", "false")],
                _ when numeric == typeof(int) || numeric == typeof(long) || numeric == typeof(short) || numeric == typeof(byte)
                    => [("type", "Number"), ("precision", "18"), ("scale", "0"), .. external],
                _ when numeric == typeof(decimal) || numeric == typeof(double) || numeric == typeof(float)
                    => [("type", "Number"), ("precision", Math.Min(property.GetPrecision() ?? 18, 18).ToString(CultureInfo.InvariantCulture)),
                        ("scale", (property.GetScale() ?? 2).ToString(CultureInfo.InvariantCulture))],
                _ when numeric == typeof(DateTime) || numeric == typeof(DateTimeOffset) => [("type", "DateTime")],
                _ when numeric == typeof(DateOnly) => [("type", "Date")],
                _ when numeric == typeof(TimeOnly) || numeric == typeof(TimeSpan) => [("type", "Time")],
                _ => null
            };

            if (definition == null)
            {
                Skipped.Add(Skip(entityType, property.Name,
                    $"A '{numeric.Name}' property has no custom field type to create (binary content is only on standard objects such as ContentVersion)."));
            }

            return definition;
        }

        private bool HasField(string objectName, string fieldName)
            => _fields.TryGetValue(objectName, out var fields)
               && fields.Any(f => string.Equals((string?)f.Element(Metadata + "fullName"), fieldName, StringComparison.OrdinalIgnoreCase));

        private void AddCustomField(string objectName, string fieldName, string label, List<(string Name, object Value)> definition)
        {
            var field = new XElement(Metadata + "fields",
                new XElement(Metadata + "fullName", fieldName),
                new XElement(Metadata + "label", label),
                definition.Select(d => d.Value is XElement element ? element : new XElement(Metadata + d.Name, d.Value)));
            if (!definition.Any(d => d.Name is "type" && d.Value is "Checkbox" or "Location"))
            {
                field.Add(new XElement(Metadata + "required", "false"));
            }

            if (!_fields.TryGetValue(objectName, out var fields))
            {
                _fields[objectName] = fields = [];
            }

            fields.Add(field);
            NewFields.Add($"{objectName}.{fieldName}");
        }

        /// <summary>The deployment: <c>package.xml</c>, an <c>.object</c> file per object, and the permission set.</summary>
        public Dictionary<string, string> ToFiles(string permissionSetName, string apiVersion)
        {
            var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var objectName in NewObjects.Concat(_fields.Keys).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var element = _objects.TryGetValue(objectName, out var newObject) ? newObject : new XElement(Metadata + "CustomObject");
                element.Add(_fields.GetValueOrDefault(objectName) ?? []);
                files[$"objects/{objectName}.object"] = Xml(element);
            }

            var permissionSet = new XElement(Metadata + "PermissionSet",
                new XElement(Metadata + "label", permissionSetName.Replace('_', ' ')),
                NewFields.Select(f => new XElement(Metadata + "fieldPermissions",
                    new XElement(Metadata + "editable", "true"), new XElement(Metadata + "field", f), new XElement(Metadata + "readable", "true"))),
                NewObjects.Select(o => new XElement(Metadata + "objectPermissions",
                    new XElement(Metadata + "allowCreate", "true"), new XElement(Metadata + "allowDelete", "true"),
                    new XElement(Metadata + "allowEdit", "true"), new XElement(Metadata + "allowRead", "true"),
                    new XElement(Metadata + "modifyAllRecords", "false"), new XElement(Metadata + "object", o),
                    new XElement(Metadata + "viewAllRecords", "false"))));
            files[$"permissionsets/{permissionSetName}.permissionset"] = Xml(permissionSet);

            var package = new XElement(Metadata + "Package",
                NewObjects.Count > 0 ? Types("CustomObject", NewObjects) : null,
                Types("CustomField", NewFields.Where(f => _existingObjects.Contains(f[..f.IndexOf('.')])).ToList()),
                Types("PermissionSet", [permissionSetName]),
                new XElement(Metadata + "version", apiVersion));
            files["package.xml"] = Xml(package);
            return files;

            static XElement? Types(string name, List<string> members)
                => members.Count == 0 ? null : new XElement(Metadata + "types", members.Select(m => new XElement(Metadata + "members", m)), new XElement(Metadata + "name", name));
        }

        private static string Xml(XElement element)
            => new XDeclaration("1.0", "UTF-8", null) + Environment.NewLine + Ordered(element);

        /// <summary>As Salesforce writes metadata: <c>fullName</c> first, then the elements alphabetically (lists keep their order).</summary>
        private static XElement Ordered(XElement element)
            => new(element.Name, element.Attributes(),
                element.HasElements
                    ? element.Elements().Select(Ordered)
                        .OrderBy(e => e.Name.LocalName == "fullName" ? 0 : 1)
                        .ThenBy(e => e.Name.LocalName, StringComparer.Ordinal)
                    : element.Value);

        private static SalesforceModelIssue Skip(IEntityType entityType, string? member, string message)
            => new(SalesforceModelIssueSeverity.Warning, entityType.DisplayName(), member, message);

        private static string StripSuffix(string name)
            => name.EndsWith("__c", StringComparison.OrdinalIgnoreCase) || name.EndsWith("__r", StringComparison.OrdinalIgnoreCase) ? name[..^3] : name;

        private static string Humanize(string name)
            => SplitWords().Replace(name.Replace('_', ' '), " $1").Trim();

        private static string Plural(string label)
            => label.EndsWith('s') ? label + "es" : label.EndsWith('y') && !label.EndsWith("ay") && !label.EndsWith("ey") ? label[..^1] + "ies" : label + "s";

        [GeneratedRegex(@"(?<=[a-z0-9])([A-Z])")]
        private static partial Regex SplitWords();

        [GeneratedRegex(@"^(.+)__(?:Latitude|Longitude)__s$", RegexOptions.IgnoreCase)]
        private static partial Regex GeolocationMember();
    }
}
