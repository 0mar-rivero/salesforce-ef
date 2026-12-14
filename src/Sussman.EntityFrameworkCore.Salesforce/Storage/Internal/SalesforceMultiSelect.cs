using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;

/// <summary>
/// Multi-select picklist values: Salesforce stores the selected values as one string separated by semicolons
/// (<c>Golf;Tennis</c>). They map to a collection of strings (<c>string[]</c>, <c>List&lt;string&gt;</c>,
/// <c>HashSet&lt;string&gt;</c> or an interface they implement) or to a <c>[Flags]</c> enum.
/// </summary>
public static class SalesforceMultiSelect
{
    private static readonly ConcurrentDictionary<Type, ValueComparer> Comparers = new();

    /// <summary>Whether a property of this CLR type maps to a multi-select picklist.</summary>
    public static bool IsMultiSelect(Type type)
        => IsStringCollection(type) || IsFlagsEnum(type);

    /// <summary>A <c>[Flags]</c> enum (or a nullable one).</summary>
    public static bool IsFlagsEnum(Type type)
        => (Nullable.GetUnderlyingType(type) ?? type) is { IsEnum: true } enumType && enumType.IsDefined(typeof(FlagsAttribute), false);

    /// <summary>A collection of strings this provider can read a multi-select picklist into.</summary>
    public static bool IsStringCollection(Type type)
    {
        if (type == typeof(string[]) || type == typeof(List<string>) || type == typeof(HashSet<string>))
        {
            return true;
        }

        if (!type.IsInterface || !type.IsGenericType || type.GetGenericArguments()[0] != typeof(string))
        {
            return false;
        }

        var definition = type.GetGenericTypeDefinition();
        return definition == typeof(IEnumerable<>) || definition == typeof(ICollection<>) || definition == typeof(IList<>)
               || definition == typeof(IReadOnlyCollection<>) || definition == typeof(IReadOnlyList<>)
               || definition == typeof(ISet<>) || definition == typeof(IReadOnlySet<>);
    }

    /// <summary>The stored value: the selected values separated by semicolons, or <c>null</c> for none.</summary>
    public static string? Join(IEnumerable<string?> values)
    {
        var selected = values.Where(v => !string.IsNullOrEmpty(v)).ToList();
        foreach (var value in selected)
        {
            if (value!.Contains(';'))
            {
                throw new InvalidOperationException(
                    $"The multi-select picklist value '{value}' contains a semicolon, which Salesforce uses to separate values.");
            }
        }

        return selected.Count == 0 ? null : string.Join(";", selected);
    }

    /// <summary>The selected values of a stored value (<c>null</c> for none), as a collection of the given type.</summary>
    public static object Split(string? value, Type collectionType)
        => Create(collectionType, string.IsNullOrEmpty(value) ? [] : value.Split(';'));

    /// <summary>A collection of the given type holding the values.</summary>
    public static object Create(Type collectionType, IEnumerable<string> values)
    {
        if (collectionType == typeof(string[]))
        {
            return values.ToArray();
        }

        if (collectionType == typeof(HashSet<string>)
            || (collectionType.IsGenericType && collectionType.GetGenericTypeDefinition() is var definition
                && (definition == typeof(ISet<>) || definition == typeof(IReadOnlySet<>))))
        {
            return values.ToHashSet();
        }

        return values.ToList();
    }

    /// <summary>Compares string collections by their values (in order), and snapshots them as copies.</summary>
    public static ValueComparer ComparerFor(Type collectionType)
        => Comparers.GetOrAdd(collectionType, static type =>
            (ValueComparer)typeof(SalesforceMultiSelect).GetMethod(nameof(CreateComparer), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .MakeGenericMethod(type)
                .Invoke(null, null)!);

    private static ValueComparer<T> CreateComparer<T>()
        where T : class, IEnumerable<string>
        => new(
            (a, b) => a == null ? b == null : b != null && a.SequenceEqual(b),
            v => v.Aggregate(0, (hash, item) => HashCode.Combine(hash, item)),
            v => (T)Create(typeof(T), v));
}
