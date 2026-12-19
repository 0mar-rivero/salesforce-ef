using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Sussman.EntityFrameworkCore.Salesforce.Query.Expressions;
using Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;

namespace Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

/// <summary>
/// A child subquery's ordering applied to its rows on the client, when the subquery is merged with other reads of the
/// same relationship that order the children differently (the merged subquery then reads every child the reads filter
/// for, and each read sorts them, then takes its own). Only orderings the client sorts as Salesforce does (see
/// <see cref="Blocker"/>): whole numbers, dates and date/times; with <c>CompareTextOnClient</c>, text as Salesforce orders
/// it (<see cref="SalesforceCollation"/>, checked in an <c>en_US</c> org) and string picklists whose values the model
/// lists (<see cref="SalesforcePicklistOrder"/>). Nulls sort as the orderings are sent: first ascending, and last
/// descending (<c>NULLS LAST</c>) unless the field can't be null. Rows that tie stay in the merged subquery's order, which
/// for SOQL is as good as any: it returns ties in no particular order.
/// </summary>
public sealed class SoqlClientOrdering
{
    private readonly IReadOnlyList<(IComparer<object> Comparer, bool Ascending, bool NullsFirst)> _keys;
    private readonly int[]? _indexes;

    /// <summary>The orderings, each with whether its nulls sort first (ascending, or descending of a field that's never null).</summary>
    public SoqlClientOrdering(IReadOnlyList<(SoqlOrdering Ordering, bool NullsFirst)> orderings, bool compareText)
    {
        Orderings = orderings;
        _keys = orderings.Select(o => (ValueComparer(o.Ordering.Field, compareText)
                                       ?? throw new InvalidOperationException($"'{o.Ordering.Field.Name}' isn't sorted on the client."),
            o.Ordering.IsAscending, o.NullsFirst)).ToList();
    }

    private SoqlClientOrdering(SoqlClientOrdering ordering, int[] indexes)
    {
        Orderings = ordering.Orderings;
        _keys = ordering._keys;
        _indexes = indexes;
    }

    public IReadOnlyList<(SoqlOrdering Ordering, bool NullsFirst)> Orderings { get; }

    /// <summary>The fields the orderings read.</summary>
    public IEnumerable<SoqlField> Fields => Orderings.Select(o => o.Ordering.Field);

    /// <summary>
    /// The first ordering the client doesn't sort as Salesforce does, or null: it sorts the child's own whole numbers,
    /// dates and date/times, and with <paramref name="compareText"/> (<c>CompareTextOnClient</c>) its text (not Ids,
    /// whose order wasn't checked) and string picklists whose values the model lists. Not fractional numbers (a currency
    /// field sorts by converted amounts in multi-currency orgs), checkboxes and times (not checked), enum picklists,
    /// values with a converter, parents' fields or functions.
    /// </summary>
    public static SoqlOrdering? Blocker(IEnumerable<SoqlOrdering> orderings, bool compareText)
        => orderings.FirstOrDefault(o => o.Fallback != null || ValueComparer(o.Field, compareText) == null);

    /// <summary>The ordering reading its fields at their positions in the merged subquery's <paramref name="projection"/>.</summary>
    public SoqlClientOrdering Bind(IReadOnlyList<SoqlField> projection)
        => new(this, Fields.Select(f => SoqlClientFilter.IndexOf(projection, f) is var i and >= 0
            ? i
            : throw new InvalidOperationException($"The merged child subquery doesn't select '{f.Name}', which a read orders by.")).ToArray());

    /// <summary>The rows in the read's order (the ordering <see cref="Bind"/>s its fields first).</summary>
    public IReadOnlyList<ValueBuffer>? Sort(IReadOnlyList<ValueBuffer>? rows)
    {
        if (rows == null || rows.Count < 2)
        {
            return rows;
        }

        var indexes = _indexes ?? throw new InvalidOperationException("The client ordering isn't bound to the subquery's fields.");
        IOrderedEnumerable<ValueBuffer>? ordered = null;
        for (var i = 0; i < _keys.Count; i++)
        {
            var index = indexes[i];
            var (comparer, ascending, nullsFirst) = _keys[i];

            // Nulls first or last whichever the direction: a null is the smallest value ascending, the largest descending
            // unless it sorts first.
            var withNulls = Comparer<object?>.Create((x, y) => x == null || y == null
                ? x == null ? y == null ? 0 : nullsFirst == ascending ? -1 : 1 : nullsFirst == ascending ? 1 : -1
                : comparer.Compare(x, y));
            object? Key(ValueBuffer row) => row[index];
            ordered = ordered == null
                ? ascending ? rows.OrderBy(Key, withNulls) : rows.OrderByDescending(Key, withNulls)
                : ascending ? ordered.ThenBy(Key, withNulls) : ordered.ThenByDescending(Key, withNulls);
        }

        return ordered!.ToList();
    }

    // How the values of a field (not null) are ordered as Salesforce orders them, or null.
    internal static IComparer<object>? ValueComparer(SoqlField field, bool compareText)
    {
        if (field is not { IsPlainField: true, Arguments: null, PolymorphicType: null, RecordTypes: null, Property: { } property }
            || field.Name.Contains('.')
            || property.GetTypeMapping().Converter != null)
        {
            return null;
        }

        var type = Nullable.GetUnderlyingType(field.ProviderClrType) ?? field.ProviderClrType;
        if (type == typeof(int) || type == typeof(long) || type == typeof(short) || type == typeof(byte) || type == typeof(sbyte)
            || type == typeof(ushort) || type == typeof(uint))
        {
            return Comparer<object>.Create((x, y) => Convert.ToInt64(x, CultureInfo.InvariantCulture).CompareTo(Convert.ToInt64(y, CultureInfo.InvariantCulture)));
        }

        if (type == typeof(DateOnly))
        {
            return Comparer<object>.Create((x, y) => ((DateOnly)x).CompareTo((DateOnly)y));
        }

        if (type == typeof(DateTime) || type == typeof(DateTimeOffset))
        {
            return Comparer<object>.Create((x, y) => Utc(x).CompareTo(Utc(y)));
        }

        if (compareText && type == typeof(string) && (Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType) == typeof(string)
            && !property.IsSalesforceReference())
        {
            if (!property.IsSalesforcePicklist())
            {
                return Comparer<object>.Create((x, y) => SalesforceCollation.Compare((string)x, (string)y));
            }

            if (property.GetSalesforcePicklistValues() is { } values)
            {
                var order = new SalesforcePicklistOrder(values);
                return Comparer<object>.Create((x, y) => order.Compare((string)x, (string)y));
            }
        }

        return null;
    }

    internal static DateTime Utc(object value)
        => value switch
        {
            DateTimeOffset offset => offset.UtcDateTime,
            DateTime { Kind: DateTimeKind.Local } local => local.ToUniversalTime(),
            DateTime dateTime => DateTime.SpecifyKind(dateTime, DateTimeKind.Utc),
            _ => throw new InvalidOperationException($"A date/time was expected, not '{value}'.")
        };
}
