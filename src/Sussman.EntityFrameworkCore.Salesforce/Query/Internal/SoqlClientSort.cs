using System.Collections;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Sussman.EntityFrameworkCore.Salesforce.Query.Expressions.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;

namespace Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

/// <summary>
/// Rows sorted on the client after SOQL read them, stably as LINQ sorts: groups by their sums
/// (<see cref="SalesforceClientSortedEnumerable{T}"/>), and rows by a <c>field ?? fallback</c> whose fallback may sort
/// anywhere among the field's values (<see cref="SoqlOrdering.Fallback"/>). The rows' keys are the values of the orderings
/// up to the last one sorted on the client: the first <see cref="Runs"/> are orderings SOQL sorted (before the first
/// client one), which only split the rows into runs of rows they tie (adjacent, as SOQL sorted them); each run is sorted
/// by the other keys. The orderings after the last client one are sent as SOQL's <c>ORDER BY</c> (the client ones and
/// those between them too, which the client sorts again), so rows tied on every key stay in their order, as LINQ's
/// stable sort keeps them: a row whose field is null and one whose value is the fallback tie, and are in the following
/// orderings' order.
/// </summary>
public sealed class SoqlClientSort(int runs, IReadOnlyList<(IComparer<object?> Comparer, bool Ascending)> keys)
{
    /// <summary>How many of the keys (the first) only tell runs of tied rows apart.</summary>
    public int Runs { get; } = runs;

    /// <summary>Each key's comparer and direction.</summary>
    public IReadOnlyList<(IComparer<object?> Comparer, bool Ascending)> Keys { get; } = keys;

    /// <summary>The values in their order: each run of tied rows (by the first <see cref="Runs"/> keys) sorted by the others.</summary>
    public List<T> Sort<T>(IReadOnlyList<SalesforceSortedRow<T>> rows)
    {
        var sorted = new List<T>(rows.Count);
        var comparer = Comparer<object?[]>.Create((x, y) =>
        {
            for (var i = Runs; i < Keys.Count; i++)
            {
                var comparison = Keys[i].Comparer.Compare(x[i], y[i]);
                if (comparison != 0)
                {
                    return Keys[i].Ascending ? comparison : -comparison;
                }
            }

            return 0;
        });

        var start = 0;
        for (var end = 1; end <= rows.Count; end++)
        {
            if (end < rows.Count && Enumerable.Range(0, Runs).All(i => Keys[i].Comparer.Compare(rows[start].Keys[i], rows[end].Keys[i]) == 0))
            {
                continue;
            }

            sorted.AddRange(rows.Skip(start).Take(end - start).OrderBy(r => r.Keys, comparer).Select(r => r.Value));
            start = end;
        }

        return sorted;
    }

    /// <summary>
    /// Whether the client can sort the rows of <paramref name="soql"/> by its orderings: a query of records (not counted,
    /// aggregated, grouped, a search or a FromSoql query) whose rows nothing pages or computes from after the ordering.
    /// </summary>
    public static bool SortsOnClient(SoqlExpression soql)
        => soql is { ClientOperation: null, IsRaw: false, IsCount: false, IsAggregate: false, IsSearch: false, Limit: null, Offset: null, ClientRowLimit: null, GroupByModifier: null, GroupBy.Count: 0 };

    /// <summary>
    /// Why the client can't sort <paramref name="orderings"/> as their client orderings need (see <see cref="SoqlClientSort"/>), or
    /// null: each client ordering's field must be one it compares (<see cref="KeyComparer"/>), the orderings before the
    /// first one fields whose ties it tells (<see cref="TieComparer"/>), and those between client ones fields it sorts as
    /// Salesforce does (<see cref="SoqlClientOrdering.Blocker"/>).
    /// </summary>
    public static string? Blocker(IReadOnlyList<SoqlOrdering> orderings, bool compareText)
    {
        var first = orderings.ToList().FindIndex(o => o.Fallback != null);
        var last = orderings.ToList().FindLastIndex(o => o.Fallback != null);
        for (var i = 0; i <= last; i++)
        {
            var ordering = orderings[i];
            var problem = ordering.Fallback != null ? KeyProblem(ordering.Field, compareText)
                : i < first ? TieComparer(ordering.Field, compareText) == null
                    ? $"the ordering before it, by '{ordering.Field.Name}', is one whose ties the client can't tell as Salesforce does (whole numbers, "
                      + "fractional numbers, checkboxes, dates, date/times, times and Ids; text and listed string picklists with CompareTextOnClient())"
                    : null
                : SoqlClientOrdering.ValueComparer(ordering.Field, compareText) == null
                    ? $"the ordering between client-sorted ones, by '{ordering.Field.Name}', is one the client can't sort as Salesforce does (whole numbers, "
                      + "dates and date/times; text and listed string picklists with CompareTextOnClient())"
                    : null;
            if (problem != null)
            {
                return problem;
            }
        }

        return null;
    }

    /// <summary>The sort of the orderings through the last client one (<see cref="Blocker"/> found nothing in the way).</summary>
    public static SoqlClientSort Create(IReadOnlyList<SoqlOrdering> orderings, bool compareText)
    {
        var first = orderings.ToList().FindIndex(o => o.Fallback != null);
        var last = orderings.ToList().FindLastIndex(o => o.Fallback != null);
        var keys = new List<(IComparer<object?>, bool)>();
        for (var i = 0; i <= last; i++)
        {
            var ordering = orderings[i];
            var comparer = ordering.Fallback != null ? KeyComparer(ordering.Field, compareText)
                : i < first ? TieComparer(ordering.Field, compareText)
                : SoqlClientOrdering.ValueComparer(ordering.Field, compareText);
            keys.Add((WithNulls(comparer ?? throw new InvalidOperationException($"'{ordering.Field.Name}' isn't sorted on the client."), ordering.NullsHigh),
                ordering.IsAscending));
        }

        return new SoqlClientSort(first, keys);
    }

    /// <summary>
    /// Groups ordered by their sums (<see cref="SalesforceClientSortedEnumerable{T}"/>): text as Salesforce orders it
    /// (<see cref="SalesforceCollation"/>), the same on every machine (not by the current culture), other values by their own order.
    /// </summary>
    public static SoqlClientSort OfSums(IEnumerable<bool> ascending)
        => new(0, ascending.Select(a => ((IComparer<object?>)Comparer<object?>.Create((x, y) => x is string left && y is string right
            ? SalesforceCollation.Compare(left, right)
            : Comparer.Default.Compare(x, y)), a)).ToList());

    /// <summary>
    /// Whether <paramref name="value"/>, a <c>??</c>'s fallback, sorts below every value <paramref name="field"/> can hold
    /// (false), above them (true), or may sort among them (null): the empty text below any text (Salesforce saves blank
    /// text as null, checked in an org); numbers of 19 digits or more, 10^18 and beyond (Salesforce's number, currency and percent fields
    /// hold at most 18 digits, so <c>decimal.MinValue</c>, <c>long.MaxValue</c>, <c>double.MaxValue</c>, an infinity); dates and
    /// date/times before the year 1700 or after 4000 (<c>DateTime.MinValue</c>, <c>DateOnly.MaxValue</c>), outside the
    /// range Salesforce saves. Not for a field with a value converter.
    /// </summary>
    public static bool? IsBeyondValues(SoqlField field, object value)
    {
        if (field.Property?.GetTypeMapping().Converter != null)
        {
            return null;
        }

        const decimal Digits18 = 1_000_000_000_000_000_000m;
        return value switch
        {
            "" => false,
            decimal d => d <= -Digits18 ? false : d >= Digits18 ? true : null,
            long l => l <= -(long)Digits18 ? false : l >= (long)Digits18 ? true : null,
            ulong u => u >= (ulong)Digits18 ? true : null,
            // A value just under 10^18 read as a double may round to 10^18 itself: only beyond it.
            double x => x < -1e18 ? false : x > 1e18 ? true : null,
            float f => f < -1e18f ? false : f > 1e18f ? true : null,
            DateOnly date => date.Year < 1700 ? false : date.Year > 4000 ? true : null,
            DateTime or DateTimeOffset => SoqlClientOrdering.Utc(value).Year is var year && year < 1700 ? false : year > 4000 ? true : null,
            _ => null
        };
    }

    /// <summary>A fallback as a message shows it: a constant's value, a query parameter's name.</summary>
    public static string Describe(System.Linq.Expressions.Expression fallback)
        => fallback switch
        {
            System.Linq.Expressions.ConstantExpression { Value: string text } => $"\"{text}\"",
            System.Linq.Expressions.ConstantExpression { Value: var value } => DescribeValue(value),
            Microsoft.EntityFrameworkCore.Query.QueryParameterExpression parameter => "@" + parameter.Name,
            _ => fallback.ToString()
        };

    /// <summary>A fallback's value as a message shows it (dates as <c>yyyy-MM-dd</c>).</summary>
    public static string DescribeValue(object? value)
        => value switch
        {
            null => "null",
            string text => $"\"{text}\"",
            DateOnly date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            DateTime dateTime => dateTime.ToString("o", CultureInfo.InvariantCulture),
            DateTimeOffset offset => offset.ToString("o", CultureInfo.InvariantCulture),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""
        };

    // A null as the lowest value (as LINQ sorts it, and as the provider sends its orderings), or the highest (NullsHigh).
    internal static IComparer<object?> WithNulls(IComparer<object> comparer, bool nullsHigh)
        => Comparer<object?>.Create((x, y) => x == null || y == null
            ? x == null ? y == null ? 0 : nullsHigh ? 1 : -1 : nullsHigh ? -1 : 1
            : comparer.Compare(x, y));

    /// <summary>Why the client can't compare <c>field ?? fallback</c> as LINQ does, or null.</summary>
    public static string? KeyProblem(SoqlField field, bool compareText)
    {
        if (KeyComparer(field, compareText) != null)
        {
            return null;
        }

        var type = Nullable.GetUnderlyingType(field.ProviderClrType) ?? field.ProviderClrType;
        return field.Property?.GetTypeMapping().Converter != null || field.Property?.ClrType.IsEnum == true || Nullable.GetUnderlyingType(field.Property?.ClrType ?? typeof(object))?.IsEnum == true
            ? $"'{field.Name}' has a value converter (or is an enum), whose values the client doesn't compare"
            : type == typeof(string) && field.Property?.IsSalesforceReference() == true
                ? $"'{field.Name}' is an Id, whose order wasn't checked against Salesforce's"
                : type == typeof(string) && !compareText
                    ? $"'{field.Name}' is text, which the client sorts as Salesforce does only with CompareTextOnClient() (its collation was checked in an en_US org)"
                    : type == typeof(string) && field.Property?.IsSalesforcePicklist() == true
                        ? $"'{field.Name}' is a picklist whose values the model doesn't list (IsSalesforcePicklist(\"A\", \"B\", ...)), so their order isn't known"
                        : $"'{field.Name}' isn't a value the client compares (a field of the queried object or a parent, of a number, checkbox, date, date/time, time or text)";
    }

    /// <summary>
    /// How the values of <c>field ?? fallback</c> are compared as LINQ compares them: numbers, checkboxes, dates and times
    /// by their own order, date/times as instants, and with <paramref name="compareText"/> text as Salesforce orders it
    /// (<see cref="SalesforceCollation"/>) and string picklists whose values the model lists in their order. Not Ids,
    /// enums or values with a converter. Null for others.
    /// </summary>
    internal static IComparer<object>? KeyComparer(SoqlField field, bool compareText)
    {
        if (field is not { IsPlainField: true, Arguments: null, PolymorphicType: null, RecordTypes: null, Function: null, IsAggregate: false, Property: { } property }
            || property.GetTypeMapping().Converter != null
            || (Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType).IsEnum)
        {
            return null;
        }

        var type = Nullable.GetUnderlyingType(field.ProviderClrType) ?? field.ProviderClrType;
        if (type == typeof(string))
        {
            if (property.IsSalesforceReference() || !compareText)
            {
                return null;
            }

            if (!property.IsSalesforcePicklist())
            {
                return Comparer<object>.Create((x, y) => SalesforceCollation.Compare((string)x, (string)y));
            }

            return property.GetSalesforcePicklistValues() is { } values
                ? new PicklistComparer(new SalesforcePicklistOrder(values))
                : null;
        }

        if (type == typeof(DateTime) || type == typeof(DateTimeOffset))
        {
            return Comparer<object>.Create((x, y) => SoqlClientOrdering.Utc(x).CompareTo(SoqlClientOrdering.Utc(y)));
        }

        return IsComparableValue(type) ? Comparer<object>.Create((x, y) => Comparer.Default.Compare(x, y)) : null;
    }

    /// <summary>
    /// How ties of an ordering SOQL sorts are told (a comparison of 0): as the client sorts it
    /// (<see cref="SoqlClientOrdering.ValueComparer"/>), or by the values' equality for numbers, checkboxes, times and Ids (an
    /// 18-character Id differs from another in more than case). Null for others.
    /// </summary>
    private static IComparer<object>? TieComparer(SoqlField field, bool compareText)
    {
        if (SoqlClientOrdering.ValueComparer(field, compareText) is { } comparer)
        {
            return comparer;
        }

        if (field is not { IsPlainField: true, Arguments: null, PolymorphicType: null, RecordTypes: null, Function: null, IsAggregate: false, Property: { } property }
            || property.GetTypeMapping().Converter != null
            || (Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType).IsEnum)
        {
            return null;
        }

        var type = Nullable.GetUnderlyingType(field.ProviderClrType) ?? field.ProviderClrType;
        return (type == typeof(string) && property.IsSalesforceReference()) || IsComparableValue(type)
            ? Comparer<object>.Create((x, y) => Equals(x, y) ? 0 : 1)
            : null;
    }

    private static bool IsComparableValue(Type type)
        => type.IsPrimitive && type != typeof(char) && type != typeof(IntPtr) && type != typeof(UIntPtr)
           || type == typeof(decimal) || type == typeof(DateOnly) || type == typeof(TimeOnly) || type == typeof(TimeSpan);

    private sealed class PicklistComparer(SalesforcePicklistOrder order) : IComparer<object>
    {
        public int Compare(object? x, object? y) => order.Compare((string)x!, (string)y!);
    }
}
