using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Salesforce.EntityFrameworkCore.Metadata.Internal;

/// <summary>
/// A polymorphic lookup property of an entity (e.g. <c>Task.What</c>): its union type, the foreign key property that
/// holds the parent's Id (<c>WhatId</c>), and the entity types it can point to.
/// </summary>
public sealed class SalesforcePolymorphicProperty
{
    public const string AnnotationName = "Salesforce:PolymorphicProperties";

    private readonly PropertyInfo _value;
    private readonly Dictionary<Type, ConstructorInfo> _constructors;

    private SalesforcePolymorphicProperty(PropertyInfo property, string foreignKeyPropertyName, PropertyInfo value,
        Dictionary<Type, ConstructorInfo> constructors)
    {
        Property = property;
        ForeignKeyPropertyName = foreignKeyPropertyName;
        _value = value;
        _constructors = constructors;
    }

    /// <summary>The entity property of the union type, e.g. <c>What</c>.</summary>
    public PropertyInfo Property { get; }

    /// <summary>The string property holding the parent's Id, e.g. <c>WhatId</c>.</summary>
    public string ForeignKeyPropertyName { get; }

    /// <summary>The entity types the lookup can point to.</summary>
    public IReadOnlyCollection<Type> Types => _constructors.Keys;

    /// <summary>The parent record held by the union (its <c>Value</c>), or null.</summary>
    public object? GetValue(object entity) => _value.GetValue(Property.GetValue(entity));

    /// <summary>Sets the union property to hold <paramref name="value"/> (or to its default for null).</summary>
    public void SetValue(object entity, object? value)
    {
        var union = value == null
            ? Activator.CreateInstance(Property.PropertyType)
            : _constructors.FirstOrDefault(c => c.Key.IsInstanceOfType(value)).Value?.Invoke([value])
              ?? throw new InvalidOperationException(
                  $"'{value.GetType().Name}' can't be stored in '{Property.DeclaringType?.Name}.{Property.Name}' ({Property.PropertyType.Name}).");
        Property.SetValue(entity, union);
    }

    private static readonly ConcurrentDictionary<Type, IReadOnlyList<SalesforcePolymorphicProperty>> Cache = new();

    /// <summary>The polymorphic lookup properties declared on a CLR entity type.</summary>
    public static IReadOnlyList<SalesforcePolymorphicProperty> FindAll(Type entityClrType)
        => Cache.GetOrAdd(entityClrType, static type => type
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p is { CanRead: true, CanWrite: true } && p.GetIndexParameters().Length == 0)
            .Select(Create)
            .OfType<SalesforcePolymorphicProperty>()
            .ToList());

    /// <summary>
    /// The polymorphic lookup properties mapped on an entity type or inherited from its base types (named by the model
    /// convention). Cached per entity type of a finalized model.
    /// </summary>
    public static IReadOnlyList<SalesforcePolymorphicProperty> For(IReadOnlyEntityType entityType)
        => entityType is IEntityType runtime
            ? runtime.GetOrAddRuntimeAnnotationValue(RuntimeAnnotationName, static type => Resolve(type!), runtime)
            : Resolve(entityType);

    private const string RuntimeAnnotationName = "Salesforce:PolymorphicPropertiesResolved";

    private static IReadOnlyList<SalesforcePolymorphicProperty> Resolve(IReadOnlyEntityType entityType)
    {
        var names = entityType.GetAllBaseTypesInclusive()
            .SelectMany(t => t.FindAnnotation(AnnotationName)?.Value as IEnumerable<string> ?? [])
            .ToHashSet(StringComparer.Ordinal);
        return names.Count == 0 ? [] : FindAll(entityType.ClrType).Where(p => names.Contains(p.Property.Name)).ToList();
    }

    /// <summary>Whether a type is a polymorphic lookup union: [SalesforcePolymorphic], or a C# 15 union.</summary>
    public static bool IsUnionType(Type type)
        => type.GetCustomAttribute<SalesforcePolymorphicAttribute>() != null
           || type.GetCustomAttributes().Any(a => a.GetType().FullName == "System.Runtime.CompilerServices.UnionAttribute");

    private static SalesforcePolymorphicProperty? Create(PropertyInfo property)
    {
        var type = property.PropertyType;
        if (!IsUnionType(type) || type.GetProperty("Value", BindingFlags.Public | BindingFlags.Instance) is not { } value)
        {
            return null;
        }

        // A struct is never null: "no parent" is its default value, which the provider can create.
        if (!type.IsValueType)
        {
            throw new InvalidOperationException(
                $"The polymorphic lookup '{property.DeclaringType?.Name}.{property.Name}' is of class type '{type.Name}'; it must be a struct "
                + "(a [SalesforcePolymorphic] struct, or a C# 15 union).");
        }

        // The allowed types: from the attribute, or a union's one-parameter constructors.
        var declared = type.GetCustomAttribute<SalesforcePolymorphicAttribute>()?.Types;
        var constructors = type.GetConstructors()
            .Where(c => c.GetParameters() is [{ ParameterType.IsClass: true }])
            .ToDictionary(c => c.GetParameters()[0].ParameterType);
        if (declared != null)
        {
            var missing = declared.Where(t => !constructors.ContainsKey(t)).ToList();
            if (missing.Count > 0)
            {
                throw new InvalidOperationException(
                    $"'{type.Name}' is marked [SalesforcePolymorphic] for {string.Join(", ", missing.Select(t => t.Name))}, but has no public "
                    + "constructor taking that type. Add one per allowed type.");
            }

            constructors = constructors.Where(c => declared.Contains(c.Key)).ToDictionary();
        }

        return constructors.Count == 0
            ? null
            : new SalesforcePolymorphicProperty(property, property.Name + "Id", value, constructors);
    }
}
