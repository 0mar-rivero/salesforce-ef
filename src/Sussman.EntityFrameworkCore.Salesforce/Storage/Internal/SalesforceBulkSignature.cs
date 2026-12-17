using System.Globalization;
using Sussman.Salesforce.Bulk;

namespace Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;

/// <summary>
/// Matches a Bulk API insert job's results to the records submitted, by their fields: results come back in any order,
/// with the fields as Salesforce echoes them, which isn't always as they were sent. Numbers come back in Salesforce's own
/// form (checked in an org: <c>0</c> as <c>0.0</c>, <c>1</c> as <c>1.0</c>, <c>-2.010</c> as <c>-2.01</c>), so they're
/// compared by value; line endings may change.
/// </summary>
internal sealed class SalesforceBulkSignature
{
    private readonly IReadOnlyList<string> _columns;
    private readonly HashSet<string> _numeric;

    public SalesforceBulkSignature(IEnumerable<IReadOnlyDictionary<string, object?>> records)
    {
        var list = records.ToList();
        _columns = list.SelectMany(r => r.Keys).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
        _numeric = new HashSet<string>(
            list.SelectMany(r => r).Where(f => f.Value is byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal).Select(f => f.Key),
            StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The signature of a submitted record.</summary>
    public string Of(IReadOnlyDictionary<string, object?> record)
        => Of(c => record.FirstOrDefault(f => string.Equals(f.Key, c, StringComparison.OrdinalIgnoreCase)).Value);

    /// <summary>The signature of a result, from its echoed fields.</summary>
    public string Of(IReadOnlyDictionary<string, string> fields)
        => Of(c => fields.TryGetValue(c, out var value) ? value : fields.FirstOrDefault(f => string.Equals(f.Key, c, StringComparison.OrdinalIgnoreCase)).Value);

    private string Of(Func<string, object?> value)
        => string.Join("\u001f", _columns.Select(c => Text(value(c), _numeric.Contains(c))));

    private static string Text(object? value, bool numeric)
        => numeric && ToDecimal(value) is { } number
            // G29 drops trailing zeros: 0.0, 0 and 0.00 are all "0".
            ? number.ToString("G29", CultureInfo.InvariantCulture)
            : SalesforceBulkFormat.Format(value).Replace("\r\n", "\n", StringComparison.Ordinal);

    // As sent (a double in its round-trip form), parsed; a value beyond decimal's range is compared as text.
    private static decimal? ToDecimal(object? value)
        => value != null && decimal.TryParse(SalesforceBulkFormat.Format(value), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : null;
}
