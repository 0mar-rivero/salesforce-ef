using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Testing;

/// <summary>
/// An in-memory Salesforce org for tests: records by object, as the REST API stores and returns them. Contexts configured
/// with <c>UseSalesforceInMemory(org)</c> query and save them with Salesforce's semantics (case-insensitive text, null
/// rules, Ids, audit fields, all-or-nothing requests, <c>If-Unmodified-Since</c> concurrency checks); seed and inspect
/// records directly with <see cref="Add"/> and <see cref="Records"/>.
/// </summary>
/// <remarks>
/// Each write moves the org's clock on by a second, so a record changed after it was read always fails a concurrency
/// check, as in an org (whose checks have one-second precision). Thread-safe; share one org between contexts to test
/// concurrent changes.
/// </remarks>
public sealed class InMemorySalesforceOrg
{
    private static readonly Dictionary<string, string> KeyPrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Account"] = "001", ["Contact"] = "003", ["Opportunity"] = "006", ["Lead"] = "00Q", ["Case"] = "500", ["User"] = "005",
        ["Task"] = "00T", ["Event"] = "00U", ["Campaign"] = "701", ["Product2"] = "01t", ["Pricebook2"] = "01s", ["Order"] = "801",
        ["Contract"] = "800", ["Attachment"] = "00P", ["Note"] = "002", ["ContentVersion"] = "068", ["ContentDocument"] = "069", ["ContentDocumentLink"] = "06A",
        ["RecordType"] = "012", ["Asset"] = "02i"
    };

    private readonly object _lock = new();
    private readonly Dictionary<string, Dictionary<string, Record>> _objects = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Record> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<Func<IReadOnlyDictionary<string, object?>, string?>>> _rules = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _customPrefixes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Object, string RecordType), Dictionary<string, Sussman.Salesforce.Rest.SalesforcePicklistField>> _picklists = new();
    private readonly bool _realTime;
    private long _sequence;
    private DateTime _now;

    /// <param name="now">
    /// The org's clock at the start: it then moves only a second per write, so timestamps are predictable. By default,
    /// the current time, followed as it passes.
    /// </param>
    public InMemorySalesforceOrg(DateTimeOffset? now = null)
    {
        _realTime = now == null;
        _now = Truncate((now ?? DateTimeOffset.UtcNow).UtcDateTime);
        Client = new InMemorySalesforceClient(this);
    }

    /// <summary>The org as an <see cref="ISalesforceClient"/> (used by <c>UseSalesforceInMemory</c>).</summary>
    public ISalesforceClient Client { get; }

    /// <summary>
    /// The org's clock (UTC, whole seconds): the current time (or the last write's, if later), or for a fixed start, the
    /// last write's. Date literals (<c>TODAY</c>, <c>THIS_MONTH</c>) are evaluated on it.
    /// </summary>
    public DateTimeOffset Now
    {
        get
        {
            lock (_lock)
            {
                return new DateTimeOffset(_realTime && Truncate(DateTime.UtcNow) is var now && now > _now ? now : _now, TimeSpan.Zero);
            }
        }
    }

    /// <summary>
    /// Adds a record (e.g. <c>org.Add("Account", new Dictionary&lt;string, object?&gt; { ["Name"] = "Acme" })</c>), with an Id and audit
    /// fields unless given, and returns its Id. Values are as the REST API takes them: text, numbers, booleans, or dates
    /// and times (formatted as Salesforce does).
    /// </summary>
    public string Add(string objectName, IReadOnlyDictionary<string, object?> fields)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objectName);
        ArgumentNullException.ThrowIfNull(fields);
        lock (_lock)
        {
            return Insert(objectName, ToNodes(fields), validate: false).Id;
        }
    }

    /// <summary>
    /// Adds a record type for <paramref name="objectName"/> (<c>RecordType</c> records with its developer name), for entities
    /// mapped with <c>HasSalesforceRecordType</c>; returns its Id.
    /// </summary>
    public string AddRecordType(string objectName, string developerName, string? label = null)
        => Add("RecordType", new Dictionary<string, object?>
        {
            ["SobjectType"] = objectName, ["DeveloperName"] = developerName, ["Name"] = label ?? developerName, ["IsActive"] = true
        });

    /// <summary>
    /// Sets a picklist field's values (what <c>GetPicklistValuesAsync</c> returns), for a record type (its Id, from
    /// <see cref="AddRecordType"/>) or, by default, for the master record type, which record types without their own fall back to.
    /// </summary>
    public void SetPicklist(string objectName, Sussman.Salesforce.Rest.SalesforcePicklistField picklist, string? recordTypeId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objectName);
        ArgumentNullException.ThrowIfNull(picklist);
        lock (_lock)
        {
            var key = (objectName.ToUpperInvariant(), RecordTypeKey(recordTypeId));
            if (!_picklists.TryGetValue(key, out var fields))
            {
                _picklists[key] = fields = new Dictionary<string, Sussman.Salesforce.Rest.SalesforcePicklistField>(StringComparer.OrdinalIgnoreCase);
            }

            fields[picklist.FieldName] = picklist;
        }
    }

    /// <summary>
    /// Sets a picklist field's values, in order, each its own label, for the master record type, which record types without
    /// their own fall back to: <c>org.SetPicklist("Account", "Industry", "Banking", "Energy")</c>.
    /// </summary>
    /// <remarks>
    /// For other labels, a default value, a dependent picklist or one record type's values, pass a
    /// <see cref="SalesforcePicklistField"/> to <see cref="SetPicklist(string, SalesforcePicklistField, string?)"/>.
    /// </remarks>
    /// <param name="objectName">The object's API name.</param>
    /// <param name="fieldName">The field's API name.</param>
    /// <param name="values">The values; none for a picklist without values.</param>
    // The other overload wins where both apply (a null or a target-typed new(...) as the second argument): without this,
    // those calls would be ambiguous.
    [OverloadResolutionPriority(-1)]
    public void SetPicklist(string objectName, string fieldName, params string[] values)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fieldName);
        ArgumentNullException.ThrowIfNull(values);
        if (values.Contains(null))
        {
            throw new ArgumentException($"A value of the picklist '{objectName}.{fieldName}' is null.", nameof(values));
        }

        SetPicklist(objectName, new SalesforcePicklistField(
            fieldName, [.. values.Select(v => new SalesforcePicklistEntry(v, v, []))], null, new Dictionary<string, int>()));
    }

    // A record type's Id, 15 or 18 characters, as the 15 that identify it.
    private static string RecordTypeKey(string? recordTypeId)
        => (recordTypeId ?? Sussman.Salesforce.Rest.SalesforceClient.MasterRecordTypeId)[..Math.Min(15, (recordTypeId ?? Sussman.Salesforce.Rest.SalesforceClient.MasterRecordTypeId).Length)];

    internal IReadOnlyDictionary<string, Sussman.Salesforce.Rest.SalesforcePicklistField> Picklists(string objectName, string? recordTypeId)
    {
        lock (_lock)
        {
            var master = RecordTypeKey(null);
            var recordType = RecordTypeKey(recordTypeId);
            if (recordType != master
                && !RecordsOf("RecordType", includeDeleted: false).Any(r => RecordTypeKey(r.Id) == recordType
                                                                           && string.Equals(r["SobjectType"]?.GetValue<string>(), objectName, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InMemorySaveException(404, "NOT_FOUND", $"The record type '{recordTypeId}' doesn't exist for '{objectName}'.");
            }

            var result = new Dictionary<string, Sussman.Salesforce.Rest.SalesforcePicklistField>(
                _picklists.GetValueOrDefault((objectName.ToUpperInvariant(), master)) ?? [], StringComparer.OrdinalIgnoreCase);
            if (recordType != master
                && _picklists.TryGetValue((objectName.ToUpperInvariant(), recordType), out var own))
            {
                foreach (var (field, picklist) in own)
                {
                    result[field] = picklist;
                }
            }

            return result;
        }
    }

    /// <summary>
    /// Adds a rule that saves of <paramref name="objectName"/> must pass, like a validation rule: it gets the record's fields
    /// after the change (a field it doesn't have reads as null), and returns the error message to fail the save with
    /// (<c>FIELD_CUSTOM_VALIDATION_EXCEPTION</c>), or null. E.g. <c>org.AddValidationRule("Account", a =&gt; a["Name"] is null ? "Name is required" : null)</c>.
    /// </summary>
    public void AddValidationRule(string objectName, Func<IReadOnlyDictionary<string, object?>, string?> rule)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objectName);
        ArgumentNullException.ThrowIfNull(rule);
        lock (_lock)
        {
            if (!_rules.TryGetValue(objectName, out var rules))
            {
                _rules[objectName] = rules = [];
            }

            rules.Add(rule);
        }
    }

    /// <summary>The records of an object (not deleted ones), as field name to value (text, numbers, booleans, nulls).</summary>
    public IReadOnlyList<IReadOnlyDictionary<string, object?>> Records(string objectName)
    {
        lock (_lock)
        {
            return _objects.TryGetValue(objectName, out var records)
                ? records.Values.Where(r => !r.IsDeleted).Select(r => r.Snapshot()).ToList()
                : [];
        }
    }

    /// <summary>A record by Id (any object), or null.</summary>
    public IReadOnlyDictionary<string, object?>? Find(string id)
    {
        lock (_lock)
        {
            return _byId.TryGetValue(id, out var record) && !record.IsDeleted ? record.Snapshot() : null;
        }
    }

    /// <summary>Removes every record, rule and record type.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _objects.Clear();
            _byId.Clear();
            _rules.Clear();
            _duplicateRules.Clear();
        }
    }

    // --- Used by the in-memory client and query evaluator, under the org's lock. ---

    internal object Lock => _lock;

    internal sealed class Record(string objectName, string id)
    {
        public string ObjectName { get; } = objectName;
        public string Id { get; } = id;
        public Dictionary<string, JsonNode?> Fields { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool IsDeleted { get; set; }

        /// <summary>When the record was deleted (on the org's clock).</summary>
        public DateTime? DeletedAt { get; set; }

        public JsonNode? this[string field] => Fields.TryGetValue(field, out var value) ? value : null;

        public IReadOnlyDictionary<string, object?> Snapshot()
            => Fields.ToDictionary(f => f.Key, f => ToClr(f.Value), StringComparer.OrdinalIgnoreCase);

        public Record Clone()
        {
            var copy = new Record(ObjectName, Id) { IsDeleted = IsDeleted, DeletedAt = DeletedAt };
            foreach (var (key, value) in Fields)
            {
                copy.Fields[key] = value?.DeepClone();
            }

            return copy;
        }
    }

    internal IEnumerable<Record> RecordsOf(string objectName, bool includeDeleted)
        => _objects.TryGetValue(objectName, out var records) ? records.Values.Where(r => includeDeleted || !r.IsDeleted) : [];

    internal Record? FindRecord(string id) => _byId.GetValueOrDefault(id);

    /// <summary>Every record of every object (not deleted).</summary>
    internal IEnumerable<Record> AllRecords() => _objects.Values.SelectMany(o => o.Values).Where(r => !r.IsDeleted);

    /// <summary>A copy of the store, to restore when an all-or-nothing request fails.</summary>
    internal object Snapshot()
        => (_objects.ToDictionary(o => o.Key, o => o.Value.ToDictionary(r => r.Key, r => r.Value.Clone()), StringComparer.OrdinalIgnoreCase), _now, _sequence);

    internal void Restore(object snapshot)
    {
        var (objects, now, sequence) = ((Dictionary<string, Dictionary<string, Record>>, DateTime, long))snapshot;
        _objects.Clear();
        _byId.Clear();
        foreach (var (name, records) in objects)
        {
            _objects[name] = records;
            foreach (var record in records.Values)
            {
                _byId[record.Id] = record;
            }
        }

        _now = now;
        _sequence = sequence;
    }

    internal Record Insert(string objectName, Dictionary<string, JsonNode?> fields, bool validate = true)
    {
        var id = fields.TryGetValue("Id", out var given) && given is JsonValue value && value.GetValueKind() == JsonValueKind.String
                                                                     && value.GetValue<string>() is { Length: > 0 } explicitId
            ? explicitId
            : null;
        if (id != null && _byId.ContainsKey(id))
        {
            throw new InMemorySaveException(400, "DUPLICATE_VALUE", $"duplicate value found: Id duplicates value on record with id: {id}");
        }

        var record = new Record(objectName, id ?? "pending");
        foreach (var (key, field) in fields)
        {
            if (!AuditFields.Contains(key))
            {
                record.Fields[key] = field?.DeepClone();
            }
        }

        if (validate)
        {
            Validate(record);
        }

        // Only a record that's saved takes an Id and a time.
        var timestamp = Tick();
        record = Rename(record, id ?? NewId(objectName));
        record.Fields["Id"] = record.Id;
        record.Fields["CreatedDate"] = timestamp;
        record.Fields["LastModifiedDate"] = timestamp;
        record.Fields["SystemModstamp"] = timestamp;
        record.Fields["IsDeleted"] = false;

        if (!_objects.TryGetValue(objectName, out var records))
        {
            _objects[objectName] = records = new Dictionary<string, Record>(StringComparer.Ordinal);
        }

        records[record.Id] = record;
        _byId[record.Id] = record;
        if (string.Equals(objectName, "ContentVersion", StringComparison.OrdinalIgnoreCase))
        {
            AddVersion(record, timestamp);
        }

        return record;
    }

    /// <summary>
    /// As Salesforce: a new ContentVersion without a ContentDocumentId creates its document, linked to the record in its
    /// FirstPublishLocationId; one with it is the document's new latest version.
    /// </summary>
    private void AddVersion(Record version, JsonNode? timestamp)
    {
        var path = version["PathOnClient"]?.GetValue<string>();
        var extension = Path.GetExtension(path ?? "").TrimStart('.') is { Length: > 0 } ext ? ext.ToLowerInvariant() : null;
        var size = version["VersionData"] is JsonValue data && data.GetValueKind() == JsonValueKind.String
            ? Convert.FromBase64String(data.GetValue<string>()).LongLength
            : 0;
        version.Fields["FileExtension"] = extension;
        version.Fields["ContentSize"] = size;
        version.Fields["IsLatest"] = true;
        if (version["Title"] is null || version["Title"] is JsonValue t && t.GetValueKind() == JsonValueKind.String && t.GetValue<string>().Length == 0)
        {
            version.Fields["Title"] = Path.GetFileNameWithoutExtension(path) is { Length: > 0 } name ? name : path;
        }

        var documentId = version["ContentDocumentId"]?.GetValue<string>();
        Record document;
        if (documentId != null)
        {
            // A new version of an existing document (as Salesforce, an unknown one fails the insert).
            document = Existing("ContentDocument", documentId);
            foreach (var older in RecordsOf("ContentVersion", false).Where(v => v != version && v["ContentDocumentId"]?.GetValue<string>() == documentId))
            {
                older.Fields["IsLatest"] = false;
            }
        }
        else
        {
            document = Insert("ContentDocument", new Dictionary<string, JsonNode?>(), validate: false);
            document.Fields["CreatedDate"] = version["CreatedDate"]?.DeepClone();
            version.Fields["ContentDocumentId"] = document.Id;
            if (version["FirstPublishLocationId"]?.GetValue<string>() is { } recordId)
            {
                Insert("ContentDocumentLink", new Dictionary<string, JsonNode?>
                {
                    ["ContentDocumentId"] = document.Id, ["LinkedEntityId"] = recordId, ["ShareType"] = "V", ["Visibility"] = "AllUsers"
                }, validate: false);
            }
        }

        document.Fields["Title"] = version["Title"]?.DeepClone();
        document.Fields["FileExtension"] = extension;
        document.Fields["ContentSize"] = size;
        document.Fields["LatestPublishedVersionId"] = version.Id;
        document.Fields["LastModifiedDate"] = timestamp?.DeepClone();
    }

    internal Record Update(string objectName, string id, Dictionary<string, JsonNode?> fields, string? ifUnmodifiedSince)
    {
        var record = Existing(objectName, id);
        CheckUnmodified(record, ifUnmodifiedSince);

        var updated = record.Clone();
        foreach (var (key, value) in fields)
        {
            if (!AuditFields.Contains(key))
            {
                updated.Fields[key] = value?.DeepClone();
            }
        }

        Validate(updated);
        var timestamp = Tick();
        foreach (var (key, value) in updated.Fields)
        {
            record.Fields[key] = value;
        }

        record.Fields["LastModifiedDate"] = timestamp;
        record.Fields["SystemModstamp"] = timestamp;
        return record;
    }

    internal void Delete(string id, string? ifUnmodifiedSince)
    {
        var record = _byId.TryGetValue(id, out var found) && !found.IsDeleted
            ? found
            : throw new InMemorySaveException(404, "ENTITY_IS_DELETED", "entity is deleted");
        if (string.Equals(record.ObjectName, "ContentVersion", StringComparison.OrdinalIgnoreCase))
        {
            // As Salesforce: a file's versions go with its document.
            throw new InMemorySaveException(400, "INVALID_TYPE_FOR_OPERATION", "entity type cannot be deleted: delete its ContentDocument");
        }
        CheckUnmodified(record, ifUnmodifiedSince);
        record.DeletedAt = ReadTimestamp(Tick());
        record.IsDeleted = true;
        record.Fields["IsDeleted"] = true;

        // A document goes with its versions and the links to records; a record with its links to files.
        var parts = string.Equals(record.ObjectName, "ContentDocument", StringComparison.OrdinalIgnoreCase)
            ? RecordsOf("ContentVersion", false).Concat(RecordsOf("ContentDocumentLink", false)).Where(r => r["ContentDocumentId"]?.GetValue<string>() == id)
            : RecordsOf("ContentDocumentLink", false).Where(r => r["LinkedEntityId"]?.GetValue<string>() == id);
        foreach (var part in parts.ToList())
        {
            part.DeletedAt = record.DeletedAt;
            part.IsDeleted = true;
            part.Fields["IsDeleted"] = true;
        }
    }

    /// <summary>
    /// Restores a record from the Recycle Bin, with what was deleted with it (its links to files, a document's versions),
    /// as Salesforce's undelete does.
    /// </summary>
    internal void Undelete(string id)
    {
        var record = _byId.TryGetValue(id, out var found) && found.IsDeleted && found.DeletedAt != null
            ? found
            : throw new InMemorySaveException(400, "UNDELETE_FAILED", "Entity is not in the recycle bin");
        var deletedAt = record.DeletedAt;
        foreach (var part in _objects.Values.SelectMany(o => o.Values)
                     .Where(r => r == record || r.IsDeleted && r.DeletedAt == deletedAt && r.Fields.Values.Any(v => v is JsonValue value
                         && value.GetValueKind() == JsonValueKind.String && value.GetValue<string>() == id))
                     .ToList())
        {
            part.DeletedAt = null;
            part.IsDeleted = false;
            part.Fields["IsDeleted"] = false;
        }

        var restoredAt = Tick();
        record.Fields["LastModifiedDate"] = restoredAt;
        record.Fields["SystemModstamp"] = restoredAt;
    }

    /// <summary>
    /// Adds a duplicate rule for <paramref name="objectName"/>, as <c>FindDuplicatesAsync</c> runs them: <paramref name="matches"/>
    /// gets a record's fields and an existing record's (a field it doesn't have reads as null) and says whether they're
    /// duplicates, e.g. <c>org.AddDuplicateRule("Account", "Same_Name", (a, b) =&gt; Equals(a["Name"], b["Name"]))</c>.
    /// </summary>
    /// <param name="allowSave">Whether the rule alerts rather than blocks.</param>
    public void AddDuplicateRule(
        string objectName, string name, Func<IReadOnlyDictionary<string, object?>, IReadOnlyDictionary<string, object?>, bool> matches, bool allowSave = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objectName);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(matches);
        lock (_lock)
        {
            _duplicateRules.Add((objectName, name, matches, allowSave));
        }
    }

    private readonly List<(string Object, string Name, Func<IReadOnlyDictionary<string, object?>, IReadOnlyDictionary<string, object?>, bool> Matches, bool AllowSave)> _duplicateRules = [];

    internal IEnumerable<(string Name, bool AllowSave, Func<IReadOnlyDictionary<string, object?>, IReadOnlyDictionary<string, object?>, bool> Matches)> DuplicateRules(string objectName)
        => _duplicateRules.Where(r => string.Equals(r.Object, objectName, StringComparison.OrdinalIgnoreCase)).Select(r => (r.Name, r.AllowSave, r.Matches));

    internal Record Existing(string objectName, string id)
        => _byId.TryGetValue(id, out var record) && !record.IsDeleted && string.Equals(record.ObjectName, objectName, StringComparison.OrdinalIgnoreCase)
            ? record
            : throw new InMemorySaveException(404, "NOT_FOUND", "The requested resource does not exist");

    /// <summary>Fields Salesforce sets itself, whatever a request sends (in any case).</summary>
    private static readonly HashSet<string> AuditFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "Id", "CreatedDate", "LastModifiedDate", "SystemModstamp", "IsDeleted"
    };

    private static Record Rename(Record record, string id)
    {
        var renamed = new Record(record.ObjectName, id);
        foreach (var (key, value) in record.Fields)
        {
            renamed.Fields[key] = value;
        }

        return renamed;
    }

    private static void CheckUnmodified(Record record, string? ifUnmodifiedSince)
    {
        if (ifUnmodifiedSince == null)
        {
            return;
        }

        var since = DateTime.Parse(ifUnmodifiedSince, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
        if (ReadTimestamp(record["LastModifiedDate"]) > since)
        {
            throw new InMemorySaveException(412, "PRECONDITION_FAILED", "The requested entity has been modified since the time specified in If-Unmodified-Since header");
        }
    }

    private void Validate(Record record)
    {
        if (!_rules.TryGetValue(record.ObjectName, out var rules))
        {
            return;
        }

        // A field the record doesn't have reads as null, as in a formula.
        var fields = new NullForMissing(record.Snapshot());
        foreach (var rule in rules)
        {
            if (rule(fields) is { } message)
            {
                throw new InMemorySaveException(400, "FIELD_CUSTOM_VALIDATION_EXCEPTION", message);
            }
        }
    }

    /// <summary>The time of a write: a second after the previous one, at least.</summary>
    private string Tick()
    {
        var now = _realTime ? Truncate(DateTime.UtcNow) : _now;
        _now = now > _now ? now : _now.AddSeconds(1);
        return FormatTimestamp(_now);
    }

    private string NewId(string objectName)
    {
        if (!KeyPrefixes.TryGetValue(objectName, out var prefix) && !_customPrefixes.TryGetValue(objectName, out prefix))
        {
            // Custom objects: a00, a01, ... in the order they're first written.
            prefix = "a" + (_customPrefixes.Count % 36).ToString("x2", CultureInfo.InvariantCulture)[..2].ToUpperInvariant();
            _customPrefixes[objectName] = prefix;
        }

        return prefix + "000" + (++_sequence).ToString("D9", CultureInfo.InvariantCulture) + "AAA";
    }

    internal static string FormatTimestamp(DateTime utc) => utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'+0000'", CultureInfo.InvariantCulture);

    internal static DateTime? ReadTimestamp(JsonNode? value)
        => value?.GetValueKind() == JsonValueKind.String
           && DateTime.TryParse(value.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : null;

    private static DateTime Truncate(DateTime utc) => new(utc.Ticks - utc.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);

    /// <summary>Field values as JSON, as a REST request would send them.</summary>
    internal static Dictionary<string, JsonNode?> ToNodes(IReadOnlyDictionary<string, object?> fields)
    {
        var nodes = new Dictionary<string, JsonNode?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in fields)
        {
            nodes[key] = value switch
            {
                null => null,
                JsonNode node => node.DeepClone(),
                JsonElement element => JsonNode.Parse(element.GetRawText()),
                DateTime dt => FormatTimestamp(dt.Kind == DateTimeKind.Local ? dt.ToUniversalTime() : DateTime.SpecifyKind(dt, DateTimeKind.Utc)),
                DateTimeOffset dto => FormatTimestamp(dto.UtcDateTime),
                DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                _ => JsonSerializer.SerializeToNode(value)
            };
        }

        return nodes;
    }

    private static object? ToClr(JsonNode? node)
        => node?.GetValueKind() switch
        {
            null or JsonValueKind.Null => null,
            JsonValueKind.String => node.GetValue<string>(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => node.GetValue<decimal>(),
            _ => node.ToJsonString()
        };
}

/// <summary>A record's fields, where a field it doesn't have reads as null.</summary>
internal sealed class NullForMissing(IReadOnlyDictionary<string, object?> fields) : IReadOnlyDictionary<string, object?>
{
    public object? this[string key] => fields.TryGetValue(key, out var value) ? value : null;
    public IEnumerable<string> Keys => fields.Keys;
    public IEnumerable<object?> Values => fields.Values;
    public int Count => fields.Count;
    public bool ContainsKey(string key) => fields.ContainsKey(key);
    public bool TryGetValue(string key, out object? value) => fields.TryGetValue(key, out value);
    public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => fields.GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>A save the in-memory org refuses, as Salesforce would: the HTTP status and error.</summary>
internal sealed class InMemorySaveException(int status, string errorCode, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string ErrorCode { get; } = errorCode;
}
