using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations.Schema;
using System.Reflection;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Sussman.EntityFrameworkCore.Salesforce.Metadata.Internal;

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
            : new SalesforcePolymorphicProperty(property, ForeignKeyName(property), value, constructors);
    }

    /// <summary>
    /// The foreign key property's name: from <c>[ForeignKey]</c> on the lookup (<c>[ForeignKey(nameof(ParentRecordId))]</c>) or on
    /// the foreign key (<c>[ForeignKey(nameof(Parent))]</c>), else the lookup's name plus <c>Id</c> (<c>What</c> → <c>WhatId</c>).
    /// </summary>
    private static string ForeignKeyName(PropertyInfo property)
    {
        var lookup = $"{property.ReflectedType?.Name}.{property.Name}";

        // Properties marked [ForeignKey("What")], declared on the entity type or any of its base types (private ones too).
        var pointing = new List<string>();
        for (var type = property.ReflectedType; type != null && type != typeof(object); type = type.BaseType)
        {
            pointing.AddRange(type.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(p => p.Name != property.Name && p.GetCustomAttribute<ForeignKeyAttribute>()?.Name.Trim() == property.Name)
                .Select(p => p.Name)
                .Where(name => !pointing.Contains(name)));
        }

        if (pointing.Count > 1)
        {
            throw new InvalidOperationException(
                $"Several properties ({string.Join(", ", pointing)}) are marked [ForeignKey(\"{property.Name}\")] for the polymorphic lookup "
                + $"'{lookup}'; mark the one holding the parent's Id.");
        }

        if (property.GetCustomAttribute<ForeignKeyAttribute>() is { } attribute)
        {
            var name = attribute.Name.Trim();
            if (name.Contains(',', StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"[ForeignKey(\"{attribute.Name}\")] on the polymorphic lookup '{lookup}' names several properties; a lookup's foreign key is one "
                    + "string property holding the parent's Id.");
            }

            return pointing is [var other] && other != name
                ? throw new InvalidOperationException(
                    $"The polymorphic lookup '{lookup}' is marked [ForeignKey(\"{name}\")], but '{other}' is marked [ForeignKey(\"{property.Name}\")]; "
                    + "keep the one that names the property holding the parent's Id.")
                : name;
        }

        return pointing is [var foreignKey] ? foreignKey : property.Name + "Id";
    }
}
