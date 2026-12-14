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

        // Objects (not keyless results or owned types), as the API user sees them, and as they exist regardless of access:
        // what exists is never deployed again (a deployment would overwrite it).
        var groups = model.GetEntityTypes()
            .Where(e => e.FindPrimaryKey() != null && !e.IsOwned())
            .GroupBy(e => e.GetSalesforceObjectName(), StringComparer.OrdinalIgnoreCase)
            .ToList();
        var descriptions = new Dictionary<string, SalesforceObjectDescription?>(StringComparer.OrdinalIgnoreCase);
        var existingFields = new Dictionary<string, HashSet<string>?>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            try
            {
                descriptions[group.Key] = await client.DescribeAsync(group.Key, cancellationToken).ConfigureAwait(false);
            }
            catch (SalesforceApiException e) when (e.StatusCode == HttpStatusCode.NotFound || e.ErrorCode == "NOT_FOUND")
            {
                descriptions[group.Key] = null;
            }

            existingFields[group.Key] = await ExistingFieldsAsync(tooling, group.Key, cancellationToken).ConfigureAwait(false);
        }

        var plan = new SchemaPlan(descriptions, existingFields);
        foreach (var group in groups)
        {
            plan.Add(group.Key, group.ToList());
        }

        if (plan.IsEmpty)
        {
            return new SalesforceSchemaResult([], [], plan.Skipped, options.CheckOnly);
        }

        var files = plan.ToFiles(ApiVersion(database));
        var deployment = await tooling.DeployMetadataAsync(files,
            new SalesforceDeployOptions { CheckOnly = options.CheckOnly, Timeout = options.Timeout }, cancellationToken).ConfigureAwait(false);
        if (!deployment.Success)
        {
            throw new InvalidOperationException(
                $"Salesforce refused the schema deployment {deployment.Id} ({deployment.Status}); nothing was created:" + Environment.NewLine
                + string.Join(Environment.NewLine, deployment.Failures.Select(f => $"  {f.ComponentType} {f.FullName}: {f.Problem}")));
        }

        // Access to what was created, added to the permission set (its other permissions stay), then assigned.
        if (!options.CheckOnly)
        {
            foreach (var objectName in plan.NewObjects)
            {
                await tooling.GrantObjectAccessAsync(options.PermissionSetName, objectName, cancellationToken).ConfigureAwait(false);
            }

            foreach (var field in plan.NewFields)
            {
                var dot = field.IndexOf('.');
                await tooling.GrantFieldAccessAsync(options.PermissionSetName, field[..dot], field[(dot + 1)..], cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            }

            await tooling.AssignPermissionSetAsync(options.PermissionSetName, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        return new SalesforceSchemaResult(plan.NewObjects, plan.NewFields, plan.Skipped, options.CheckOnly);
    }

    /// <summary>
    /// The object's fields as they exist in the org, visible to the API user or not (the Tooling API's
    /// <c>FieldDefinition</c>), or null when the object doesn't exist.
    /// </summary>
    private static async Task<HashSet<string>?> ExistingFieldsAsync(ISalesforceToolingClient tooling, string objectName, CancellationToken cancellationToken)
    {
        var literal = objectName.Replace("\\", "\\\\").Replace("'", "\\'");
        var objects = await tooling.QueryAsync($"SELECT QualifiedApiName FROM EntityDefinition WHERE QualifiedApiName = '{literal}'", cancellationToken)
            .ConfigureAwait(false);
        if (objects.Count == 0)
        {
            return null;
        }

        var fields = await tooling.QueryAsync($"SELECT QualifiedApiName FROM FieldDefinition WHERE EntityDefinition.QualifiedApiName = '{literal}'", cancellationToken)
            .ConfigureAwait(false);
        return fields.Select(f => f.TryGetProperty("QualifiedApiName", out var name) ? name.GetString() : null).OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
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

        if (Text(contextOrg, "Id") is not { Length: >= 15 } contextId || Text(toolingOrg, "Id") is not { Length: >= 15 } toolingId)
        {
            throw new InvalidOperationException("The org's Id couldn't be read (Organization), so its schema isn't changed.");
        }

        if (!string.Equals(contextId[..15], toolingId[..15], StringComparison.Ordinal))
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
               ?? new Configuration.SalesforceConfig { DomainUrl = "", Authentication = null }.ApiVersion;
    }

    /// <summary>What's missing, and the metadata creating it.</summary>
    private sealed partial class SchemaPlan(
        Dictionary<string, SalesforceObjectDescription?> descriptions, Dictionary<string, HashSet<string>?> existingFields)
    {
        /// <summary>Per parent object, the child relationship names taken (existing and planned).</summary>
        private readonly Dictionary<string, HashSet<string>> _childNames = new(StringComparer.OrdinalIgnoreCase);

        private readonly Dictionary<string, XElement> _objects = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<XElement>> _fields = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _existingObjects = new(StringComparer.OrdinalIgnoreCase);

        public List<string> NewObjects { get; } = [];
        public List<string> NewFields { get; } = [];
        public List<SalesforceModelIssue> Skipped { get; } = [];

        public bool IsEmpty => NewObjects.Count == 0 && NewFields.Count == 0;

        public void Add(string objectName, List<IEntityType> entityTypes)
        {
            var description = descriptions.GetValueOrDefault(objectName);
            var root = entityTypes.FirstOrDefault(e => e.BaseType == null) ?? entityTypes[0];
            if (description == null && existingFields.GetValueOrDefault(objectName) != null)
            {
                Skipped.Add(Skip(root, null,
                    $"The object '{objectName}' exists, but the API user can't access it: grant it access (object permissions) in a permission set. Nothing is deployed for it."));
                return;
            }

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
                    new XElement(Metadata + "label", Truncate(label, 40)),
                    new XElement(Metadata + "pluralLabel", Truncate(Plural(label), 40)),
                    new XElement(Metadata + "nameField", new XElement(Metadata + "label", Truncate($"{label} Name", 80)), new XElement(Metadata + "type", "Text")),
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
                if (description?.FindField(fieldName) != null || HasField(objectName, fieldName)
                    || existingFields.GetValueOrDefault(objectName)?.Contains(fieldName) == true)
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

            if (existingFields.GetValueOrDefault(objectName)?.Contains(fieldName) == true)
            {
                Skipped.Add(Skip(entityType, property.Name,
                    $"'{objectName}.{fieldName}' exists, but the API user can't see it: grant it access (field-level security) in a permission set. It isn't deployed again."));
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
                                                                                                 && !string.Equals(fk.PrincipalEntityType.GetSalesforceObjectName(), principal, StringComparison.OrdinalIgnoreCase))) > 0)
                {
                    Skipped.Add(Skip(entityType, property.Name, "A polymorphic lookup (to several objects) can't be created as a custom field."));
                    return null;
                }

                var children = ChildRelationshipName(principal, objectName, property.GetSalesforceFieldName(),
                    foreignKey.PrincipalToDependent?.GetSalesforceChildRelationshipName());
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

            // An enum stored as text is a picklist; one converted to a number is a number.
            var storedType = Nullable.GetUnderlyingType(providerType) ?? providerType;
            if (type.IsEnum && (storedType == typeof(string) || storedType.IsEnum))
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
                _ when numeric == typeof(string) || numeric == typeof(char) || numeric == typeof(Guid) => property.GetMaxLength() is > 255 and var length && external.Count == 0
                    ? [("type", "LongTextArea"), ("length", Math.Min(length, 131072).ToString(CultureInfo.InvariantCulture)), ("visibleLines", "3")]
                    : [("type", "Text"), ("length", Math.Min(property.GetMaxLength() ?? 255, 255).ToString(CultureInfo.InvariantCulture)), .. external],
                _ when numeric == typeof(bool) => [("type", "Checkbox"), ("defaultValue", "false")],
                _ when numeric == typeof(int) || numeric == typeof(long) || numeric == typeof(short) || numeric == typeof(byte)
                    => [("type", "Number"), ("precision", "18"), ("scale", "0"), .. external],
                _ when numeric == typeof(decimal) || numeric == typeof(double) || numeric == typeof(float) => Number(property, external),
                _ when numeric == typeof(DateTime) || numeric == typeof(DateTimeOffset) => [("type", "DateTime")],
                _ when numeric == typeof(DateOnly) => [("type", "Date")],
                _ when numeric == typeof(TimeOnly) || numeric == typeof(TimeSpan) => [("type", "Time")],
                _ => null
            };

            if (external.Count > 0 && property.GetMaxLength() is > 255 && definition is [("type", "Text"), ..])
            {
                Skipped.Add(Skip(entityType, property.Name, "An External ID text field holds at most 255 characters: it's created with 255."));
            }

            if (definition == null)
            {
                Skipped.Add(Skip(entityType, property.Name,
                    $"A '{numeric.Name}' property has no custom field type to create (binary content is only on standard objects such as ContentVersion)."));
            }

            return definition;
        }

        /// <summary>A number's precision (1 to 18 digits) and scale (decimal places, fewer than the precision), from the model.</summary>
        private static List<(string, object)> Number(IProperty property, List<(string, object)> external)
        {
            var precision = Math.Clamp(property.GetPrecision() ?? 18, 1, 18);
            var scale = Math.Clamp(property.GetScale() ?? Math.Min(2, precision - 1), 0, Math.Max(precision - 1, 0));
            return
            [
                ("type", "Number"), ("precision", precision.ToString(CultureInfo.InvariantCulture)),
                ("scale", scale.ToString(CultureInfo.InvariantCulture)), .. external
            ];
        }

        /// <summary>
        /// The child relationship name of a new lookup (unique on its parent): the navigation's, or the child object's
        /// plural, or with the field's name when that one is taken.
        /// </summary>
        private string ChildRelationshipName(string principal, string objectName, string fieldName, string? navigationName)
        {
            if (!_childNames.TryGetValue(principal, out var taken))
            {
                taken = (descriptions.GetValueOrDefault(principal)?.ChildRelationships ?? [])
                    .Select(c => c.RelationshipName).OfType<string>().Select(StripSuffix).ToHashSet(StringComparer.OrdinalIgnoreCase);
                _childNames[principal] = taken;
            }

            var objectBase = StripSuffix(objectName).Replace("_", "");
            var name = navigationName != null ? StripSuffix(navigationName) : Plural(objectBase);
            if (navigationName == null && taken.Contains(name))
            {
                name = StripSuffix(fieldName).Replace("_", "") + Plural(objectBase);
            }

            for (var i = 2; navigationName == null && taken.Contains(name); i++)
            {
                name = $"{StripSuffix(fieldName).Replace("_", "")}{Plural(objectBase)}{i}";
            }

            taken.Add(name);
            return name;
        }

        private static string Truncate(string text, int length) => text.Length <= length ? text : text[..length].TrimEnd();

        private bool HasField(string objectName, string fieldName)
            => _fields.TryGetValue(objectName, out var fields)
               && fields.Any(f => string.Equals((string?)f.Element(Metadata + "fullName"), fieldName, StringComparison.OrdinalIgnoreCase));

        private void AddCustomField(string objectName, string fieldName, string label, List<(string Name, object Value)> definition)
        {
            var field = new XElement(Metadata + "fields",
                new XElement(Metadata + "fullName", fieldName),
                new XElement(Metadata + "label", Truncate(label, 40)),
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

        /// <summary>The deployment: <c>package.xml</c> and an <c>.object</c> file per object (new objects, and new fields of others).</summary>
        public Dictionary<string, string> ToFiles(string apiVersion)
        {
            var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var objectName in NewObjects.Concat(_fields.Keys).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var element = _objects.TryGetValue(objectName, out var newObject) ? newObject : new XElement(Metadata + "CustomObject");
                element.Add(_fields.GetValueOrDefault(objectName) ?? []);
                files[$"objects/{objectName}.object"] = Xml(element);
            }

            var package = new XElement(Metadata + "Package",
                NewObjects.Count > 0 ? Types("CustomObject", NewObjects) : null,
                Types("CustomField", NewFields.Where(f => _existingObjects.Contains(f[..f.IndexOf('.')])).ToList()),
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
