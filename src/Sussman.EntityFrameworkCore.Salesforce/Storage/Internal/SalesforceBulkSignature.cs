using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Sussman.Salesforce.Bulk;

namespace Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;

/// <summary>
/// Matches a Bulk API insert or upsert job's results to the records submitted, by their fields. Bulk API 2.0 doesn't
/// document the order of a job's results (it splits a job into chunks it processes in parallel), so they're matched by
/// the fields Salesforce echoes with each, which aren't always as they were sent (checked in an org, API v67):
/// <list type="bullet">
/// <item>numbers in Salesforce's own form (<c>0</c> as <c>0.0</c>, <c>1</c> as <c>1.0</c>, <c>-2.010</c> as <c>-2.01</c>): compared by value;</item>
/// <item>date/times in UTC with milliseconds (<c>...10:20:30.999+05:30</c> as <c>...04:50:30.999Z</c>, <c>...30Z</c> as <c>...30.000Z</c>): compared as instants;</item>
/// <item>checkboxes as <c>true</c>/<c>false</c> (<c>TRUE</c> and <c>1</c> as <c>true</c>): compared as booleans;</item>
/// <item>line breaks <c>\r\n</c> as <c>\n</c>.</item>
/// </list>
/// Other values come back as sent: text untrimmed (though Salesforce saves it trimmed), dates, picklist and multi-select
/// values in the order sent, 15-character Ids.
/// </summary>
internal sealed class SalesforceBulkSignature
{
    private enum Kind
    {
        Text,
        Number,
        Boolean,
        DateTime
    }

    private readonly IReadOnlyList<(string Name, Kind Kind)> _columns;

    /// <param name="records">The records submitted, as field name → value sent.</param>
    /// <param name="entityTypes">
    /// The entity types of the records: a field's kind is its property's type before any value converter (a number stored
    /// as text is still a number field); fields without a property are typed by the values sent.
    /// </param>
    public SalesforceBulkSignature(IEnumerable<IReadOnlyDictionary<string, object?>> records, IEnumerable<IEntityType> entityTypes)
    {
        var list = records.ToList();
        var properties = entityTypes.Distinct()
            .SelectMany(t => t.GetFlattenedProperties())
            .GroupBy(p => p.GetSalesforceFieldName(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        _columns = list.SelectMany(r => r.Keys).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)
            .Select(c => (c, properties.TryGetValue(c, out var property)
                ? KindOf(property.ClrType)
                : list.Select(r => r.FirstOrDefault(f => string.Equals(f.Key, c, StringComparison.OrdinalIgnoreCase)).Value).FirstOrDefault(v => v != null) is { } value
                    ? KindOf(value.GetType())
                    : Kind.Text))
            .ToList();
    }

    private static Kind KindOf(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return type == typeof(bool) ? Kind.Boolean
            : type == typeof(DateTime) || type == typeof(DateTimeOffset) ? Kind.DateTime
            : type.IsPrimitive && type != typeof(char) && type != typeof(IntPtr) && type != typeof(UIntPtr) || type == typeof(decimal) ? Kind.Number
            : Kind.Text;
    }

    /// <summary>The signature of a submitted record.</summary>
    public string Of(IReadOnlyDictionary<string, object?> record)
        => Of(c => record.FirstOrDefault(f => string.Equals(f.Key, c, StringComparison.OrdinalIgnoreCase)).Value);

    /// <summary>The signature of a result, from its echoed fields.</summary>
    public string Of(IReadOnlyDictionary<string, string> fields)
        => Of(c => fields.TryGetValue(c, out var value) ? value : fields.FirstOrDefault(f => string.Equals(f.Key, c, StringComparison.OrdinalIgnoreCase)).Value);

    private string Of(Func<string, object?> value)
        => string.Join("\u001f", _columns.Select(c => Text(value(c.Name), c.Kind)));

    private static string Text(object? value, Kind kind)
    {
        // As sent (a double in its round-trip form, a converted value as its provider value), or as echoed.
        var text = SalesforceBulkFormat.Format(value);
        return kind switch
        {
            // G29 drops trailing zeros: 0.0, 0 and 0.00 are all "0". Beyond decimal's range, as a double.
            Kind.Number when decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                => number.ToString("G29", CultureInfo.InvariantCulture),
            Kind.Number when double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var large)
                => large.ToString("R", CultureInfo.InvariantCulture),
            Kind.Boolean when text.Trim() is var flag && (flag == "1" || flag.Equals("true", StringComparison.OrdinalIgnoreCase)) => "true",
            Kind.Boolean when text.Trim() is var flag && (flag == "0" || flag.Equals("false", StringComparison.OrdinalIgnoreCase)) => "false",
            Kind.DateTime when DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var instant)
                => instant.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
            _ => text.Replace("\r\n", "\n", StringComparison.Ordinal)
        };
    }
}
