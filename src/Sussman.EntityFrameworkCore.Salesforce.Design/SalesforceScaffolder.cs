using System.Text;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Design;

/// <summary>
/// Generates entity classes and a <c>DbContext</c> for the Sussman.EntityFrameworkCore.Salesforce provider from an org's
/// metadata (the describe API): properties typed and named from the fields, read-only fields configured as
/// store-generated, external Ids, concurrency tokens, and relationships (including polymorphic lookups) between the
/// scaffolded objects.
/// </summary>
public sealed class SalesforceScaffolder(ISalesforceClient client)
{
    /// <summary>Fields maintained by the provider's conventions; no configuration is generated for them.</summary>
    private static readonly HashSet<string> ConventionSystemFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "CreatedDate", "CreatedById", "LastModifiedDate", "LastModifiedById", "SystemModstamp"
    };

    /// <summary>Field types the provider can't map; such fields are skipped with a comment.</summary>
    private static readonly HashSet<string> UnsupportedTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "anyType", "complexvalue", "json", "address", "location"
    };

    /// <summary>Describes the objects and generates the code.</summary>
    public async Task<IReadOnlyList<SalesforceScaffoldedFile>> ScaffoldAsync(
        SalesforceScaffoldingOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        // The org's objects are only needed to expand patterns and --all-custom.
        var org = options.AllCustomObjects || options.Objects.Any(IsPattern)
            ? await client.DescribeGlobalAsync(cancellationToken).ConfigureAwait(false)
            : null;
        var objectNames = SelectObjects(org, options.Objects, options.AllCustomObjects);

        var descriptions = new List<SalesforceObjectDescription>();
        foreach (var objectName in objectNames)
        {
            descriptions.Add(await client.DescribeAsync(objectName, cancellationToken).ConfigureAwait(false));
        }

        return Generate(descriptions, options);
    }

    /// <summary>
    /// The objects to scaffold: names as given, patterns (<c>*</c>, <c>?</c>) expanded over the org's queryable objects,
    /// every custom object with <paramref name="allCustomObjects"/>, minus what <c>!</c> entries match.
    /// </summary>
    internal static IReadOnlyList<string> SelectObjects(
        IReadOnlyList<SalesforceObjectSummary>? org, IReadOnlyList<string> entries, bool allCustomObjects)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (org == null && (allCustomObjects || entries.Any(IsPattern)))
        {
            throw new ArgumentException("Patterns and allCustomObjects need the org's objects.", nameof(org));
        }

        var candidates = (org ?? []).Where(o => o.Queryable && !o.DeprecatedAndHidden).ToList();
        var selected = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string name)
        {
            if (seen.Add(name))
            {
                selected.Add(name);
            }
        }

        foreach (var entry in entries.Select(e => e.Trim()).Where(e => e.Length > 0 && !e.StartsWith('!')))
        {
            if (IsPattern(entry))
            {
                var pattern = Glob(entry);
                foreach (var match in candidates.Where(o => pattern.IsMatch(o.Name)).OrderBy(o => o.Name, StringComparer.OrdinalIgnoreCase))
                {
                    Add(match.Name);
                }
            }
            else
            {
                // The org's spelling when it's known; otherwise as given (describing it then reports what's wrong).
                Add(candidates.FirstOrDefault(o => string.Equals(o.Name, entry, StringComparison.OrdinalIgnoreCase))?.Name ?? entry);
            }
        }

        if (allCustomObjects)
        {
            foreach (var custom in candidates
                         .Where(o => o is { Custom: true, CustomSetting: false } && o.Name.EndsWith("__c", StringComparison.OrdinalIgnoreCase))
                         .OrderBy(o => o.Name, StringComparer.OrdinalIgnoreCase))
            {
                Add(custom.Name);
            }
        }

        var exclusions = entries.Select(e => e.Trim()).Where(e => e.StartsWith('!') && e.Length > 1).ToList();
        var before = selected.Count;
        selected.RemoveAll(name => exclusions.Any(x => Glob(x[1..]).IsMatch(name)));
        if (selected.Count > 0)
        {
            return selected;
        }

        var included = entries.Where(e => !e.Trim().StartsWith('!') && e.Trim().Length > 0).ToList();
        throw new InvalidOperationException("No objects to scaffold: " + (
            before > 0 ? $"the exclusions ({string.Join(", ", exclusions)}) removed every object."
            : included.Count > 0 ? $"nothing in the org matches {string.Join(", ", included)}{(allCustomObjects ? ", and it has no queryable custom objects" : "")}."
            : allCustomObjects ? "the org has no queryable custom objects (other than custom settings)."
            : "name some objects, or use allCustomObjects."));
    }

    private static bool IsPattern(string entry) => entry.IndexOfAny(['*', '?']) >= 0 && !entry.StartsWith('!');

    private static System.Text.RegularExpressions.Regex Glob(string pattern)
        => new("^" + System.Text.RegularExpressions.Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>Generates the code from object descriptions.</summary>
    public static IReadOnlyList<SalesforceScaffoldedFile> Generate(
        IReadOnlyList<SalesforceObjectDescription> descriptions,
        SalesforceScaffoldingOptions options)
    {
        var plan = new ModelPlan(descriptions, options);
        var files = plan.Entities.Select(e => new SalesforceScaffoldedFile(e.ClassName + ".cs", GenerateEntity(e, options))).ToList();
        if (plan.Address is { } address)
        {
            files.Add(new SalesforceScaffoldedFile(address.ClassName + ".cs", GenerateAddress(address, options)));
        }

        files.Add(new SalesforceScaffoldedFile(options.ContextName + ".cs", GenerateContext(plan, options)));
        return files.Select(f => f with { Content = SalesforceScaffoldedFiles.Stamp(f.Content) }).ToList();
    }

    #region Plan

    private sealed class ModelPlan
    {
        public List<EntityPlan> Entities { get; } = [];

        /// <summary>The complex type of compound address fields, shared by every entity; null when there are none.</summary>
        public AddressPlan? Address { get; private set; }

        public ModelPlan(IReadOnlyList<SalesforceObjectDescription> descriptions, SalesforceScaffoldingOptions options)
        {
            var classNames = new HashSet<string>(StringComparer.Ordinal) { options.ContextName };
            foreach (var description in descriptions)
            {
                var className = options.UseApiNames ? CSharpNames.ApiClassName(description.Name) : CSharpNames.ClassName(description.Name);
                Entities.Add(new EntityPlan(description, CSharpNames.Unique(className, classNames)));
            }

            var byObject = Entities.ToDictionary(e => e.Object.Name, StringComparer.OrdinalIgnoreCase);
            // Not a DbContext member's name (Model, Database, Set, ...), which a set named after its class could take.
            var dbSetNames = new HashSet<string>(
                typeof(Microsoft.EntityFrameworkCore.DbContext).GetMembers(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                    .Select(m => m.Name),
                StringComparer.Ordinal);
            foreach (var entity in Entities)
            {
                entity.DbSetName = CSharpNames.Unique(
                    !options.PluralizeSets ? entity.ClassName
                    : options.UseApiNames ? CSharpNames.PluralApiName(entity.ClassName)
                    : CSharpNames.Plural(entity.ClassName),
                    dbSetNames);
                entity.TypeNames = classNames;
            }

            // Classes for record types, after the objects' classes so these keep their names.
            if (options.RecordTypes)
            {
                foreach (var entity in Entities)
                {
                    foreach (var recordType in (entity.Object.RecordTypeInfos ?? []).Where(r => r is { Master: false, Active: true }))
                    {
                        entity.RecordTypes.Add(new RecordTypePlan(
                            CSharpNames.Unique(options.UseApiNames
                                ? entity.ClassName + "_" + CSharpNames.Identifier(recordType.DeveloperName)
                                : entity.ClassName + CSharpNames.Pascal(recordType.DeveloperName), classNames), recordType));
                    }
                }
            }

            // One complex type for every compound address field, named after the classes.
            if (!options.FlattenAddresses && descriptions.Any(d => d.Fields.Any(f => f.Type == "address")))
            {
                Address = new AddressPlan(CSharpNames.Unique(options.AddressTypeName, classNames));
            }

            // After all class names are taken, so an enum never takes a class's name.
            foreach (var entity in Entities)
            {
                entity.PlanProperties(options, Address);
            }

            // No address with components after all (e.g. only deprecated ones): no Address type.
            if (Address != null && Entities.All(e => e.Compounds.Count == 0))
            {
                classNames.Remove(Address.ClassName);
                Address = null;
            }

            foreach (var entity in Entities)
            {
                entity.PlanRelationships(byObject);
            }
        }
    }

    private sealed class EntityPlan(SalesforceObjectDescription description, string className)
    {
        public SalesforceObjectDescription Object { get; } = description;
        public string ClassName { get; } = className;
        public string DbSetName { get; set; } = "";
        public HashSet<string> MemberNames { get; } = new(StringComparer.Ordinal);

        /// <summary>Names of the namespace's types (classes, enums, the context), shared by all entities.</summary>
        public ISet<string> TypeNames { get; set; } = new HashSet<string>();
        public List<PropertyPlan> Properties { get; } = [];
        public List<EnumPlan> Enums { get; } = [];
        public List<NavigationPlan> References { get; } = [];

        /// <summary>Polymorphic lookups (Task.What): one union-typed property each.</summary>
        public List<PolymorphicPlan> Polymorphic { get; } = [];
        public List<NavigationPlan> Collections { get; } = [];
        public List<string> SkippedFields { get; } = [];

        /// <summary>Derived classes for the object's record types.</summary>
        public List<RecordTypePlan> RecordTypes { get; } = [];

        /// <summary>Compound address fields, as properties of the shared complex type.</summary>
        public List<CompoundPlan> Compounds { get; } = [];

        /// <summary>Custom geolocation fields, as <c>SalesforceGeolocation</c> properties: (property, field, components).</summary>
        public List<(string Name, SalesforceFieldDescription Compound, IReadOnlyList<SalesforceFieldDescription> Parts)> Geolocations { get; } = [];

        /// <summary>Statements inside <c>modelBuilder.Entity&lt;T&gt;(b =&gt; { ... })</c>.</summary>
        public List<string> Configuration { get; } = [];

        /// <summary>Navigations named after the API names (<see cref="SalesforceScaffoldingOptions.UseApiNames"/>).</summary>
        public bool UseApiNames { get; private set; }

        /// <summary>Attributes rather than fluent calls where there are some (<see cref="SalesforceScaffoldingOptions.UseDataAnnotations"/>).</summary>
        public bool UseDataAnnotations { get; private set; }

        public void PlanProperties(SalesforceScaffoldingOptions options, AddressPlan? address)
        {
            UseApiNames = options.UseApiNames;
            UseDataAnnotations = options.UseDataAnnotations;
            MemberNames.Add(ClassName);

            // Compound address fields: one complex property each, whose members are the component fields.
            var components = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (address != null)
            {
                foreach (var compound in Object.Fields.Where(f => f.Type == "address" && IsIncluded(f, options)))
                {
                    var parts = Object.Fields
                        .Where(f => string.Equals(f.CompoundFieldName, compound.Name, StringComparison.OrdinalIgnoreCase) && IsIncluded(f, options))
                        .Select(f => (Field: f, Member: address.AddMember(CompoundPlan.MemberName(compound.Name, f.Name), f)))
                        .ToList();
                    if (parts.Count == 0)
                    {
                        continue;
                    }

                    components.UnionWith(parts.Select(p => p.Field.Name));
                    var compoundName = options.UseApiNames ? CSharpNames.Identifier(compound.Name) : CSharpNames.Pascal(CSharpNames.StripSuffix(compound.Name));
                    Compounds.Add(new CompoundPlan(CSharpNames.Unique(compoundName, MemberNames), address.ClassName, compound, parts));
                }
            }

            // Custom geolocations (Location__c, with Location__Latitude__s and Location__Longitude__s): SalesforceGeolocation.
            if (!options.FlattenAddresses)
            {
                foreach (var compound in Object.Fields.Where(f => f.Type == "location" && f.Name.EndsWith("__c", StringComparison.OrdinalIgnoreCase)
                                                                  && IsIncluded(f, options)))
                {
                    var stem = compound.Name[..^3];
                    var parts = Object.Fields
                        .Where(f => string.Equals(f.CompoundFieldName, compound.Name, StringComparison.OrdinalIgnoreCase) && IsIncluded(f, options)
                                    && (f.Name.Equals(stem + "__Latitude__s", StringComparison.OrdinalIgnoreCase)
                                        || f.Name.Equals(stem + "__Longitude__s", StringComparison.OrdinalIgnoreCase)))
                        .ToList();
                    if (parts.Count != 2)
                    {
                        continue;
                    }

                    components.UnionWith(parts.Select(p => p.Name));
                    var name = options.UseApiNames ? CSharpNames.Identifier(compound.Name) : CSharpNames.Pascal(CSharpNames.StripSuffix(compound.Name));
                    Geolocations.Add((CSharpNames.Unique(name, MemberNames), compound, parts));
                }
            }

            var externalIds = Object.Fields.Where(f => f.ExternalId && IsIncluded(f, options)).ToList();
            if (externalIds.Count > 1)
            {
                Configuration.Add($"// Several External ID fields ({string.Join(", ", externalIds.Select(f => f.Name))}); "
                                  + (options.UseDataAnnotations
                                      ? "mark the one to upsert by with [SalesforceExternalId]."
                                      : "mark the one to upsert by with IsSalesforceExternalId()."));
            }

            foreach (var field in Object.Fields.OrderBy(f => f.Name == "Id" ? 0 : 1))
            {
                if (!IsIncluded(field, options) || components.Contains(field.Name))
                {
                    continue;
                }

                if (UnsupportedTypes.Contains(field.Type))
                {
                    // Compound fields (addresses, geolocations) are also described as their component fields.
                    if (field.Type is not ("address" or "location"))
                    {
                        SkippedFields.Add($"{field.Name} ({field.Type}) isn't supported by the provider.");
                    }

                    continue;
                }

                var isKey = field.Name.Equals("Id", StringComparison.OrdinalIgnoreCase) && field.Type == "id";
                var baseName = CSharpNames.StripSuffix(field.Name);
                if (field.Type == "reference" && field.Name.EndsWith("__c", StringComparison.OrdinalIgnoreCase)
                    && !baseName.EndsWith("Id", StringComparison.Ordinal))
                {
                    baseName += "Id";
                }

                var propertyName = options.UseApiNames ? CSharpNames.Identifier(field.Name) : CSharpNames.Pascal(baseName);
                var property = new PropertyPlan(field, CSharpNames.Unique(propertyName, MemberNames), isKey);
                property.Type = ClrType(field, property, options);
                foreach (var call in Configure(field, property, isKey, externalIds, options))
                {
                    // With data annotations, what has an attribute goes on the property.
                    property.Add(call, options.UseDataAnnotations);
                }

                Properties.Add(property);
            }
        }

        /// <summary>The attribute for a fluent call, if there's one.</summary>
        public static string? AttributeFor(string call)
            => call switch
            {
                _ when call.StartsWith(".HasSalesforceFieldName(", StringComparison.Ordinal) => "[SalesforceField(" + call[".HasSalesforceFieldName(".Length..^1] + ")]",
                ".IsConcurrencyToken()" => "[ConcurrencyCheck]",
                ".ValueGeneratedOnAddOrUpdate()" => "[DatabaseGenerated(DatabaseGeneratedOption.Computed)]",
                ".IsSalesforceExternalId()" => "[SalesforceExternalId]",
                ".IsSalesforcePicklist()" => "[SalesforcePicklist]",
                _ when call.StartsWith(".IsSalesforcePicklist(\"", StringComparison.Ordinal) => "[SalesforcePicklist(" + call[".IsSalesforcePicklist(".Length..^1] + ")]",
                ".IsSalesforceGroupable(false)" => "[SalesforceGroupable(false)]",
                ".IsSalesforceFilterable(false)" => "[SalesforceFilterable(false)]",
                ".IsSalesforceSortable(false)" => "[SalesforceSortable(false)]",
                ".IsSalesforceReference()" => "[SalesforceReference]",
                ".IsSalesforceReference(false)" => "[SalesforceReference(false)]",
                _ => null
            };

        /// <summary>
        /// A picklist's active values in the field's order, or none when a value repeats (ignoring case), as a dependent
        /// picklist's may (StateCode's codes repeat across countries): no list of values orders it then.
        /// </summary>
        private static IReadOnlyList<string> PicklistValues(SalesforceFieldDescription field)
        {
            var values = (field.PicklistValues ?? []).Where(v => v.Active).Select(v => v.Value).ToList();
            return values.Distinct(StringComparer.OrdinalIgnoreCase).Count() == values.Count ? values : [];
        }

        private static bool IsIncluded(SalesforceFieldDescription field, SalesforceScaffoldingOptions options)
            => options.IncludeDeprecatedFields || !field.DeprecatedAndHidden;

        private string ClrType(SalesforceFieldDescription field, PropertyPlan property, SalesforceScaffoldingOptions options)
        {
            if (property.IsKey)
            {
                return "string";
            }

            var isMultiSelect = field.Type == "multipicklist";
            var activeValues = field.PicklistValues?.Count(v => v.Active) ?? 0;

            // A [Flags] enum has a bit per value: up to 63 values in a long.
            if (options.PicklistsAsEnums && (field.Type == "picklist" || isMultiSelect) && activeValues > 0
                && (!isMultiSelect || activeValues <= 63))
            {
                // A top-level type: unique among the classes and the other enums too.
                var enumPlan = new EnumPlan(
                    CSharpNames.Unique(ClassName + (options.UseApiNames ? "_" : "") + property.Name.TrimStart('@'), TypeNames), field, isMultiSelect);
                Enums.Add(enumPlan);

                // No selection is None (0), so a multi-select enum needn't be nullable.
                return isMultiSelect ? enumPlan.Name : enumPlan.Name + "?";
            }

            // Multi-select picklists are the selected values ("Golf;Tennis" => ["Golf", "Tennis"]), empty for none.
            if (isMultiSelect)
            {
                return "string[]";
            }

            var type = field.Type.ToLowerInvariant() switch
            {
                "boolean" => "bool",
                "int" => "int",
                "long" => "long",
                "double" or "currency" or "percent" => "decimal",
                "date" => "DateOnly",
                "datetime" => "DateTime",
                "time" => "TimeOnly",
                "base64" => "byte[]",
                _ => "string"
            };

            // Checkboxes are never blank; everything else can be, unless Salesforce says otherwise.
            // Reference types are always nullable: a non-nillable field is still absent from a projection or a new entity.
            return type is "string" or "byte[]" || field.Nillable ? type + "?" : type;
        }

        private IEnumerable<string> Configure(
            SalesforceFieldDescription field, PropertyPlan property, bool isKey,
            List<SalesforceFieldDescription> externalIds, SalesforceScaffoldingOptions options)
        {
            if (!string.Equals(property.Name.TrimStart('@'), field.Name, StringComparison.Ordinal))
            {
                yield return $".HasSalesforceFieldName({CSharpNames.StringLiteral(field.Name)})";
            }

            if (isKey || ConventionSystemFields.Contains(field.Name))
            {
                if (options.ConcurrencyTokens && field.Name.Equals("LastModifiedDate", StringComparison.OrdinalIgnoreCase)
                                              && field.Type == "datetime")
                {
                    yield return ".IsConcurrencyToken()";
                }

                yield break;
            }

            // Formula, roll-up, auto-number and other fields Salesforce maintains: never sent, re-read after saves.
            if (!field.Createable && !field.Updateable)
            {
                yield return ".ValueGeneratedOnAddOrUpdate()";
            }

            if (externalIds is [var onlyExternalId] && onlyExternalId == field)
            {
                yield return ".IsSalesforceExternalId()";
            }

            // A picklist as a string: its text ranges, which Salesforce evaluates inconsistently, are refused (an enum's are anyway).
            // Its active values, in the field's order (the describe's), order it on the client and in the in-memory org as
            // Salesforce orders it; all of them, as an enum would have a member for each.
            if (field.Type == "picklist" && property.Type == "string?")
            {
                yield return PicklistValues(field) is { Count: > 0 } values
                    ? $".IsSalesforcePicklist({string.Join(", ", values.Select(CSharpNames.StringLiteral))})"
                    : ".IsSalesforcePicklist()";
            }

            // GROUP BY of it fails in Salesforce (date/times, numbers with decimals, long text areas, ...): refused up front.
            if (!field.Groupable)
            {
                yield return ".IsSalesforceGroupable(false)";
            }

            // Its conditions and orderings fail in Salesforce (long text areas, some computed fields): refused up front.
            if (!field.Filterable)
            {
                yield return ".IsSalesforceFilterable(false)";
            }

            if (!field.Sortable)
            {
                yield return ".IsSalesforceSortable(false)";
            }

            // Text named as lookups are (JigsawContactId), which the provider would take for a lookup: compared as text.
            if (field.Type is not ("reference" or "id") && property.Type == "string?" && field.Name.EndsWith("Id", StringComparison.Ordinal))
            {
                yield return ".IsSalesforceReference(false)";
            }

            // Changed later, but never set when creating (e.g. Lead.EmailBouncedDate): not sent on inserts.
            if (!field.Createable && field.Updateable)
            {
                yield return ".Metadata.SetBeforeSaveBehavior(PropertySaveBehavior.Ignore)";
            }

            // Set when creating, but never changed afterwards (e.g. a master-detail field that can't be reparented).
            // Must stay last: SetAfterSaveBehavior returns void.
            if (field.Createable && !field.Updateable)
            {
                yield return ".Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore)";
            }
        }

        public void PlanRelationships(Dictionary<string, EntityPlan> byObject)
        {
            var foreignKeys = new HashSet<PropertyPlan>();
            foreach (var property in Properties.Where(p => p.Field.Type == "reference" && p.Field.RelationshipName != null))
            {
                var field = property.Field;
                var targets = (field.ReferenceTo ?? [])
                    .Select(o => byObject.GetValueOrDefault(o))
                    .OfType<EntityPlan>()
                    .ToList();
                if (targets.Count == 0)
                {
                    continue;
                }

                foreignKeys.Add(property);
                var isPolymorphic = field.ReferenceTo!.Count > 1;
                var relationship = UseApiNames ? CSharpNames.Identifier(field.RelationshipName!) : CSharpNames.Pascal(CSharpNames.StripSuffix(field.RelationshipName!));

                // A polymorphic lookup: one property of a union of the scaffolded types it can point to, paired with
                // its foreign key by name (What <-> WhatId), or by [ForeignKey] when that name is taken or doesn't fit
                // (WhatRecord for a WhatId next to a What field; Regarding__c's lookup next to its Regarding property).
                if (isPolymorphic)
                {
                    var preferred = property.Name.Length > 2 && property.Name.EndsWith("Id", StringComparison.Ordinal) ? property.Name[..^2] : relationship;
                    var unionProperty = MemberNames.Add(preferred) ? preferred : CSharpNames.Unique(preferred + "Record", MemberNames);

                    Polymorphic.Add(new PolymorphicPlan(
                        unionProperty, CSharpNames.Unique(ClassName + (UseApiNames ? "_" : "") + unionProperty, TypeNames), property, targets));
                }

                foreach (var target in targets)
                {
                    NavigationPlan? reference = null;
                    if (!isPolymorphic)
                    {
                        reference = new NavigationPlan(CSharpNames.Unique(relationship, MemberNames), target, property, field.RelationshipName!, false);
                        References.Add(reference);
                    }

                    var child = target.Object.ChildRelationships?.FirstOrDefault(c =>
                        c.RelationshipName != null
                        && string.Equals(c.ChildSObject, Object.Name, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(c.Field, field.Name, StringComparison.OrdinalIgnoreCase));
                    if (reference != null)
                    {
                        reference.CascadeDelete = child?.CascadeDelete == true;
                    }

                    if (child != null)
                    {
                        var collectionName = CSharpNames.Unique(
                            UseApiNames ? CSharpNames.Identifier(child.RelationshipName!) : CSharpNames.Pascal(CSharpNames.StripSuffix(child.RelationshipName!)),
                            target.MemberNames);
                        var collection = new NavigationPlan(collectionName, this, property, child.RelationshipName!, isPolymorphic)
                        {
                            CascadeDelete = child.CascadeDelete
                        };
                        target.Collections.Add(collection);
                        if (reference != null)
                        {
                            reference.Inverse = collection;
                        }
                    }
                }
            }

            // A lookup that isn't a foreign key in the model (its object isn't scaffolded), e.g. Partner__c or OwnerId when User
            // isn't: its values are compared as Ids (with their case; CompareTextOnClient too), which the provider doesn't do on
            // a guess from the name alone.
            foreach (var property in Properties.Where(p => p.Field.Type == "reference" && !foreignKeys.Contains(p) && p.Type is "string" or "string?"))
            {
                property.Add(".IsSalesforceReference()", UseDataAnnotations);
            }
        }
    }

    private sealed class PropertyPlan(SalesforceFieldDescription field, string name, bool isKey)
    {
        public SalesforceFieldDescription Field { get; } = field;
        public string Name { get; } = name;
        public bool IsKey { get; } = isKey;
        public string Type { get; set; } = "string";

        /// <summary>Calls chained onto <c>b.Property(e =&gt; e.Name)</c>.</summary>
        public List<string> Configuration { get; } = [];

        /// <summary>Attributes on the property (with data annotations).</summary>
        public List<string> Attributes { get; } = [];

        /// <summary>
        /// Adds a call, or with data annotations, its attribute when it has one, before the calls that must stay last
        /// (<c>.Metadata.Set...</c>, which return void).
        /// </summary>
        public void Add(string call, bool dataAnnotations)
        {
            if (dataAnnotations && EntityPlan.AttributeFor(call) is { } attribute)
            {
                Attributes.Add(attribute);
                return;
            }

            var last = Configuration.FindIndex(c => c.StartsWith(".Metadata.", StringComparison.Ordinal));
            Configuration.Insert(last < 0 ? Configuration.Count : last, call);
        }
    }

    /// <summary>A polymorphic lookup property (<c>What</c>) of a union type (<c>SalesforceTaskWhat</c>) of its scaffolded targets.</summary>
    private sealed class PolymorphicPlan(string name, string unionName, PropertyPlan foreignKey, IReadOnlyList<EntityPlan> targets)
    {
        public string Name { get; } = name;
        public string UnionName { get; } = unionName;
        public PropertyPlan ForeignKey { get; } = foreignKey;
        public IReadOnlyList<EntityPlan> Targets { get; } = targets;

        /// <summary>Paired with its foreign key by name (What and WhatId), so no [ForeignKey] is needed.</summary>
        public bool PairedByName => ForeignKey.Name == Name + "Id";
    }

    private sealed class NavigationPlan(string name, EntityPlan target, PropertyPlan foreignKey, string relationshipName, bool isPolymorphic)
    {
        public string Name { get; } = name;
        public EntityPlan Target { get; } = target;
        public PropertyPlan ForeignKey { get; } = foreignKey;
        public string RelationshipName { get; } = relationshipName;
        public bool IsPolymorphic { get; } = isPolymorphic;
        public NavigationPlan? Inverse { get; set; }

        /// <summary>Salesforce deletes the child records with the parent (master-detail, Account's contacts, ...).</summary>
        public bool CascadeDelete { get; set; }
    }

    private sealed record RecordTypePlan(string ClassName, SalesforceRecordTypeInfo RecordType);

    /// <summary>The generated <c>Address</c> complex type: the members of every scaffolded address, each typed once.</summary>
    private sealed class AddressPlan(string className)
    {
        /// <summary>The usual members first, in an address's order; others after them.</summary>
        private static readonly string[] Order =
            ["Street", "City", "State", "StateCode", "PostalCode", "Country", "CountryCode", "Latitude", "Longitude", "GeocodeAccuracy"];

        public string ClassName { get; } = className;

        private readonly Dictionary<string, string> _members = new(StringComparer.Ordinal);

        public IEnumerable<(string Name, string Type)> Members
            => _members
                .OrderBy(m => Array.IndexOf(Order, m.Key) is var i and >= 0 ? i : Order.Length)
                .ThenBy(m => m.Key, StringComparer.Ordinal)
                .Select(m => (m.Key, m.Value));

        public string AddMember(string name, SalesforceFieldDescription field)
        {
            // Every member is nullable: an address can be partly or entirely blank.
            _members.TryAdd(name, field.Type.ToLowerInvariant() switch
            {
                "double" or "currency" or "percent" => "decimal?",
                "int" => "int?",
                "boolean" => "bool?",
                _ => "string?"
            });
            return name;
        }
    }

    /// <summary>A compound address field (<c>BillingAddress</c>) and its components (<c>BillingCity</c> as <c>City</c>).</summary>
    private sealed class CompoundPlan(
        string name, string typeName, SalesforceFieldDescription compound, IReadOnlyList<(SalesforceFieldDescription Field, string Member)> parts)
    {
        public string Name { get; } = name;
        public string TypeName { get; } = typeName;
        public SalesforceFieldDescription Compound { get; } = compound;
        public IReadOnlyList<(SalesforceFieldDescription Field, string Member)> Parts { get; } = parts;

        /// <summary>The components' common prefix (<c>Billing</c>, empty for Lead's <c>Address</c>); null for a custom address.</summary>
        public string? Prefix
            => Compound.Name.EndsWith("__c", StringComparison.OrdinalIgnoreCase)
                ? null
                : Compound.Name.EndsWith("Address", StringComparison.Ordinal) ? Compound.Name[..^"Address".Length] : Compound.Name;

        /// <summary>
        /// A component's member name: <c>BillingCity</c> → <c>City</c>, a custom address's <c>Home__City__s</c> → <c>City</c>.
        /// </summary>
        public static string MemberName(string compoundName, string componentName)
        {
            if (componentName.EndsWith("__s", StringComparison.OrdinalIgnoreCase)
                && componentName.Split("__", StringSplitOptions.RemoveEmptyEntries) is { Length: >= 3 } parts)
            {
                return CSharpNames.Pascal(parts[^2]);
            }

            var prefix = compoundName.EndsWith("Address", StringComparison.Ordinal) ? compoundName[..^"Address".Length] : compoundName;
            return CSharpNames.Pascal(componentName.StartsWith(prefix, StringComparison.Ordinal) ? componentName[prefix.Length..] : componentName);
        }
    }

    private sealed class EnumPlan(string name, SalesforceFieldDescription field, bool isFlags)
    {
        public string Name { get; } = name;

        /// <summary>A multi-select picklist's [Flags] enum: a bit per value, and None.</summary>
        public bool IsFlags { get; } = isFlags;

        public IReadOnlyList<(string Member, string Value)> Members { get; } = BuildMembers(field, isFlags);

        private static List<(string, string)> BuildMembers(SalesforceFieldDescription field, bool isFlags)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            if (isFlags)
            {
                names.Add("None");
            }

            return field.PicklistValues!
                .Where(v => v.Active)
                .Select(v => (CSharpNames.Unique(CSharpNames.Pascal(v.Value), names), v.Value))
                .ToList();
        }
    }

    #endregion

    #region Code

    private static string Header(StringBuilder builder, SalesforceScaffoldingOptions options, params string[] usings)
        => Header(builder, options, options.Namespace, usings);

    private static string Header(StringBuilder builder, SalesforceScaffoldingOptions options, string @namespace, params string[] usings)
    {
        builder.AppendLine("// <auto-generated>")
            .AppendLine("//   Scaffolded from Salesforce metadata by Sussman.EntityFrameworkCore.Salesforce.Design.")
            .AppendLine("//   Regenerating overwrites this file only while it's unedited: customize the model in partial classes")
            .AppendLine("//   and OnModelCreatingPartial instead.")
            .AppendLine($"//   Context: {options.Namespace}.{options.ContextName}")
            .AppendLine("// </auto-generated>")
            .AppendLine("#nullable enable")
            .AppendLine();
        foreach (var @using in usings)
        {
            builder.AppendLine($"using {@using};");
        }

        builder.AppendLine().AppendLine($"namespace {@namespace};").AppendLine();
        return builder.ToString();
    }

    private static string GenerateEntity(EntityPlan entity, SalesforceScaffoldingOptions options)
    {
        var builder = new StringBuilder();
        string[] usings = entity.Enums.Count > 0 ? ["System", "System.Collections.Generic", "System.Text.Json.Serialization"] : ["System", "System.Collections.Generic"];
        if (options.UseDataAnnotations)
        {
            usings = [.. usings, "System.ComponentModel.DataAnnotations", "System.ComponentModel.DataAnnotations.Schema", "Sussman.EntityFrameworkCore.Salesforce"];
        }
        else if (entity.Geolocations.Count > 0)
        {
            usings = [.. usings, "Sussman.EntityFrameworkCore.Salesforce"];
        }

        Header(builder, options, usings);

        Summary(builder, "", entity.Object.Label, entity.Object.Name);
        if (options.UseDataAnnotations && entity.ClassName != entity.Object.Name)
        {
            builder.AppendLine($"[SalesforceObject({CSharpNames.StringLiteral(entity.Object.Name)})]");
        }

        builder.AppendLine($"public partial class {entity.ClassName}").AppendLine("{");

        foreach (var property in entity.Properties)
        {
            Summary(builder, "    ", property.Field.Label, property.Field.Name);
            foreach (var attribute in property.Attributes)
            {
                builder.AppendLine("    " + attribute);
            }

            var initializer = property.IsKey ? " = null!;" : property.Type == "string[]" ? " = [];" : "";
            builder.AppendLine($"    public {property.Type} {property.Name} {{ get; set; }}{initializer}").AppendLine();
        }

        foreach (var compound in entity.Compounds)
        {
            Summary(builder, "    ", compound.Compound.Label, compound.Compound.Name);
            builder.AppendLine($"    public {compound.TypeName} {compound.Name} {{ get; set; }} = new();").AppendLine();
        }

        foreach (var (name, compound, _) in entity.Geolocations)
        {
            Summary(builder, "    ", compound.Label, compound.Name);
            builder.AppendLine($"    public SalesforceGeolocation {name} {{ get; set; }} = new();").AppendLine();
        }

        foreach (var reference in entity.References)
        {
            builder.AppendLine($"    public {reference.Target.ClassName}? {reference.Name} {{ get; set; }}").AppendLine();
        }

        foreach (var polymorphic in entity.Polymorphic)
        {
            builder.AppendLine($"    /// <summary>The record {CSharpNames.XmlText(polymorphic.ForeignKey.Field.Name)} points to: {string.Join(", ", polymorphic.Targets.Select(t => t.ClassName))}, or none.</summary>");
            if (!polymorphic.PairedByName)
            {
                builder.AppendLine($"    [global::System.ComponentModel.DataAnnotations.Schema.ForeignKey(nameof({polymorphic.ForeignKey.Name}))]");
            }

            builder.AppendLine($"    public {polymorphic.UnionName} {polymorphic.Name} {{ get; set; }}").AppendLine();
        }

        foreach (var collection in entity.Collections)
        {
            builder.AppendLine($"    public List<{collection.Target.ClassName}> {collection.Name} {{ get; set; }} = [];").AppendLine();
        }

        foreach (var skipped in entity.SkippedFields)
        {
            builder.AppendLine($"    // Skipped: {skipped}");
        }

        TrimTrailingBlankLine(builder);
        builder.AppendLine("}");

        foreach (var recordType in entity.RecordTypes)
        {
            builder.AppendLine();
            Summary(builder, "", recordType.RecordType.Name, recordType.RecordType.DeveloperName);
            builder.AppendLine($"public partial class {recordType.ClassName} : {entity.ClassName}")
                .AppendLine("{")
                .AppendLine("}");
        }

        foreach (var polymorphic in entity.Polymorphic)
        {
            var targets = polymorphic.Targets.Select(t => t.ClassName).ToList();
            builder.AppendLine()
                .AppendLine($"/// <summary>A {CSharpNames.XmlText(entity.ClassName)}.{polymorphic.Name}: {string.Join(", ", targets)}, or none (a union on .NET 11).</summary>")
                .AppendLine($"[global::Sussman.EntityFrameworkCore.Salesforce.SalesforcePolymorphic({string.Join(", ", targets.Select(t => $"typeof({t})"))})]")
                .AppendLine("#if NET11_0_OR_GREATER")
                .AppendLine("[global::System.Runtime.CompilerServices.Union]")
                .AppendLine("#endif")
                .AppendLine($"public readonly partial struct {polymorphic.UnionName}")
                .AppendLine("{")
                .AppendLine("    public object? Value { get; }")
                .AppendLine();
            foreach (var target in targets)
            {
                builder.AppendLine($"    public {polymorphic.UnionName}({target} value) => Value = value;");
            }

            builder.AppendLine();
            foreach (var target in targets)
            {
                builder.AppendLine($"    public static implicit operator {polymorphic.UnionName}({target} value) => new(value);");
            }

            builder.AppendLine("}");
        }

        foreach (var enumPlan in entity.Enums)
        {
            builder.AppendLine();
            if (enumPlan.IsFlags)
            {
                builder.AppendLine($"/// <summary>The values of a multi-select picklist: combine them with |.</summary>")
                    .AppendLine("[Flags]")
                    .AppendLine($"public enum {enumPlan.Name} : long").AppendLine("{")
                    .AppendLine("    None = 0,");
            }
            else
            {
                builder.AppendLine($"public enum {enumPlan.Name}").AppendLine("{");
            }

            for (var i = 0; i < enumPlan.Members.Count; i++)
            {
                var (member, value) = enumPlan.Members[i];

                // '@' only escapes a keyword; '_' (before a leading digit) is part of the name.
                if (member.TrimStart('@') != value)
                {
                    builder.AppendLine($"    [JsonStringEnumMemberName({CSharpNames.StringLiteral(value)})]");
                }

                builder.AppendLine(enumPlan.IsFlags ? $"    {member} = 1L << {i}," : $"    {member},");
            }

            builder.AppendLine("}");
        }

        return builder.ToString();
    }

    private static string GenerateAddress(AddressPlan address, SalesforceScaffoldingOptions options)
    {
        var builder = new StringBuilder();
        Header(builder, options, "System");
        builder.AppendLine("/// <summary>A compound address field (<c>BillingAddress</c>, <c>MailingAddress</c>, ...): its component fields.</summary>")
            .AppendLine($"public partial record {address.ClassName}")
            .AppendLine("{");
        foreach (var (name, type) in address.Members)
        {
            builder.AppendLine($"    public {type} {name} {{ get; set; }}").AppendLine();
        }

        TrimTrailingBlankLine(builder);
        builder.AppendLine("}");
        return builder.ToString();
    }

    private static string GenerateContext(ModelPlan plan, SalesforceScaffoldingOptions options)
    {
        var builder = new StringBuilder();
        var contextNamespace = options.ContextNamespace ?? options.Namespace;
        Header(builder, options, contextNamespace, contextNamespace == options.Namespace
            ? ["Microsoft.EntityFrameworkCore", "Microsoft.EntityFrameworkCore.Metadata", "Sussman.EntityFrameworkCore.Salesforce"]
            : ["Microsoft.EntityFrameworkCore", "Microsoft.EntityFrameworkCore.Metadata", "Sussman.EntityFrameworkCore.Salesforce", options.Namespace]);

        builder.AppendLine($"public partial class {options.ContextName}(DbContextOptions<{options.ContextName}> options) : DbContext(options)")
            .AppendLine("{");
        foreach (var entity in plan.Entities)
        {
            builder.AppendLine($"    public DbSet<{entity.ClassName}> {entity.DbSetName} => Set<{entity.ClassName}>();").AppendLine();
        }

        builder.AppendLine("    protected override void OnModelCreating(ModelBuilder modelBuilder)").AppendLine("    {");
        foreach (var entity in plan.Entities)
        {
            var statements = EntityStatements(entity, plan.Address, options.UseDataAnnotations).ToList();
            if (statements.Count == 0)
            {
                continue;
            }

            builder.AppendLine($"        modelBuilder.Entity<{entity.ClassName}>(b =>").AppendLine("        {");
            foreach (var statement in statements)
            {
                builder.AppendLine($"            {statement}");
            }

            builder.AppendLine("        });").AppendLine();
        }

        // Record types: classes deriving from their object's class, told apart by RecordType.DeveloperName.
        foreach (var recordType in plan.Entities.SelectMany(e => e.RecordTypes))
        {
            builder.AppendLine($"        modelBuilder.Entity<{recordType.ClassName}>().HasSalesforceRecordType({CSharpNames.StringLiteral(recordType.RecordType.DeveloperName)});");
        }

        if (plan.Entities.Any(e => e.RecordTypes.Count > 0))
        {
            builder.AppendLine();
        }

        builder.AppendLine("        OnModelCreatingPartial(modelBuilder);").AppendLine("    }").AppendLine()
            .AppendLine("    partial void OnModelCreatingPartial(ModelBuilder modelBuilder);")
            .AppendLine("}");

        return builder.ToString();
    }

    private static IEnumerable<string> EntityStatements(EntityPlan entity, AddressPlan? address, bool dataAnnotations)
    {
        // With data annotations, [SalesforceObject] on the class.
        if (!dataAnnotations && entity.ClassName != entity.Object.Name)
        {
            yield return $"b.ToSalesforceObject({CSharpNames.StringLiteral(entity.Object.Name)});";
        }

        foreach (var line in entity.Configuration)
        {
            yield return line;
        }

        foreach (var property in entity.Properties.Where(p => p.Configuration.Count > 0))
        {
            yield return $"b.Property(e => e.{property.Name}){string.Concat(property.Configuration)};";
        }

        // A geolocation property maps to the field named after it (Location → Location__c); others are named.
        foreach (var (name, compound, parts) in entity.Geolocations)
        {
            var implied = name.EndsWith("__c", StringComparison.OrdinalIgnoreCase) ? name : name + "__c";
            var lines = new List<string>();
            if (!string.Equals(implied, compound.Name, StringComparison.Ordinal))
            {
                lines.Add($"c.HasSalesforceGeolocation({CSharpNames.StringLiteral(compound.Name)});");
            }

            // Components the API user can't create or update aren't sent.
            foreach (var part in parts)
            {
                var member = part.Name.EndsWith("__Latitude__s", StringComparison.OrdinalIgnoreCase) ? "Latitude" : "Longitude";
                var behavior = !part.Createable && !part.Updateable ? ".ValueGeneratedOnAddOrUpdate()"
                    : !part.Createable ? ".Metadata.SetBeforeSaveBehavior(PropertySaveBehavior.Ignore)"
                    : !part.Updateable ? ".Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore)"
                    : null;
                // Numbers with decimals, which Salesforce can't group by.
                var groupable = part.Groupable ? null : ".IsSalesforceGroupable(false)";
                var markers = groupable + (part.Filterable ? null : ".IsSalesforceFilterable(false)") + (part.Sortable ? null : ".IsSalesforceSortable(false)");
                if (behavior != null || markers.Length > 0)
                {
                    lines.Add($"c.Property(g => g.{member}){markers}{behavior};");
                }
            }

            if (lines.Count > 0)
            {
                yield return $"b.ComplexProperty(e => e.{name}, c =>{Environment.NewLine}            {{{Environment.NewLine}"
                             + string.Concat(lines.Select(l => $"                {l}{Environment.NewLine}")) + "            });";
            }
        }

        foreach (var compound in entity.Compounds)
        {
            var lines = new List<string>();
            if (compound.Prefix is { Length: > 0 } prefix)
            {
                lines.Add($"c.HasSalesforceFieldPrefix({CSharpNames.StringLiteral(prefix)});");
            }

            // Members of other addresses that this one doesn't have.
            foreach (var (member, _) in address!.Members.Where(m => compound.Parts.All(p => p.Member != m.Name)))
            {
                lines.Add($"c.Ignore({CSharpNames.StringLiteral(member)});");
            }

            foreach (var (field, member) in compound.Parts)
            {
                var configuration = new List<string>();
                if (field.Name != (compound.Prefix ?? "\0") + member)
                {
                    configuration.Add($".HasSalesforceFieldName({CSharpNames.StringLiteral(field.Name)})");
                }

                // State and country picklists (StateCode, CountryCode): their text ranges are refused. Fluent also with data
                // annotations, as the rest of a compound's configuration: the address type is shared by all of them. Without
                // their values: StateCode's codes repeat across countries (no list orders them), and CountryCode's 200-odd
                // would be repeated in every address's configuration; they sort as text on the client.
                if (field.Type == "picklist")
                {
                    configuration.Add(".IsSalesforcePicklist()");
                }

                // Latitude and Longitude, which Salesforce can't group by.
                if (!field.Groupable)
                {
                    configuration.Add(".IsSalesforceGroupable(false)");
                }

                if (!field.Filterable)
                {
                    configuration.Add(".IsSalesforceFilterable(false)");
                }

                if (!field.Sortable)
                {
                    configuration.Add(".IsSalesforceSortable(false)");
                }

                if (!field.Createable && !field.Updateable)
                {
                    configuration.Add(".ValueGeneratedOnAddOrUpdate()");
                }
                else if (!field.Createable)
                {
                    configuration.Add(".Metadata.SetBeforeSaveBehavior(PropertySaveBehavior.Ignore)");
                }
                else if (!field.Updateable)
                {
                    configuration.Add(".Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore)");
                }

                if (configuration.Count > 0)
                {
                    lines.Add($"c.Property(a => a.{member}){string.Concat(configuration)};");
                }
            }

            yield return lines.Count == 0
                ? $"b.ComplexProperty(e => e.{compound.Name});"
                : $"b.ComplexProperty(e => e.{compound.Name}, c =>{Environment.NewLine}            {{{Environment.NewLine}"
                  + string.Concat(lines.Select(l => $"                {l}{Environment.NewLine}")) + "            });";
        }

        foreach (var reference in entity.References)
        {
            var withMany = reference.Inverse == null ? "WithMany()" : $"WithMany(p => p.{reference.Inverse.Name})";
            // A child that can't be without its parent, deleted with it (a comment's case): required, so that removing it from the
            // parent's collection deletes it, where clearing its lookup would be ignored (it can't be updated) or refused.
            var cascade = reference.CascadeDelete
                ? (reference.ForeignKey.Field.Nillable ? "" : ".IsRequired()") + ".OnDelete(DeleteBehavior.Cascade)"
                : "";
            yield return $"b.HasOne(e => e.{reference.Name}).{withMany}.HasForeignKey(e => e.{reference.ForeignKey.Name}){cascade};";

            // The provider infers AccountId → Account and Parent__c → Parent__r; configure anything else.
            if (!string.Equals(InferredParentRelationship(reference.ForeignKey.Field.Name), reference.RelationshipName, StringComparison.OrdinalIgnoreCase))
            {
                yield return $"b.Navigation(e => e.{reference.Name}).HasSalesforceRelationshipName({CSharpNames.StringLiteral(reference.RelationshipName)});";
            }
        }

        // A polymorphic lookup has no navigation: its relationship name goes on its foreign key.
        foreach (var polymorphic in entity.Polymorphic)
        {
            if (polymorphic.ForeignKey.Field.RelationshipName is { } relationshipName
                && !string.Equals(InferredParentRelationship(polymorphic.ForeignKey.Field.Name), relationshipName, StringComparison.OrdinalIgnoreCase))
            {
                yield return $"b.Property(e => e.{polymorphic.ForeignKey.Name}).HasSalesforceRelationshipName({CSharpNames.StringLiteral(relationshipName)});";
            }
        }

        // Children through a polymorphic lookup (Account.Tasks through Task.What): configured from this side, since the
        // child's side is a union property rather than a navigation.
        foreach (var collection in entity.Collections.Where(c => c.IsPolymorphic))
        {
            var cascade = collection.CascadeDelete ? ".OnDelete(DeleteBehavior.Cascade)" : "";
            yield return $"b.HasMany(e => e.{collection.Name}).WithOne().HasForeignKey(e => e.{collection.ForeignKey.Name}){cascade};";
        }

        // Child relationship names default to the navigation name.
        foreach (var collection in entity.Collections.Where(c => !string.Equals(c.Name, c.RelationshipName, StringComparison.OrdinalIgnoreCase)))
        {
            yield return $"b.Navigation(e => e.{collection.Name}).HasSalesforceRelationshipName({CSharpNames.StringLiteral(collection.RelationshipName)});";
        }
    }

    private static string InferredParentRelationship(string foreignKeyField)
        => foreignKeyField.EndsWith("__c", StringComparison.OrdinalIgnoreCase)
            ? foreignKeyField[..^3] + "__r"
            : foreignKeyField.Length > 2 && foreignKeyField.EndsWith("Id", StringComparison.Ordinal)
                ? foreignKeyField[..^2]
                : foreignKeyField;

    private static void Summary(StringBuilder builder, string indent, string? label, string apiName)
        => builder.AppendLine($"{indent}/// <summary>{CSharpNames.XmlText(label ?? apiName)} (<c>{CSharpNames.XmlText(apiName)}</c>).</summary>");

    private static void TrimTrailingBlankLine(StringBuilder builder)
    {
        var newLine = Environment.NewLine;
        if (builder.ToString().EndsWith(newLine + newLine, StringComparison.Ordinal))
        {
            builder.Length -= newLine.Length;
        }
    }

    #endregion
}
