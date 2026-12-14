namespace Sussman.Salesforce.Rest;

/// <summary>
/// A picklist field's values for a record type, as users see them (see <see cref="ISalesforceClient.GetPicklistValuesAsync"/>).
/// </summary>
/// <param name="FieldName">The field's API name, e.g. <c>Industry</c>.</param>
/// <param name="Values">The values available for the record type, in order, with their labels.</param>
/// <param name="DefaultValue">The record type's default value, if any.</param>
/// <param name="ControllerValues">
/// For a dependent picklist, the values of its controlling field (a picklist, or a checkbox: <c>false</c>, <c>true</c>)
/// by index, as <see cref="SalesforcePicklistEntry.ValidFor"/> lists them; empty otherwise.
/// </param>
public sealed record SalesforcePicklistField(
    string FieldName,
    IReadOnlyList<SalesforcePicklistEntry> Values,
    string? DefaultValue,
    IReadOnlyDictionary<string, int> ControllerValues)
{
    /// <summary>Whether the field depends on another (a dependent picklist).</summary>
    public bool IsDependent => ControllerValues.Count > 0;

    /// <summary>
    /// The values allowed when the controlling field is <paramref name="controllingValue"/> (a checkbox's <c>true</c> or
    /// <c>false</c>, case-insensitively): all values for a field that isn't dependent, none for a controlling value it doesn't know.
    /// </summary>
    public IReadOnlyList<SalesforcePicklistEntry> ValuesFor(string? controllingValue)
    {
        if (!IsDependent)
        {
            return Values;
        }

        var index = controllingValue == null ? (int?)null
            : ControllerValues.TryGetValue(controllingValue, out var i) ? i
            : ControllerValues.FirstOrDefault(c => string.Equals(c.Key, controllingValue, StringComparison.OrdinalIgnoreCase)) is { Key: not null } match ? match.Value
            : null;
        return index is { } found ? Values.Where(v => v.ValidFor.Contains(found)).ToList() : [];
    }

    /// <summary>The label of <paramref name="value"/>, or null if it isn't one of the values.</summary>
    public string? LabelOf(string? value) => Values.FirstOrDefault(v => v.Value == value)?.Label;
}

/// <summary>A picklist value: its API value (what's saved), its label (what users see) and, in a dependent picklist, the controlling values it's valid for.</summary>
public sealed record SalesforcePicklistEntry(string Value, string Label, IReadOnlyList<int> ValidFor);
