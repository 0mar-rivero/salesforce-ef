using System.Globalization;
using System.Numerics;
using Avro;
using Avro.Generic;
using Avro.IO;

namespace Sussman.Salesforce.PubSub;

/// <summary>Avro encoding and decoding of Pub/Sub event payloads.</summary>
internal static class SalesforceAvro
{
    public static IReadOnlyDictionary<string, object?> Decode(RecordSchema schema, byte[] payload)
    {
        var reader = new GenericDatumReader<GenericRecord>(schema, schema);
        var record = reader.Read(null!, new BinaryDecoder(new MemoryStream(payload)));
        return ToDictionary(record);
    }

    private static readonly int UnixEpochDay = DateOnly.FromDateTime(DateTime.UnixEpoch).DayNumber;

    public static byte[] Encode(RecordSchema schema, IReadOnlyDictionary<string, object?> fields)
    {
        var record = ToRecord(schema, fields);
        using var stream = new MemoryStream();
        try
        {
            new GenericDatumWriter<GenericRecord>(schema).Write(record, new BinaryEncoder(stream));
        }
        catch (AvroException e)
        {
            throw new ArgumentException($"The event's fields don't fit its schema '{schema.Name}': {e.Message}", nameof(fields), e);
        }

        return stream.ToArray();
    }

    private static Dictionary<string, object?> ToDictionary(GenericRecord record)
    {
        var fields = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in record.Schema.Fields)
        {
            fields[field.Name] = record.TryGetValue(field.Name, out var value) ? FromAvro(value) : null;
        }

        return fields;
    }

    private static object? FromAvro(object? value)
        => value switch
        {
            null => null,
            GenericRecord record => ToDictionary(record),
            GenericEnum @enum => @enum.Value,
            GenericFixed @fixed => @fixed.Value,
            string or byte[] => value,
            IDictionary<string, object> map => map.ToDictionary(e => e.Key, e => FromAvro(e.Value)),
            System.Collections.IEnumerable list => list.Cast<object?>().Select(FromAvro).ToList(),
            _ => value
        };

    private static GenericRecord ToRecord(RecordSchema schema, IReadOnlyDictionary<string, object?> fields)
    {
        var record = new GenericRecord(schema);
        foreach (var field in schema.Fields)
        {
            var value = fields.FirstOrDefault(f => string.Equals(f.Key, field.Name, StringComparison.OrdinalIgnoreCase)).Value;
            record.Add(field.Name, ToAvro(field.Schema, value, field.Name));
        }

        return record;
    }

    private static object? ToAvro(Schema schema, object? value, string name)
    {
        if (schema is UnionSchema union)
        {
            if (value == null)
            {
                return union.Schemas.Any(s => s.Tag == Schema.Type.Null)
                    ? null
                    : throw new ArgumentException($"The field '{name}' is required.");
            }

            var branch = union.Schemas.FirstOrDefault(s => s.Tag != Schema.Type.Null)
                         ?? throw new ArgumentException($"The field '{name}' can only be null.");
            return ToAvro(branch, value, name);
        }

        if (value == null)
        {
            return schema.Tag == Schema.Type.Null ? null : throw new ArgumentException($"The field '{name}' is required.");
        }

        return schema.Tag switch
        {
            Schema.Type.String => value is IFormattable formattable ? formattable.ToString(null, CultureInfo.InvariantCulture) : value.ToString(),
            Schema.Type.Long => value switch
            {
                DateTimeOffset dto => dto.ToUnixTimeMilliseconds(),
                DateTime dt => new DateTimeOffset(dt.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(dt, DateTimeKind.Utc) : dt).ToUnixTimeMilliseconds(),
                // Dates and date/times (also as text: 2026-12-11, 2026-12-11T10:00:00.000Z) are milliseconds since 1970;
                // Platform Event dates are their midnight UTC.
                DateOnly date => new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).ToUnixTimeMilliseconds(),
                string text when DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                    => new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).ToUnixTimeMilliseconds(),
                string text when text.Contains('T') && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
                    => parsed.ToUnixTimeMilliseconds(),
                _ => Convert.ToInt64(value, CultureInfo.InvariantCulture)
            },
            // Date fields as days since 1970 (where a schema declares them as int).
            Schema.Type.Int => value switch
            {
                DateOnly date => date.DayNumber - UnixEpochDay,
                DateTime dt => DateOnly.FromDateTime(dt).DayNumber - UnixEpochDay,
                string text when DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                    => day.DayNumber - UnixEpochDay,
                _ => Convert.ToInt32(value, CultureInfo.InvariantCulture)
            },
            Schema.Type.Double => Convert.ToDouble(value, CultureInfo.InvariantCulture),
            Schema.Type.Float => Convert.ToSingle(value, CultureInfo.InvariantCulture),
            Schema.Type.Boolean => Convert.ToBoolean(value, CultureInfo.InvariantCulture),
            Schema.Type.Bytes => value as byte[] ?? throw new ArgumentException($"The field '{name}' takes bytes."),
            Schema.Type.Enumeration => new GenericEnum((EnumSchema)schema, value.ToString()!),
            Schema.Type.Record => ToRecord((RecordSchema)schema, value as IReadOnlyDictionary<string, object?>
                                                               ?? throw new ArgumentException($"The field '{name}' takes a dictionary of its fields.")),
            Schema.Type.Array => ((System.Collections.IEnumerable)value).Cast<object?>()
                .Select(item => ToAvro(((ArraySchema)schema).ItemSchema, item, name)).ToArray(),
            _ => value
        };
    }

    /// <summary>
    /// Field names from a change event's field bitmaps: <c>0x…</c> marks top-level fields by their position in the
    /// schema, and <c>N-0x…</c> the fields of the compound field at position N (e.g. an address).
    /// </summary>
    public static IReadOnlyList<string> FieldNames(RecordSchema schema, object? bitmaps)
    {
        if (bitmaps is not IEnumerable<object?> list)
        {
            return [];
        }

        var names = new List<string>();
        foreach (var entry in list.OfType<string>())
        {
            var dash = entry.IndexOf('-');
            if (dash < 0)
            {
                names.AddRange(Positions(entry).Where(i => i < schema.Fields.Count).Select(i => schema.Fields[i].Name));
            }
            else if (int.TryParse(entry[..dash], NumberStyles.None, CultureInfo.InvariantCulture, out var parentIndex)
                     && parentIndex < schema.Fields.Count
                     && Unwrap(schema.Fields[parentIndex].Schema) is RecordSchema compound)
            {
                var parent = schema.Fields[parentIndex].Name;
                names.AddRange(Positions(entry[(dash + 1)..]).Where(i => i < compound.Fields.Count).Select(i => parent + "." + compound.Fields[i].Name));
            }
        }

        return names;
    }

    private static IEnumerable<int> Positions(string hex)
    {
        var digits = hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? hex[2..] : hex;
        if (digits.Length == 0
            || !BigInteger.TryParse("0" + digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var bits))
        {
            yield break;
        }

        for (var i = 0; !bits.IsZero; i++, bits >>= 1)
        {
            if (!bits.IsEven)
            {
                yield return i;
            }
        }
    }

    public static Schema Unwrap(Schema schema)
        => schema is UnionSchema union ? union.Schemas.FirstOrDefault(s => s.Tag != Schema.Type.Null) ?? schema : schema;
}
