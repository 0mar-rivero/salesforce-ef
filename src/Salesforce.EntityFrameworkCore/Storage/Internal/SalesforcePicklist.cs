using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace Salesforce.EntityFrameworkCore.Storage.Internal;

/// <summary>
/// Maps enum members to Salesforce picklist values, in both directions. A member's value is the name from
/// <see cref="JsonStringEnumMemberNameAttribute"/> or <see cref="EnumMemberAttribute"/>, if present, and otherwise
/// the member name. For example, <c>[JsonStringEnumMemberName("Closed Won")] ClosedWon</c>.
/// </summary>
public static class SalesforcePicklist
{
    private static readonly ConcurrentDictionary<Type, Map> Maps = new();

    /// <summary>The picklist value written to Salesforce for an enum member.</summary>
    public static string ToValue(Enum value)
        => GetMap(value.GetType()).ToValue.TryGetValue(value, out var name) ? name : value.ToString();

    /// <summary>The enum member for a picklist value read from Salesforce (matched case-insensitively).</summary>
    public static object FromValue(Type enumType, string value)
        => GetMap(enumType).FromValue.TryGetValue(value, out var member)
            ? member
            : throw new InvalidOperationException(
                $"The picklist value '{value}' doesn't match any member of enum '{enumType.Name}'. Add a member with that "
                + $"name, mark one with [JsonStringEnumMemberName(\"{value}\")], or map the field to a string property.");

    private static Map GetMap(Type enumType)
        => Maps.GetOrAdd(enumType, static type =>
        {
            var toValue = new Dictionary<object, string>();
            var fromValue = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

            foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Static))
            {
                var name = field.GetCustomAttribute<JsonStringEnumMemberNameAttribute>()?.Name
                           ?? field.GetCustomAttribute<EnumMemberAttribute>()?.Value
                           ?? field.Name;
                var member = field.GetValue(null)!;

                toValue[member] = name;
                fromValue.TryAdd(name, member);
            }

            return new Map(toValue, fromValue);
        });

    private sealed record Map(Dictionary<object, string> ToValue, Dictionary<string, object> FromValue);
}
