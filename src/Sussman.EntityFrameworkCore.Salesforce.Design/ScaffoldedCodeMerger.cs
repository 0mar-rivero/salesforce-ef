using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sussman.EntityFrameworkCore.Salesforce.Design;

/// <summary>
/// Merges regenerated code into a generated file that was edited since: what the new code has and the file doesn't
/// (types, members, enum values, a new entity's configuration, and configuration of the members added) is added, and
/// everything in the file is kept as it is, edits included. Nothing is removed: members the new code no longer has are
/// reported instead.
/// </summary>
internal static partial class ScaffoldedCodeMerger
{
    /// <summary>A merge: the merged code, what was added, and what the file has that the new code doesn't.</summary>
    internal sealed record Result(string Content, IReadOnlyList<string> Added, IReadOnlyList<string> NotRegenerated);

    /// <summary>
    /// Merges <paramref name="generated"/> into <paramref name="existing"/>; null when either doesn't parse (the file is then
    /// kept as it is).
    /// </summary>
    /// <param name="declaredElsewhere">
    /// The types declared in the directory's other files, with their members (<see cref="Declarations"/>): a member moved to
    /// a partial class there isn't added back.
    /// </param>
    public static Result? Merge(string existing, string generated, IReadOnlyDictionary<string, IReadOnlySet<string>> declaredElsewhere)
    {
        var existingRoot = Parse(existing);
        var generatedRoot = Parse(generated);
        if (existingRoot == null || generatedRoot == null)
        {
            return null;
        }

        var merge = new Merger(existing, DetectNewLine(existing), declaredElsewhere);
        var existingTypes = TopLevelTypes(existingRoot).ToList();
        var anchor = existingTypes.LastOrDefault();
        foreach (var type in TopLevelTypes(generatedRoot))
        {
            if (existingTypes.FirstOrDefault(t => TypeKey(t) == TypeKey(type)) is { } counterpart)
            {
                merge.Types(counterpart, type, Name(type));
                anchor = counterpart;
            }
            else if (!declaredElsewhere.ContainsKey(Name(type)))
            {
                // A new type (an enum or union of a new field): after its predecessor, or at the end of the file.
                merge.Insert(anchor?.FullSpan.End ?? existing.Length, (anchor == null ? merge.NewLine : "") + Block(type.ToFullString(), merge.NewLine));
                merge.Added.Add(Name(type));
            }
        }

        return new Result(merge.Apply(), merge.Added, merge.NotRegenerated);
    }

    /// <summary>The types a file declares (by name), each with its members' identities; nothing for a file that doesn't parse.</summary>
    public static IReadOnlyDictionary<string, IReadOnlySet<string>> Declarations(string code)
        => Parse(code) is not { } root
            ? new Dictionary<string, IReadOnlySet<string>>()
            : root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>()
                .GroupBy(t => t.Identifier.ValueText)
                .ToDictionary(
                    g => g.Key,
                    g => (IReadOnlySet<string>)g.SelectMany(t => t is TypeDeclarationSyntax type ? type.Members.Select(MemberKey).OfType<string>() : [])
                        .ToHashSet(StringComparer.Ordinal));

    private static CompilationUnitSyntax? Parse(string code)
    {
        var tree = CSharpSyntaxTree.ParseText(code, new CSharpParseOptions(LanguageVersion.Preview, preprocessorSymbols: ["NET11_0_OR_GREATER"]));
        return tree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error) ? null : tree.GetCompilationUnitRoot();
    }

    private static string DetectNewLine(string code) => code.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

    /// <summary>The types declared in a file (in its namespace, file-scoped or not).</summary>
    private static IEnumerable<BaseTypeDeclarationSyntax> TopLevelTypes(CompilationUnitSyntax root)
        => root.Members.SelectMany(m => m is BaseNamespaceDeclarationSyntax ns ? ns.Members : [m]).OfType<BaseTypeDeclarationSyntax>();

    private static string Name(BaseTypeDeclarationSyntax type) => type.Identifier.ValueText;

    private static string TypeKey(BaseTypeDeclarationSyntax type)
        => type.Identifier.ValueText + (type is TypeDeclarationSyntax { TypeParameterList: { } parameters } ? "`" + parameters.Parameters.Count : "");

    /// <summary>A member's identity: its name, and a method's or constructor's parameter types (overloads differ).</summary>
    private static string? MemberKey(MemberDeclarationSyntax member)
        => member switch
        {
            PropertyDeclarationSyntax p => "P:" + p.Identifier.ValueText,
            FieldDeclarationSyntax f => "F:" + string.Join(",", f.Declaration.Variables.Select(v => v.Identifier.ValueText)),
            EventFieldDeclarationSyntax e => "E:" + string.Join(",", e.Declaration.Variables.Select(v => v.Identifier.ValueText)),
            EventDeclarationSyntax e => "E:" + e.Identifier.ValueText,
            MethodDeclarationSyntax m => "M:" + m.Identifier.ValueText + Parameters(m.ParameterList),
            ConstructorDeclarationSyntax c => "C:" + Parameters(c.ParameterList),
            OperatorDeclarationSyntax o => "O:" + o.OperatorToken.ValueText + Parameters(o.ParameterList),
            ConversionOperatorDeclarationSyntax c => "X:" + c.ImplicitOrExplicitKeyword.ValueText + c.Type + Parameters(c.ParameterList),
            IndexerDeclarationSyntax i => "I:" + i.ParameterList.Parameters.Select(p => p.Type?.ToString()).Aggregate("", (a, b) => a + "," + b),
            BaseTypeDeclarationSyntax t => "T:" + TypeKey(t),
            _ => null
        };

    /// <summary>A member EF Core would map: a field, or a property with a setter.</summary>
    private static bool IsMapped(MemberDeclarationSyntax member)
        => member is FieldDeclarationSyntax
           || member is PropertyDeclarationSyntax { AccessorList: { } accessors } && accessors.Accessors.Any(a => a.Keyword.ValueText is "set" or "init");

    private static string Parameters(ParameterListSyntax list) => "(" + string.Join(",", list.Parameters.Select(p => Compact(p.Type?.ToString() ?? ""))) + ")";

    private static string Compact(string code) => WhitespacePattern().Replace(code, "");

    private static string MemberLabel(string type, MemberDeclarationSyntax member)
        => member switch
        {
            PropertyDeclarationSyntax p => $"{type}.{p.Identifier.ValueText}",
            FieldDeclarationSyntax f => $"{type}.{string.Join(", ", f.Declaration.Variables.Select(v => v.Identifier.ValueText))}",
            MethodDeclarationSyntax m => $"{type}.{m.Identifier.ValueText}()",
            ConstructorDeclarationSyntax => $"{type} constructor",
            BaseTypeDeclarationSyntax t => $"{type}.{t.Identifier.ValueText}",
            _ => $"{type} member"
        };

    /// <summary>Code to insert as lines: ends with a line break.</summary>
    private static string Block(string code, string newLine)
        => code.EndsWith('\n') ? code : code + newLine;

    /// <summary>A statement's identity in <c>OnModelCreating</c>: <c>Entity&lt;T&gt;(b =&gt; ...)</c>, or its call chain.</summary>
    private static string StatementKey(StatementSyntax statement)
    {
        if (statement is ExpressionStatementSyntax { Expression: InvocationExpressionSyntax invocation })
        {
            // modelBuilder.Entity<Foo>(b => { ... }) and modelBuilder.Entity<Foo>().HasSalesforceRecordType("Bar"): by the
            // entity and the methods called, not their arguments (which an edit may change).
            var calls = new List<string>();
            ExpressionSyntax? current = invocation;
            while (current is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access } call)
            {
                calls.Insert(0, access.Name is GenericNameSyntax generic
                    ? generic.Identifier.ValueText + "<" + Compact(generic.TypeArgumentList.Arguments.ToString()) + ">" + (call.ArgumentList.Arguments.Count > 0 ? "(b)" : "()")
                    : access.Name.Identifier.ValueText);
                current = access.Expression;
            }

            if (calls.Count > 0)
            {
                return Compact(current?.ToString() ?? "") + "." + string.Join(".", calls);
            }
        }

        return Compact(statement.ToString());
    }

    /// <summary>The entity of a <c>modelBuilder.Entity&lt;T&gt;(b =&gt; { ... })</c> statement, and the lambda's block.</summary>
    private static (string Entity, BlockSyntax Body)? EntityBlock(StatementSyntax statement)
        => statement is ExpressionStatementSyntax
            {
                Expression: InvocationExpressionSyntax
                {
                    Expression: MemberAccessExpressionSyntax { Name: GenericNameSyntax { Identifier.ValueText: "Entity" } generic },
                    ArgumentList.Arguments: [{ Expression: LambdaExpressionSyntax { Body: BlockSyntax body } }]
                }
            }
            ? (generic.TypeArgumentList.Arguments.ToString().Split('.').Last().Trim(), body)
            : null;

    // b.Property(e => e.Rating)..., b.HasOne(e => e.Owner)..., b.ComplexProperty(e => e.BillingAddress, ...): what is
    // configured (Property, HasOne, ...) of which member.
    [GeneratedRegex(@"^\s*\w+\.(?<method>\w+)\(\s*\w+\s*=>\s*\w+\.(?<member>\w+)")]
    private static partial Regex ConfiguredMemberPattern();

    // A [Flags] value's bit: 1L << 3.
    [GeneratedRegex(@"<<\s*(?<bit>\d+)")]
    private static partial Regex FlagBitPattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespacePattern();

    private sealed class Merger(string text, string newLine, IReadOnlyDictionary<string, IReadOnlySet<string>> declaredElsewhere)
    {
        private readonly List<(int Position, int Length, int Order, string Text)> _insertions = [];

        public string NewLine { get; } = newLine;
        public List<string> Added { get; } = [];
        public List<string> NotRegenerated { get; } = [];

        public void Insert(int position, string code) => _insertions.Add((position, 0, _insertions.Count, code));

        /// <summary>Replaces the text at <paramref name="span"/> (which no insertion falls inside) with <paramref name="code"/>.</summary>
        public void Replace(Microsoft.CodeAnalysis.Text.TextSpan span, string code) => _insertions.Add((span.Start, span.Length, _insertions.Count, code));

        public string Apply()
        {
            var builder = new StringBuilder(text);
            foreach (var (position, length, _, code) in _insertions.OrderByDescending(i => i.Position).ThenByDescending(i => i.Order))
            {
                builder.Remove(position, length).Insert(position, Normalize(code));
            }

            return builder.ToString();
        }

        // The file's line breaks for inserted code.
        private string Normalize(string code) => code.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", NewLine, StringComparison.Ordinal);

        public void Types(BaseTypeDeclarationSyntax existing, BaseTypeDeclarationSyntax generated, string label)
        {
            switch (existing, generated)
            {
                case (EnumDeclarationSyntax existingEnum, EnumDeclarationSyntax generatedEnum):
                    EnumMembers(existingEnum, generatedEnum, label);
                    break;
                case (TypeDeclarationSyntax existingType, TypeDeclarationSyntax generatedType):
                    Members(existingType, generatedType, label);
                    break;
            }
        }

        private void Members(TypeDeclarationSyntax existing, TypeDeclarationSyntax generated, string label)
        {
            if (existing.OpenBraceToken.IsMissing)
            {
                return;
            }

            var existingByKey = existing.Members.Select(m => (Key: MemberKey(m), Member: m)).Where(m => m.Key != null)
                .GroupBy(m => m.Key!).ToDictionary(g => g.Key, g => g.First().Member);
            var generatedKeys = generated.Members.Select(MemberKey).OfType<string>().ToHashSet();
            var elsewhere = declaredElsewhere.GetValueOrDefault(existing.Identifier.ValueText) ?? new HashSet<string>();

            // Each new member goes after the existing counterpart of the generated member before it.
            var anchor = existing.OpenBraceToken.FullSpan.End;
            foreach (var member in generated.Members)
            {
                if (MemberKey(member) is not { } key)
                {
                    continue;
                }

                if (existingByKey.TryGetValue(key, out var counterpart))
                {
                    anchor = counterpart.FullSpan.End;
                    switch (counterpart, member)
                    {
                        case (BaseTypeDeclarationSyntax existingNested, BaseTypeDeclarationSyntax generatedNested):
                            Types(existingNested, generatedNested, $"{label}.{Name(generatedNested)}");
                            break;
                        case (MethodDeclarationSyntax { Identifier.ValueText: "OnModelCreating", Body: { } existingBody },
                            MethodDeclarationSyntax { Body: { } generatedBody }):
                            Configuration(existingBody, generatedBody);
                            break;
                        case (PropertyDeclarationSyntax existingProperty, PropertyDeclarationSyntax generatedProperty):
                            PicklistValues(existingProperty.AttributeLists, generatedProperty.AttributeLists, $"{label}.{existingProperty.Identifier.ValueText}");
                            break;
                    }

                    continue;
                }

                // Moved to another file (a partial class of the user's): not added back.
                if (elsewhere.Contains(key))
                {
                    continue;
                }

                Insert(anchor, Block(member.ToFullString(), NewLine));
                Added.Add(MemberLabel(label, member));
            }

            // Mapped members only (settable properties, fields): computed ones are the file's own code.
            NotRegenerated.AddRange(existing.Members
                .Where(m => MemberKey(m) is { } key && !generatedKeys.Contains(key) && IsMapped(m))
                .Select(m => MemberLabel(label, m)));
        }

        private void EnumMembers(EnumDeclarationSyntax existing, EnumDeclarationSyntax generated, string label)
        {
            var names = existing.Members.Select(m => m.Identifier.ValueText).ToHashSet(StringComparer.Ordinal);
            var missing = generated.Members.Where(m => !names.Contains(m.Identifier.ValueText)).ToList();
            if (missing.Count == 0 || existing.OpenBraceToken.IsMissing)
            {
                return;
            }

            // A [Flags] enum's values are bits numbered by position: a new one gets the next bit the enum doesn't use, as the
            // generated one may be an existing value's (when the org removed or reordered values).
            var isFlags = existing.AttributeLists.SelectMany(l => l.Attributes)
                .Any(a => a.Name.ToString().Split('.').Last() is "Flags" or "FlagsAttribute");
            var nextBit = existing.Members
                .Select(m => m.EqualsValue != null && FlagBitPattern().Match(m.EqualsValue.Value.ToString()) is { Success: true } bit ? int.Parse(bit.Groups["bit"].Value) : -1)
                .DefaultIfEmpty(-1).Max() + 1;
            string Value(EnumMemberDeclarationSyntax member)
            {
                var full = member.ToFullString();
                if (!isFlags || member.EqualsValue?.Value is not { } value || !FlagBitPattern().IsMatch(value.ToString()))
                {
                    return full;
                }

                var start = value.Span.Start - member.FullSpan.Start;
                return full[..start] + "1L << " + nextBit++ + full[(start + value.Span.Length)..];
            }

            // After the last value, which then needs a comma.
            var code = string.Concat(missing.Select(m => Block(Value(m).TrimEnd() + ",", NewLine)));
            if (existing.Members.Count == 0)
            {
                Insert(existing.OpenBraceToken.FullSpan.End, code);
            }
            else if (existing.Members.SeparatorCount == existing.Members.Count)
            {
                Insert(existing.Members.GetSeparator(existing.Members.Count - 1).FullSpan.End, code);
            }
            else
            {
                Insert(existing.Members.Last().Span.End, "," + NewLine + code.TrimEnd('\r', '\n'));
            }

            Added.AddRange(missing.Select(m => $"{label}.{m.Identifier.ValueText}"));
        }

        /// <summary>
        /// <c>OnModelCreating</c>: a new entity's configuration (or record type) is added; an existing entity's block gets the
        /// lines for what it doesn't configure yet (a member's Property, HasOne, ...), and keeps its own lines as they are.
        /// </summary>
        private void Configuration(BlockSyntax existing, BlockSyntax generated)
        {
            var existingByKey = existing.Statements.GroupBy(StatementKey).ToDictionary(g => g.Key, g => g.First());

            // OnModelCreatingPartial(modelBuilder) stays last: new statements go before it.
            var partialCall = existing.Statements.LastOrDefault(s => s.ToString().StartsWith("OnModelCreatingPartial(", StringComparison.Ordinal));
            var anchor = existing.OpenBraceToken.FullSpan.End;
            foreach (var statement in generated.Statements)
            {
                var key = StatementKey(statement);
                if (existingByKey.TryGetValue(key, out var counterpart))
                {
                    anchor = counterpart.FullSpan.End;
                    if (EntityBlock(counterpart) is { } existingBlock && EntityBlock(statement) is { } generatedBlock)
                    {
                        EntityLines(existingBlock.Body, generatedBlock.Body, generatedBlock.Entity);
                    }

                    continue;
                }

                var position = partialCall != null && anchor > partialCall.FullSpan.Start ? partialCall.FullSpan.Start : anchor;
                Insert(position, Block(statement.ToFullString(), NewLine));
                Added.Add(EntityBlock(statement) is { } block ? $"{block.Entity} configuration" : "configuration: " + Compact(statement.ToString()));
            }
        }

        private void EntityLines(BlockSyntax existing, BlockSyntax generated, string entity)
        {
            // What each line configures: a generated line for something the block already configures (perhaps edited) isn't added.
            static string? Configures(StatementSyntax statement)
                => ConfiguredMemberPattern().Match(statement.ToString()) is { Success: true } match
                    ? match.Groups["method"].Value + ":" + match.Groups["member"].Value
                    : null;

            var configured = existing.Statements.Select(Configures).OfType<string>().ToHashSet(StringComparer.Ordinal);
            // Every line configuring a member (b.Property(e => e.Rating).HasSalesforceFieldName(...); then
            // b.Property(e => e.Rating).IsSalesforcePicklist(...);): the picklist's values are merged into the one with the marker.
            var existingByWhat = existing.Statements.Select(s => (What: Configures(s), Statement: s)).Where(s => s.What != null)
                .GroupBy(s => s.What!, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Select(s => s.Statement).ToList(), StringComparer.Ordinal);
            foreach (var statement in generated.Statements)
            {
                if (Configures(statement) is not { } what || ConfiguredMemberPattern().Match(statement.ToString()) is not { Success: true } match)
                {
                    continue;
                }

                if (configured.Add(what))
                {
                    Insert(existing.CloseBraceToken.FullSpan.Start, Block(statement.ToFullString(), NewLine));
                    Added.Add($"{entity}.{match.Groups["member"].Value} configuration");
                }
                else if (existingByWhat.TryGetValue(what, out var counterparts)
                         && counterparts.FirstOrDefault(c => Marker(c) != null) is { } counterpart)
                {
                    PicklistValues(counterpart, statement, $"{entity}.{match.Groups["member"].Value}");
                }
            }
        }

        /// <summary>
        /// A string picklist's values (<c>[SalesforcePicklist("A", ...)]</c> or <c>.IsSalesforcePicklist("A", ...)</c>): the
        /// existing marker gets the generated values in the field's order, which is the order they sort in (unlike an enum's
        /// members, whose values must stay, nothing depends on their positions), followed by the values it lists that the
        /// org's active ones don't have (an inactive value, one you added), in their order. A marker without values gets them
        /// all. A marker the file doesn't have, or one with other arguments (<c>false</c>, an array), is left alone.
        /// </summary>
        private void PicklistValues(SyntaxNode existing, SyntaxNode generated, string label)
            => PicklistValues(Marker(existing), Marker(generated), label);

        private void PicklistValues(SyntaxList<AttributeListSyntax> existing, SyntaxList<AttributeListSyntax> generated, string label)
            => PicklistValues(existing.Select(Marker).FirstOrDefault(m => m != null), generated.Select(Marker).FirstOrDefault(m => m != null), label);

        private void PicklistValues(
            (SyntaxNode Node, IReadOnlyList<ExpressionSyntax> Arguments, SyntaxToken? CloseParen)? existing,
            (SyntaxNode Node, IReadOnlyList<ExpressionSyntax> Arguments, SyntaxToken? CloseParen)? generated, string label)
        {
            if (existing is not { } file || generated is not { Arguments.Count: > 0 } regenerated
                || !file.Arguments.All(IsString) || !regenerated.Arguments.All(IsString))
            {
                return;
            }

            static bool IsString(ExpressionSyntax argument) => argument is LiteralExpressionSyntax { RawKind: (int)SyntaxKind.StringLiteralExpression };
            static string Value(ExpressionSyntax argument) => ((LiteralExpressionSyntax)argument).Token.ValueText;

            // Matched ignoring case, as Salesforce matches picklist values; a value the file lists keeps its spelling.
            var listed = file.Arguments.GroupBy(Value, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var orgValues = regenerated.Arguments.Select(Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var merged = regenerated.Arguments.Select(a => listed.TryGetValue(Value(a), out var kept) ? kept : a)
                .Concat(file.Arguments.Where(a => !orgValues.Contains(Value(a))))
                .ToList();
            var missing = regenerated.Arguments.Where(a => !listed.ContainsKey(Value(a))).ToList();
            if (merged.Select(a => a.ToString()).SequenceEqual(file.Arguments.Select(a => a.ToString()), StringComparer.Ordinal))
            {
                return;
            }

            var values = string.Join(", ", merged.Select(m => m.ToString()));
            if (file.CloseParen is not { } closeParen)
            {
                Insert(file.Node.Span.End, "(" + values + ")"); // [SalesforcePicklist]
            }
            else if (file.Arguments.Count == 0)
            {
                Insert(closeParen.SpanStart, values);
            }
            else
            {
                Replace(Microsoft.CodeAnalysis.Text.TextSpan.FromBounds(file.Arguments[0].SpanStart, file.Arguments[^1].Span.End), values);
            }

            Added.AddRange(missing.Select(m => $"{label} picklist value {m}"));
            if (missing.Count == 0 || file.Arguments.Count > 0
                && !merged.Where(a => listed.ContainsKey(Value(a))).Select(Value).SequenceEqual(file.Arguments.Select(Value)))
            {
                Added.Add($"{label} picklist values in the field's order");
            }
        }

        // [SalesforcePicklist(...)] in an attribute list, or .IsSalesforcePicklist(...) in a statement: its arguments.
        private static (SyntaxNode Node, IReadOnlyList<ExpressionSyntax> Arguments, SyntaxToken? CloseParen)? Marker(SyntaxNode node)
        {
            if (node.DescendantNodesAndSelf().OfType<AttributeSyntax>()
                    .FirstOrDefault(a => a.Name.ToString().Split('.').Last() is "SalesforcePicklist" or "SalesforcePicklistAttribute") is { } attribute)
            {
                return (attribute, attribute.ArgumentList?.Arguments.Select(a => a.Expression).ToList() ?? [], attribute.ArgumentList?.CloseParenToken);
            }

            return node.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()
                    .FirstOrDefault(i => i.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "IsSalesforcePicklist" }) is { } call
                ? (call, call.ArgumentList.Arguments.Select(a => a.Expression).ToList(), call.ArgumentList.CloseParenToken)
                : null;
        }
    }
}
