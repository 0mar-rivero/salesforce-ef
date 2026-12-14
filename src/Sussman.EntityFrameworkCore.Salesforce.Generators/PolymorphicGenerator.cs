using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sussman.EntityFrameworkCore.Salesforce.Generators;

/// <summary>
/// Writes the members of a <c>[SalesforcePolymorphic(typeof(A), typeof(B))] partial struct</c>: the <c>Value</c>
/// property, a constructor and an implicit conversion per allowed type, and <c>[Union]</c> when the target framework has
/// it (C# 15 unions on .NET 11). Members the struct already declares are left to it.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class PolymorphicGenerator : IIncrementalGenerator
{
    private const string AttributeName = "Sussman.EntityFrameworkCore.Salesforce.SalesforcePolymorphicAttribute";
    private const string UnionAttributeName = "System.Runtime.CompilerServices.UnionAttribute";

    internal static readonly DiagnosticDescriptor NotPartial = new(
        "SFEF001", "Polymorphic struct must be partial",
        "'{0}' lacks members of a polymorphic lookup struct ({1}): declare it partial (with its containing types) to generate them",
        "Sussman.EntityFrameworkCore.Salesforce", DiagnosticSeverity.Error, isEnabledByDefault: true);

    internal static readonly DiagnosticDescriptor InvalidType = new(
        "SFEF002", "Polymorphic lookup type must be an entity class",
        "'{0}' can't be a type of polymorphic lookup '{1}': use entity classes (not static, abstract or framework types), each once",
        "Sussman.EntityFrameworkCore.Salesforce", DiagnosticSeverity.Error, isEnabledByDefault: true);

    internal static readonly DiagnosticDescriptor Generic = new(
        "SFEF003", "Polymorphic struct can't be generic",
        "'{0}' can't be generic or nested in a generic type ('{1}'): declare a polymorphic lookup's struct for its concrete types",
        "Sussman.EntityFrameworkCore.Salesforce", DiagnosticSeverity.Error, isEnabledByDefault: true);

    internal static readonly DiagnosticDescriptor NoTypes = new(
        "SFEF004", "Polymorphic lookup needs its types",
        "[SalesforcePolymorphic] on '{0}' lists no types: name the entity classes the lookup can point to",
        "Sussman.EntityFrameworkCore.Salesforce", DiagnosticSeverity.Error, isEnabledByDefault: true);

    internal static readonly DiagnosticDescriptor ValueNotUsable = new(
        "SFEF005", "Polymorphic struct's Value can't be generated or set",
        "'{0}' declares a member named Value that the generated constructors can't assign: make it a public get-only auto-property (or remove it), or write the constructors",
        "Sussman.EntityFrameworkCore.Salesforce", DiagnosticSeverity.Error, isEnabledByDefault: true);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var structs = context.SyntaxProvider.ForAttributeWithMetadataName(
            AttributeName,
            static (node, _) => node is StructDeclarationSyntax || node.IsKind(SyntaxKind.RecordStructDeclaration),
            static (ctx, _) => Plan((INamedTypeSymbol)ctx.TargetSymbol, (TypeDeclarationSyntax)ctx.TargetNode, ctx.SemanticModel.Compilation));

        context.RegisterSourceOutput(structs, static (spc, plan) =>
        {
            foreach (var diagnostic in plan.Diagnostics)
            {
                spc.ReportDiagnostic(diagnostic.ToDiagnostic());
            }

            if (plan.Source is { } source)
            {
                spc.AddSource(plan.HintName, source);
            }
        });
    }

    /// <summary>What to generate for one struct: plain strings, so the pipeline caches by value.</summary>
    private sealed record StructPlan(string HintName, string? Source, EquatableArray<DiagnosticInfo> Diagnostics);

    private static StructPlan Fail(string hintName, DiagnosticInfo diagnostic) => new(hintName, null, new[] { diagnostic });

    private static StructPlan Plan(INamedTypeSymbol type, TypeDeclarationSyntax syntax, Compilation compilation)
    {
        var hintName = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).Replace("global::", "").Replace("@", "").Replace('<', '_').Replace('>', '_') + ".Polymorphic.g.cs";
        var location = LocationInfo.From(syntax.Identifier.GetLocation());

        // Generic itself, or nested in a generic type: its cases must be concrete entity types.
        for (var current = type; current != null; current = current.ContainingType)
        {
            if (current.TypeParameters.Length > 0)
            {
                return Fail(hintName, new DiagnosticInfo(Generic, location, type.Name, current.Name));
            }
        }

        var attribute = type.GetAttributes().First(a => a.AttributeClass?.ToDisplayString() == AttributeName);
        var targets = attribute.ConstructorArguments
            .SelectMany(a => a.Kind == TypedConstantKind.Array ? a.Values : [a])
            .Select(v => v.Value as ITypeSymbol)
            .ToList();
        if (targets.Count == 0)
        {
            return Fail(hintName, new DiagnosticInfo(NoTypes, location, type.Name));
        }

        // Entity classes: instantiable (not static or abstract), and not a framework base type.
        var diagnostics = targets
            .Select((t, i) => (Type: t, Index: i))
            .Where(t => t.Type is not INamedTypeSymbol { TypeKind: TypeKind.Class, IsStatic: false, IsAbstract: false, SpecialType: SpecialType.None }
                        || targets.Take(t.Index).Contains(t.Type, SymbolEqualityComparer.Default))
            .Select(t => new DiagnosticInfo(InvalidType, location, t.Type?.ToDisplayString() ?? "null", type.Name))
            .ToList();
        if (diagnostics.Count > 0)
        {
            return new StructPlan(hintName, null, new EquatableArray<DiagnosticInfo>(diagnostics.ToImmutableArray()));
        }

        var names = targets.Select(t => t!.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)).ToList();
        var members = type.GetMembers();

        // Only what the provider can use: public instance members.
        bool HasConstructor(ITypeSymbol target)
            => type.InstanceConstructors.Any(c => !c.IsImplicitlyDeclared && c.DeclaredAccessibility == Accessibility.Public
                                                  && c.Parameters.Length == 1 && SymbolEqualityComparer.Default.Equals(c.Parameters[0].Type, target));
        bool HasConversion(ITypeSymbol target)
            => members.OfType<IMethodSymbol>().Any(m => m.MethodKind == MethodKind.Conversion && m.Parameters.Length == 1
                                                        && SymbolEqualityComparer.Default.Equals(m.Parameters[0].Type, target));

        var valueProperty = members.OfType<IPropertySymbol>()
            .FirstOrDefault(p => p.Name == "Value" && !p.IsStatic && p.DeclaredAccessibility == Accessibility.Public && p.GetMethod != null);
        var valueTaken = members.Any(m => m.Name == "Value");
        var missingConstructors = targets.Where(t => !HasConstructor(t!)).ToList();

        // What the provider needs (Value, a constructor per type); conversions are a convenience.
        var required = (valueProperty == null ? new[] { "a public Value property" } : new string[0])
            .Concat(missingConstructors.Select(t => $"a public constructor taking {t!.Name}"))
            .ToList();

        // A hand-written struct that isn't partial is used as it is, as long as it has what the provider needs.
        if (!IsPartial(type))
        {
            return new StructPlan(hintName, null, required.Count == 0
                ? EquatableArray<DiagnosticInfo>.Empty
                : new[] { new DiagnosticInfo(NotPartial, location, type.Name, string.Join(", ", required)) });
        }

        // Value is generated only where the name is free; constructors assign it, so it must be assignable.
        if (valueProperty == null && valueTaken)
        {
            return Fail(hintName, new DiagnosticInfo(ValueNotUsable, location, type.Name));
        }

        if (valueProperty != null && missingConstructors.Count > 0 && !IsAssignableInConstructor(valueProperty))
        {
            return Fail(hintName, new DiagnosticInfo(ValueNotUsable, location, type.Name));
        }

        // C# 15 unions (.NET 11) for exhaustive switches: when the language has them, and the struct's one-argument
        // constructors are exactly its types (any other would become a case of the union).
        var languageVersion = (int)((CSharpParseOptions)syntax.SyntaxTree.Options).LanguageVersion;
        var needsUnion = compilation.GetTypeByMetadataName(UnionAttributeName) != null
                         && (languageVersion >= 1500 || languageVersion == (int)LanguageVersion.Preview)
                         && !type.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == UnionAttributeName)
                         && type.InstanceConstructors.Where(c => !c.IsImplicitlyDeclared && c.Parameters.Length == 1)
                             .All(c => targets.Contains(c.Parameters[0].Type, SymbolEqualityComparer.Default));

        if (valueProperty != null && missingConstructors.Count == 0 && targets.All(t => HasConversion(t!)) && !needsUnion)
        {
            return new StructPlan(hintName, null, EquatableArray<DiagnosticInfo>.Empty);
        }

        var builder = new StringBuilder()
            .AppendLine("// <auto-generated/>")
            .AppendLine("#nullable enable")
            .AppendLine();
        if (!type.ContainingNamespace.IsGlobalNamespace)
        {
            builder.AppendLine($"namespace {type.ContainingNamespace.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).Replace("global::", "")};").AppendLine();
        }

        var containers = new Stack<INamedTypeSymbol>();
        for (var container = type.ContainingType; container != null; container = container.ContainingType)
        {
            containers.Push(container);
        }

        var indent = "";
        foreach (var container in containers)
        {
            builder.AppendLine($"{indent}partial {Keyword(container)} {Escape(container.Name)}").AppendLine($"{indent}{{");
            indent += "    ";
        }

        if (needsUnion)
        {
            builder.AppendLine($"{indent}[global::{UnionAttributeName.Substring(0, UnionAttributeName.Length - "Attribute".Length)}]");
        }

        var name = Escape(type.Name);
        builder.AppendLine($"{indent}{(type.IsReadOnly ? "readonly " : "")}partial {Keyword(type)} {name}").AppendLine($"{indent}{{");
        if (valueProperty == null)
        {
            builder.AppendLine($"{indent}    /// <summary>The record: {string.Join(", ", targets.Select(t => t!.Name))}, or none.</summary>")
                .AppendLine($"{indent}    public object? Value {{ get; }}").AppendLine();
        }

        for (var i = 0; i < targets.Count; i++)
        {
            if (!HasConstructor(targets[i]!))
            {
                builder.AppendLine($"{indent}    public {name}({names[i]} value) => Value = value;");
            }
        }

        for (var i = 0; i < targets.Count; i++)
        {
            if (!HasConversion(targets[i]!))
            {
                builder.AppendLine($"{indent}    public static implicit operator {name}({names[i]} value) => new(value);");
            }
        }

        builder.AppendLine($"{indent}}}");
        while (indent.Length > 0)
        {
            indent = indent.Substring(4);
            builder.AppendLine($"{indent}}}");
        }

        return new StructPlan(hintName, builder.ToString(), EquatableArray<DiagnosticInfo>.Empty);
    }

    /// <summary>A get-only auto-property or one with a setter: constructors can assign it.</summary>
    private static bool IsAssignableInConstructor(IPropertySymbol property)
        => property.SetMethod != null
           || property.ContainingType.GetMembers().OfType<IFieldSymbol>().Any(f => SymbolEqualityComparer.Default.Equals(f.AssociatedSymbol, property));

    /// <summary>An identifier as C# source: keywords get an @.</summary>
    private static string Escape(string name)
        => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None || SyntaxFacts.GetContextualKeywordKind(name) is SyntaxKind.RecordKeyword
            ? "@" + name
            : name;

    /// <summary>Whether every declaration of the struct and of its containing types is partial.</summary>
    private static bool IsPartial(INamedTypeSymbol type)
    {
        for (var current = type; current != null; current = current.ContainingType)
        {
            if (!current.DeclaringSyntaxReferences
                    .Select(r => r.GetSyntax())
                    .OfType<TypeDeclarationSyntax>()
                    .All(d => d.Modifiers.Any(SyntaxKind.PartialKeyword)))
            {
                return false;
            }
        }

        return true;
    }

    private static string Keyword(INamedTypeSymbol type)
        => type.IsRecord
            ? type.TypeKind == TypeKind.Struct ? "record struct" : "record"
            : type.TypeKind switch { TypeKind.Struct => "struct", TypeKind.Interface => "interface", _ => "class" };
}

/// <summary>A diagnostic as values (locations and symbols aren't cacheable).</summary>
internal sealed record DiagnosticInfo(DiagnosticDescriptor Descriptor, LocationInfo? Location, string Argument0, string? Argument1 = null)
{
    public Diagnostic ToDiagnostic()
        => Diagnostic.Create(Descriptor, Location?.ToLocation(), Argument1 == null ? [Argument0] : [Argument0, Argument1]);
}

internal sealed record LocationInfo(string FilePath, Microsoft.CodeAnalysis.Text.TextSpan Span, Microsoft.CodeAnalysis.Text.LinePositionSpan LineSpan)
{
    public static LocationInfo? From(Location location)
        => location.SourceTree == null ? null : new LocationInfo(location.SourceTree.FilePath, location.SourceSpan, location.GetLineSpan().Span);

    public Location ToLocation() => Location.Create(FilePath, Span, LineSpan);
}

/// <summary>An immutable array compared by its items, for the incremental pipeline.</summary>
internal readonly struct EquatableArray<T>(ImmutableArray<T> items) : System.IEquatable<EquatableArray<T>>, System.Collections.Generic.IEnumerable<T>
    where T : System.IEquatable<T>
{
    public static readonly EquatableArray<T> Empty = new(ImmutableArray<T>.Empty);

    private ImmutableArray<T> Items => items.IsDefault ? ImmutableArray<T>.Empty : items;

    public bool Equals(EquatableArray<T> other) => Items.SequenceEqual(other.Items);

    public override bool Equals(object? obj) => obj is EquatableArray<T> other && Equals(other);

    public override int GetHashCode() => Items.Aggregate(17, (hash, item) => (hash * 31) + (item?.GetHashCode() ?? 0));

    public System.Collections.Generic.IEnumerator<T> GetEnumerator() => ((System.Collections.Generic.IEnumerable<T>)Items).GetEnumerator();

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

    public static implicit operator EquatableArray<T>(T[] items) => new(items.ToImmutableArray());
}
