using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Salesforce.EntityFrameworkCore.Generators;

/// <summary>
/// Writes the members of a <c>[SalesforcePolymorphic(typeof(A), typeof(B))] partial struct</c>: the <c>Value</c>
/// property, a constructor and an implicit conversion per allowed type, and <c>[Union]</c> when the target framework has
/// it (C# 15 unions on .NET 11). Members the struct already declares are left to it.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class PolymorphicGenerator : IIncrementalGenerator
{
    private const string AttributeName = "Salesforce.EntityFrameworkCore.SalesforcePolymorphicAttribute";
    private const string UnionAttributeName = "System.Runtime.CompilerServices.UnionAttribute";

    internal static readonly DiagnosticDescriptor NotPartial = new(
        "SFEF001", "Polymorphic struct must be partial",
        "'{0}' lacks members of a polymorphic lookup struct ({1}): declare it partial (with its containing types) to generate them",
        "Salesforce.EntityFrameworkCore", DiagnosticSeverity.Error, isEnabledByDefault: true);

    internal static readonly DiagnosticDescriptor InvalidType = new(
        "SFEF002", "Polymorphic lookup type must be an entity class",
        "'{0}' can't be a type of polymorphic lookup '{1}': use entity classes, each once",
        "Salesforce.EntityFrameworkCore", DiagnosticSeverity.Error, isEnabledByDefault: true);

    internal static readonly DiagnosticDescriptor Generic = new(
        "SFEF003", "Polymorphic struct can't be generic",
        "'{0}' can't be generic: declare a polymorphic lookup's struct for its concrete types",
        "Salesforce.EntityFrameworkCore", DiagnosticSeverity.Error, isEnabledByDefault: true);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var structs = context.SyntaxProvider.ForAttributeWithMetadataName(
            AttributeName,
            static (node, _) => node is StructDeclarationSyntax,
            static (ctx, _) => Plan((INamedTypeSymbol)ctx.TargetSymbol, (StructDeclarationSyntax)ctx.TargetNode, ctx.SemanticModel.Compilation));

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

    private static StructPlan Plan(INamedTypeSymbol type, StructDeclarationSyntax syntax, Compilation compilation)
    {
        var hintName = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).Replace("global::", "").Replace('<', '_').Replace('>', '_') + ".Polymorphic.g.cs";
        var location = LocationInfo.From(syntax.Identifier.GetLocation());

        if (type.IsGenericType)
        {
            return new StructPlan(hintName, null, new[] { new DiagnosticInfo(Generic, location, type.Name) });
        }

        var attribute = type.GetAttributes().First(a => a.AttributeClass?.ToDisplayString() == AttributeName);
        var targets = attribute.ConstructorArguments
            .SelectMany(a => a.Kind == TypedConstantKind.Array ? a.Values : [a])
            .Select(v => v.Value as ITypeSymbol)
            .ToList();
        var diagnostics = targets
            .Select((t, i) => (Type: t, Index: i))
            .Where(t => t.Type is not INamedTypeSymbol { TypeKind: TypeKind.Class, IsAbstract: false or true }
                        || targets.Take(t.Index).Contains(t.Type, SymbolEqualityComparer.Default))
            .Select(t => new DiagnosticInfo(InvalidType, location, t.Type?.ToDisplayString() ?? "null", type.Name))
            .ToList();
        if (diagnostics.Count > 0 || targets.Count == 0)
        {
            return new StructPlan(hintName, null, new EquatableArray<DiagnosticInfo>(diagnostics.ToImmutableArray()));
        }

        var names = targets.Select(t => t!.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)).ToList();
        var members = type.GetMembers();
        bool HasConstructor(ITypeSymbol target)
            => type.InstanceConstructors.Any(c => !c.IsImplicitlyDeclared && c.Parameters.Length == 1
                                                  && SymbolEqualityComparer.Default.Equals(c.Parameters[0].Type, target));
        bool HasConversion(ITypeSymbol target)
            => members.OfType<IMethodSymbol>().Any(m => m.MethodKind == MethodKind.Conversion && m.Parameters.Length == 1
                                                        && SymbolEqualityComparer.Default.Equals(m.Parameters[0].Type, target));

        var needsValue = !members.Any(m => m.Name == "Value");
        var needsUnion = compilation.GetTypeByMetadataName(UnionAttributeName) != null
                         && !type.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == UnionAttributeName);
        // What the provider needs (Value, a constructor per type); conversions are a convenience.
        var required = (needsValue ? new[] { "Value" } : new string[0])
            .Concat(targets.Where(t => !HasConstructor(t!)).Select(t => $"a constructor taking {t!.Name}"))
            .ToList();
        var anyMissing = required.Count > 0 || targets.Any(t => !HasConversion(t!)) || needsUnion;

        // A hand-written struct that isn't partial is used as it is, as long as it has what the provider needs.
        if (!IsPartial(type))
        {
            return new StructPlan(hintName, null, required.Count == 0
                ? EquatableArray<DiagnosticInfo>.Empty
                : new[] { new DiagnosticInfo(NotPartial, location, type.Name, string.Join(", ", required)) });
        }

        if (!anyMissing)
        {
            return new StructPlan(hintName, null, EquatableArray<DiagnosticInfo>.Empty);
        }

        var builder = new StringBuilder()
            .AppendLine("// <auto-generated/>")
            .AppendLine("#nullable enable")
            .AppendLine();
        if (!type.ContainingNamespace.IsGlobalNamespace)
        {
            builder.AppendLine($"namespace {type.ContainingNamespace.ToDisplayString()};").AppendLine();
        }

        var containers = new Stack<INamedTypeSymbol>();
        for (var container = type.ContainingType; container != null; container = container.ContainingType)
        {
            containers.Push(container);
        }

        var indent = "";
        foreach (var container in containers)
        {
            builder.AppendLine($"{indent}partial {Keyword(container)} {container.Name}").AppendLine($"{indent}{{");
            indent += "    ";
        }

        // C# 15 unions (.NET 11): the struct becomes a union of its types, for exhaustive switches.
        if (needsUnion)
        {
            builder.AppendLine($"{indent}[global::{UnionAttributeName.Substring(0, UnionAttributeName.Length - "Attribute".Length)}]");
        }

        builder.AppendLine($"{indent}{(type.IsReadOnly ? "readonly " : "")}partial struct {type.Name}").AppendLine($"{indent}{{");
        if (needsValue)
        {
            builder.AppendLine($"{indent}    /// <summary>The record: {string.Join(", ", targets.Select(t => t!.Name))}, or none.</summary>")
                .AppendLine($"{indent}    public object? Value {{ get; }}").AppendLine();
        }

        for (var i = 0; i < targets.Count; i++)
        {
            if (!HasConstructor(targets[i]!))
            {
                builder.AppendLine($"{indent}    public {type.Name}({names[i]} value) => Value = value;");
            }
        }

        for (var i = 0; i < targets.Count; i++)
        {
            if (!HasConversion(targets[i]!))
            {
                builder.AppendLine($"{indent}    public static implicit operator {type.Name}({names[i]} value) => new(value);");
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
