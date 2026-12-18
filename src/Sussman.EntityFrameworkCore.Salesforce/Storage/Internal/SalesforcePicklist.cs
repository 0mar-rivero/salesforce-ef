using System.Collections.Concurrent;
using System.Numerics;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;

/// <summary>
/// Maps enum members to Salesforce picklist values, in both directions. A member's value is the name from
/// <see cref="JsonStringEnumMemberNameAttribute"/> or <see cref="EnumMemberAttribute"/>, if present, and otherwise
/// the member name. For example, <c>[JsonStringEnumMemberName("Closed Won")] ClosedWon</c>.
/// </summary>
/// <remarks>
/// A <c>[Flags]</c> enum maps to a multi-select picklist: each single-bit member is a value, and a combination is
/// stored as its values separated by semicolons (<c>Golf;Tennis</c>). No flags (<c>0</c>) is stored as blank.
/// </remarks>
public static class SalesforcePicklist
{
    private static readonly ConcurrentDictionary<Type, Map> Maps = new();

    /// <summary>The picklist value written to Salesforce for an enum member.</summary>
    public static string ToValue(Enum value)
        => ToStoreValue(value) ?? "";

    /// <summary>
    /// The value written to Salesforce: the picklist value, or for a <c>[Flags]</c> enum the selected values separated
    /// by semicolons (<c>null</c> when none is set).
    /// </summary>
    public static string? ToStoreValue(Enum value)
    {
        var map = GetMap(value.GetType());
        if (!map.IsFlags)
        {
            return map.ToValue.TryGetValue(value, out var name) ? name : value.ToString();
        }

        var bits = ToBits(value);
        var remaining = bits;
        var selected = new List<string>();
        foreach (var (flag, name) in map.Flags)
        {
            if ((bits & flag) == flag)
            {
                selected.Add(name);
                remaining &= ~flag;
            }
        }

        return remaining != 0
            ? throw new InvalidOperationException(
                $"The value {value} of the [Flags] enum '{value.GetType().Name}' has bits that aren't a member with a single "
                + "bit, so it can't be written to a multi-select picklist.")
            : SalesforceMultiSelect.Join(selected);
    }

    /// <summary>The picklist values of an enum (for a [Flags] enum, its single-bit members'), in declaration order.</summary>
    public static IReadOnlyList<string> Values(Type enumType)
    {
        var map = GetMap(enumType);
        return map.IsFlags ? map.Flags.Select(f => f.Name).ToList() : map.ToValue.Values.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>The enum member for a picklist value read from Salesforce (matched case-insensitively).</summary>
    public static object FromValue(Type enumType, string value)
    {
        var map = GetMap(enumType);
        if (!map.IsFlags)
        {
            return Lookup(map, enumType, value);
        }

        // Multi-select: OR the selected values' flags.
        ulong bits = 0;
        foreach (var part in value.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            bits |= ToBits((Enum)Lookup(map, enumType, part));
        }

        return Enum.ToObject(enumType, bits);
    }

    /// <summary>The enum member for a picklist value, or null when none matches (or for a [Flags] enum).</summary>
    public static object? TryFromValue(Type enumType, string value)
    {
        var map = GetMap(enumType);
        return !map.IsFlags && map.FromValue.TryGetValue(value, out var member) ? member : null;
    }


    private static object Lookup(Map map, Type enumType, string value)
        => map.FromValue.TryGetValue(value, out var member)
            ? member
            : throw new InvalidOperationException(
                $"The picklist value '{value}' doesn't match any member of enum '{enumType.Name}'. Add a member with that "
                + $"name, mark one with [JsonStringEnumMemberName(\"{value}\")], or map the field to a string property.");

    private static ulong ToBits(Enum value)
        => Type.GetTypeCode(value.GetType()) is TypeCode.SByte or TypeCode.Int16 or TypeCode.Int32 or TypeCode.Int64
            ? unchecked((ulong)Convert.ToInt64(value))
            : Convert.ToUInt64(value);

    private static Map GetMap(Type enumType)
        => Maps.GetOrAdd(enumType, static type =>
        {
            var toValue = new Dictionary<object, string>();
            var fromValue = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            var isFlags = type.IsDefined(typeof(FlagsAttribute), false);
            var flags = new List<(ulong, string)>();

            foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Static))
            {
                var name = field.GetCustomAttribute<JsonStringEnumMemberNameAttribute>()?.Name
                           ?? field.GetCustomAttribute<EnumMemberAttribute>()?.Value
                           ?? field.Name;
                var member = field.GetValue(null)!;
                var bits = ToBits((Enum)member);

                // A [Flags] enum's values are its single-bit members; None (0) and combinations (All = A | B) aren't values.
                if (isFlags && !BitOperations.IsPow2(bits))
                {
                    continue;
                }

                toValue[member] = name;
                fromValue.TryAdd(name, member);
                if (isFlags)
                {
                    flags.Add((bits, name));
                }
            }

            return new Map(toValue, fromValue, isFlags, flags.OrderBy(f => f.Item1).ToList());
        });

    private sealed record Map(
        Dictionary<object, string> ToValue,
        Dictionary<string, object> FromValue,
        bool IsFlags,
        IReadOnlyList<(ulong Bits, string Name)> Flags);
}

/// <summary>
/// The order of a <c>string</c> picklist whose values the model lists (<c>IsSalesforcePicklist("Hot", "Warm", "Cold")</c>),
/// as Salesforce sorts it (checked in an org): the listed values in their order, matched as SOQL's <c>=</c> matches text
/// (<see cref="Query.Internal.SalesforceCaseMapping"/>, so a value equal to a listed one sorts as that one), then the
/// values the list doesn't have, as Salesforce orders text (<see cref="Query.Internal.SalesforceCollation"/>); a null
/// first. Descending is the reverse (Salesforce puts values its picklist doesn't have first descending, after a null
/// unless NULLS LAST).
/// </summary>
public sealed class SalesforcePicklistOrder : IComparer<string?>
{
    private readonly Dictionary<string, int> _positions = new(Query.Internal.SalesforceCaseMapping.Comparer);

    /// <summary>The order of <paramref name="values"/>, the picklist's values in the field's order.</summary>
    public SalesforcePicklistOrder(IEnumerable<string> values)
    {
        foreach (var value in values)
        {
            _positions.TryAdd(value, _positions.Count);
        }
    }

    /// <summary>A value's position in the list, or null when the list doesn't have it.</summary>
    public int? Position(string value) => _positions.TryGetValue(value, out var position) ? position : null;

    /// <inheritdoc />
    public int Compare(string? x, string? y)
    {
        if (x == null || y == null)
        {
            return x == null ? y == null ? 0 : -1 : 1;
        }

        return (Position(x), Position(y)) switch
        {
            ({ } l, { } r) => l.CompareTo(r),
            (not null, null) => -1,
            (null, not null) => 1,
            _ => Query.Internal.SalesforceCollation.Compare(x, y)
        };
    }
}
