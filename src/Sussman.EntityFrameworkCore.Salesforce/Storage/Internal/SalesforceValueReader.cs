using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Sussman.EntityFrameworkCore.Salesforce.Query.Expressions.Internal;

namespace Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;

/// <summary>
/// Converts values from Salesforce REST API JSON records into CLR values.
/// </summary>
public static partial class SalesforceValueReader
{
    /// <summary>
    /// Reads a field from a record. Relationship paths such as <c>Owner.Name</c> are followed through nested objects;
    /// a missing or null relationship yields <c>null</c>.
    /// </summary>
    public static object? ReadField(JsonElement record, SoqlField field)
    {
        // A parent mapped to a record type: null when the record's parent is of another record type.
        if (field is { RecordTypes: { } recordTypes, RecordTypePath: { } recordTypePath }
            && !(TryGetPath(record, recordTypePath + ".RecordType.DeveloperName", out var actual)
                 && actual.ValueKind == JsonValueKind.String
                 && recordTypes.Contains(actual.GetString()!, StringComparer.OrdinalIgnoreCase)))
        {
            return null;
        }

        // A record type hierarchy's discriminator: other record types (and none) are the root's.
        if (field.Property is { } property && Metadata.Internal.SalesforceRecordTypes.IsDiscriminator(property))
        {
            return Metadata.Internal.SalesforceRecordTypes.NormalizeDiscriminator(
                property, field.PolymorphicType == null && TryGetPath(record, field.ResultName, out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null);
        }

        // WITH HIGHLIGHT: HTML, the value encoded with the terms in <mark> (as Salesforce returns it, whatever the case
        // of the field's name); a value without a highlight is encoded alike.
        if (field.Function == "highlight")
        {
            if (record.ValueKind == JsonValueKind.Object)
            {
                foreach (var member in record.EnumerateObject())
                {
                    if (member.Value.ValueKind == JsonValueKind.String
                        && member.Name.Equals("highlight." + field.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        return member.Value.GetString();
                    }
                }
            }

            return TryGetPath(record, field.Name, out var plain) && plain.ValueKind == JsonValueKind.String
                ? System.Net.WebUtility.HtmlEncode(plain.GetString())
                : null;
        }

        JsonElement current;
        if (field is { PolymorphicType: { } type, PolymorphicPath: { } path })
        {
            // TYPEOF: the parent is whatever type the record points at; other types' fields read as null.
            if (!TryGetPath(record, path, out var parent)
                || parent.ValueKind != JsonValueKind.Object
                || !parent.TryGetProperty("attributes", out var attributes)
                || !attributes.TryGetProperty("type", out var parentType)
                || !string.Equals(parentType.GetString(), type, StringComparison.OrdinalIgnoreCase)
                || !TryGetPath(parent, field.PolymorphicLeaf, out current))
            {
                return null;
            }
        }
        else if (!TryGetPath(record, field.ResultName, out current))
        {
            return null;
        }

        try
        {
            // DAY_IN_WEEK is 1 (Sunday) to 7 (Saturday), .NET's DayOfWeek 0 to 6.
            return field.IsDayInWeek
                ? ReadValue(current, typeof(int?)) is int day ? (DayOfWeek)(day - 1) : null
                : ReadValue(current, field.ProviderClrType);
        }
        catch (Exception e) when (e is FormatException or InvalidOperationException or JsonException or OverflowException)
        {
            throw new InvalidOperationException(
                $"Could not convert the value of Salesforce field '{field.Name}' ({current.GetRawText()}) to '{field.ProviderClrType.Name}'.",
                e);
        }
    }

    /// <summary>Follows a field path such as <c>Account.Owner.Name</c> through nested relationship objects.</summary>
    public static bool TryGetPath(JsonElement record, string path, out JsonElement value)
    {
        value = record;
        foreach (var segment in path.Split('.'))
        {
            if (value.ValueKind != JsonValueKind.Object || !TryGetPropertyIgnoreCase(value, segment, out value))
            {
                return false;
            }
        }

        return true;
    }

    public static object? ReadValue(JsonElement element, Type type)
    {
        // A blank multi-select picklist is no values: an empty collection, or a [Flags] enum's 0 (null if nullable).
        if (SalesforceMultiSelect.IsStringCollection(type))
        {
            return SalesforceMultiSelect.Split(element.ValueKind == JsonValueKind.String ? element.GetString() : null, type);
        }

        if (element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return type.IsEnum && SalesforceMultiSelect.IsFlagsEnum(type) ? Enum.ToObject(type, 0) : null;
        }

        type = Nullable.GetUnderlyingType(type) ?? type;

        if (type == typeof(string))
        {
            return element.ValueKind == JsonValueKind.String ? element.GetString() : element.GetRawText();
        }

        // Base64 content. (Queries return a URL instead, which the query downloads before reading.)
        if (type == typeof(byte[]))
        {
            return element.GetBytesFromBase64();
        }

        if (type.IsEnum)
        {
            return element.ValueKind == JsonValueKind.String
                ? SalesforcePicklist.FromValue(type, element.GetString()!)
                : Enum.ToObject(type, element.GetInt64());
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            var text = element.GetString()!;

            if (type == typeof(DateTime))
            {
                return ParseDateTimeOffset(text).UtcDateTime;
            }

            if (type == typeof(DateTimeOffset))
            {
                return ParseDateTimeOffset(text);
            }

            if (type == typeof(DateOnly))
            {
                return text.Length > 10
                    ? DateOnly.FromDateTime(ParseDateTimeOffset(text).UtcDateTime)
                    : DateOnly.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            }

            if (type == typeof(TimeOnly))
            {
                // Salesforce Time fields: "10:30:00.000Z"
                return TimeOnly.Parse(text.TrimEnd('Z'), CultureInfo.InvariantCulture);
            }

            if (type == typeof(TimeSpan))
            {
                return TimeSpan.Parse(text.TrimEnd('Z'), CultureInfo.InvariantCulture);
            }

            if (type == typeof(Guid))
            {
                return Guid.Parse(text);
            }

            if (type == typeof(bool))
            {
                return bool.Parse(text);
            }

            if (type == typeof(char))
            {
                return text.Length > 0 ? text[0] : default;
            }

            if (typeof(IConvertible).IsAssignableFrom(type))
            {
                // Numbers occasionally arrive as strings (and always from Bulk API queries), integers with a fractional
                // part (42.0) as well.
                if (IsInteger(type))
                {
                    var number = decimal.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
                    return decimal.Truncate(number) == number
                        ? Convert.ChangeType(number, type, CultureInfo.InvariantCulture)
                        : throw new FormatException($"'{text}' isn't a whole number, so it can't be read as {type.Name}.");
                }

                return Convert.ChangeType(text, type, CultureInfo.InvariantCulture);
            }
        }

        if (type == typeof(bool))
        {
            return element.GetBoolean();
        }

        if (element.ValueKind == JsonValueKind.Number)
        {
            // Aggregates (and some number fields) come back with a fractional part, e.g. 42.0.
            if (IsInteger(type) && !element.TryGetInt64(out _))
            {
                return Convert.ChangeType(element.GetDecimal(), type, CultureInfo.InvariantCulture);
            }

            if (type == typeof(int)) return element.GetInt32();
            if (type == typeof(long)) return element.GetInt64();
            if (type == typeof(decimal)) return element.GetDecimal();
            if (type == typeof(double)) return element.GetDouble();
            if (type == typeof(float)) return element.GetSingle();
            if (type == typeof(short)) return element.GetInt16();
            if (type == typeof(byte)) return element.GetByte();
            if (type == typeof(uint)) return element.GetUInt32();
            if (type == typeof(ulong)) return element.GetUInt64();
            if (type == typeof(ushort)) return element.GetUInt16();
            if (type == typeof(sbyte)) return element.GetSByte();
        }

        return element.Deserialize(type);
    }

    /// <summary>
    /// Parses Salesforce datetimes such as <c>2024-01-15T10:30:00.000+0000</c> (offset without a colon) as well as
    /// standard ISO 8601 values and plain dates.
    /// </summary>
    public static DateTimeOffset ParseDateTimeOffset(string text)
    {
        var normalized = OffsetWithoutColon().Replace(text, "$1:$2");
        return DateTimeOffset.Parse(
            normalized,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces);
    }

    private static bool IsInteger(Type type)
        => type == typeof(int) || type == typeof(long) || type == typeof(short) || type == typeof(byte)
           || type == typeof(uint) || type == typeof(ulong) || type == typeof(ushort) || type == typeof(sbyte);

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string name, out JsonElement value)
    {
        if (element.TryGetProperty(name, out value))
        {
            return true;
        }

        // Salesforce field names are case-insensitive, but the JSON uses the canonical casing.
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    [GeneratedRegex(@"([+-]\d{2})(\d{2})$")]
    private static partial Regex OffsetWithoutColon();
}
