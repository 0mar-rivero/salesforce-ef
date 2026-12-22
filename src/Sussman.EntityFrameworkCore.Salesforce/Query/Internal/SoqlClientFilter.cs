using System.Collections;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Sussman.EntityFrameworkCore.Salesforce.Query.Expressions.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;

namespace Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

/// <summary>
/// A child subquery's filter applied again to its rows on the client, when the subquery is merged with other reads of
/// the same relationship that filter differently (it then reads the rows any of them reads). Only conditions whose
/// result on the client provably equals Salesforce's are evaluated (see <see cref="CanEvaluate"/>); the others keep the
/// reads from being merged.
/// </summary>
/// <remarks>
/// SOQL's semantics for the fields evaluated here (whole numbers, dates, date/times and checkboxes), checked in an org:
/// <c>=</c>, <c>!=</c> and <c>IN</c> are two-valued (<c>Field != x</c> has the records where the field is null, and so
/// do <c>NOT (Field = x)</c> and <c>Field NOT IN (x)</c>; a null in an <c>IN</c> list matches a null field), while a
/// range comparison (<c>&lt;</c>, <c>&gt;</c>, ...) of a null number, date or date/time is unknown: neither
/// <c>Field &gt; x</c> nor <c>NOT (Field &gt; x)</c> has the records where the field is null, and AND/OR/NOT combine
/// unknowns as three-valued logic does. Text ranges are two-valued, a null sorting first (checked in an org), and
/// picklist ranges aren't consistent (they're refused before they get here). A row is kept when its condition is true.
/// <para>
/// Text, Ids and picklists are evaluated only with <paramref name="compareText"/> (<c>CompareTextOnClient</c>): their
/// <c>=</c>, <c>!=</c>, <c>IN</c> and <c>LIKE</c> of <c>StartsWith</c>, <c>EndsWith</c> and <c>Contains</c>, as
/// <see cref="SalesforceClientText"/> compares them, and text's ranges (<c>&lt;</c>, <c>&lt;=</c>, <c>&gt;</c>,
/// <c>&gt;=</c>) as Salesforce orders text (<see cref="SalesforceCollation"/>, checked in an <c>en_US</c> org); not the
/// ranges of Ids or picklists.
/// </para>
/// </remarks>
public sealed class SoqlClientFilter(SoqlNode condition, bool compareText = false)
{
    private readonly Dictionary<SoqlField, int>? _indexes;

    private SoqlClientFilter(SoqlNode condition, bool compareText, Dictionary<SoqlField, int> indexes)
        : this(condition, compareText)
        => _indexes = indexes;

    public SoqlNode Condition { get; } = condition;

    /// <summary>Whether text is compared (<c>CompareTextOnClient</c>).</summary>
    public bool ComparesText { get; } = compareText;

    /// <summary>
    /// Whether the condition is evaluated on the client as Salesforce evaluates it: null checks of any field;
    /// comparisons of checkboxes (= and !=), whole numbers, dates and date/times with values of the field's own type;
    /// IN lists of whole numbers, dates and date/times; AND, OR, NOT and constant conditions. Not text (Salesforce's
    /// case-insensitive comparison and collation, 15- and 18-character Ids), picklists, fractional numbers (currency
    /// fields compare converted amounts in multi-currency orgs), parents' fields, functions, LIKE, INCLUDES, date
    /// literals or semi-joins. With <paramref name="compareText"/> (<c>CompareTextOnClient</c>), also text, Ids and
    /// picklists (not multi-select ones) compared with <c>=</c>, <c>!=</c>, <c>IN</c> and the <c>LIKE</c> of
    /// <c>StartsWith</c>, <c>EndsWith</c> and <c>Contains</c>, and text's ranges (<see cref="SalesforceCollation"/>); not
    /// the ranges of Ids or picklists.
    /// </summary>
    public static bool CanEvaluate(SoqlNode node, bool compareText = false) => Blocker(node, compareText) == null;

    /// <summary>The first part of the condition that can't be evaluated on the client (see <see cref="CanEvaluate"/>), or null.</summary>
    public static SoqlNode? Blocker(SoqlNode node, bool compareText = false)
        => node switch
        {
            SoqlBool or SoqlBoolParameter or SoqlBoolValue => null,
            SoqlBinary { Operator: "AND" or "OR" } logical => Blocker(logical.Left, compareText) ?? Blocker(logical.Right, compareText),
            SoqlNot not => Blocker(not.Operand, compareText),
            SoqlBinary { Operator: "=" or "!=", Left: SoqlField field, Right: SoqlValue { Value: System.Linq.Expressions.ConstantExpression { Value: null }, TargetType: null } }
                => IsOwnField(field) ? null : node,
            SoqlBinary { Operator: var op, Left: SoqlField field, Right: SoqlValue value } when IsComparison(op)
                => IsComparable(field, value, compareText) && (op is "=" or "!=" || !IsEqualityOnly(Kind(field, compareText)) || IsTextRange(field, compareText))
                    ? null
                    : node,
            // A null in an IN list matches a null field (checked in an org for whole numbers, dates and date/times; a
            // checkbox is never null, and wasn't).
            SoqlIn @in => Kind(@in.Field, compareText) != ValueKind.Boolean && @in.Values.All(v => IsComparable(@in.Field, v, compareText)) ? null : node,
            SoqlInParameter inParameter => Kind(inParameter.Field, compareText) is not ValueKind.Boolean and var kind
                                           && IsComparable(inParameter.Field, null, compareText)
                                           && (inParameter.Collection.Property?.GetTypeMapping().Converter == null || IsTextKind(kind))
                                           && ElementType(inParameter.Collection.Value.Type) is { } element
                                           && ValueKindOf(element, kind) == kind
                ? null
                : node,
            // StartsWith, EndsWith and Contains of text (not EF.Functions.Like's patterns).
            SoqlLike { Kind: not SoqlLikeKind.Pattern } like => IsTextKind(Kind(like.Field, compareText))
                                                               && IsComparable(like.Field, like.Pattern, compareText)
                ? null
                : node,
            _ => node
        };

    /// <summary>
    /// The first part of the condition <see cref="HoldsForNulls"/> can't evaluate, or null: it evaluates null checks,
    /// <c>=</c>, <c>!=</c>, <c>IN</c> and <c>LIKE</c> of any field (not a function of one), ranges of numbers, dates,
    /// date/times and times, text (a null sorting first, as Salesforce sorts it: no collation is needed), and AND, OR, NOT
    /// and constant conditions; not picklist ranges, <c>INCLUDES</c>, polymorphic comparisons or semi-joins.
    /// </summary>
    public static SoqlNode? NullsBlocker(SoqlNode node)
        => node switch
        {
            SoqlBool or SoqlBoolParameter or SoqlBoolValue => null,
            SoqlBinary { Operator: "AND" or "OR" } logical => NullsBlocker(logical.Left) ?? NullsBlocker(logical.Right),
            SoqlNot not => NullsBlocker(not.Operand),
            SoqlBinary { Operator: var op, Left: SoqlField field, Right: (SoqlValue or SoqlDateLiteral or SoqlCurrencyLiteral) and var right } when IsComparison(op) && IsNullableRead(field)
                => op is "=" or "!=" || SoqlTranslator.HasUnknownRanges(field) || (IsPlainText(field) && right is SoqlValue) ? null : node,
            SoqlIn @in when IsNullableRead(@in.Field) => null,
            SoqlInParameter inParameter when IsNullableRead(inParameter.Field) => null,
            SoqlLike like when IsNullableRead(like.Field) => null,
            _ => node
        };

    /// <summary>
    /// Whether the condition holds for a record whose fields (its own and its parents') are all null, as Salesforce
    /// evaluates it (as relational databases evaluate a condition on the row of nulls of a <c>LEFT JOIN</c>): a null check
    /// holds; <c>=</c>, <c>!=</c> and <c>IN</c> are two-valued (<c>= x</c> holds only for a null <c>x</c>, <c>!= x</c> for
    /// any other, <c>= TODAY</c> is a range); a range of a null number, date or date/time is unknown, as is its NOT; a
    /// null text sorts first (<c>&lt; x</c> and <c>&lt;= x</c> hold, and <c>&lt;= null</c> and <c>&gt;= null</c>, as the
    /// provider sends them); <c>LIKE</c> is false and its NOT true (see the remarks on <see cref="SoqlClientFilter"/>). Only for a condition
    /// without a <see cref="NullsBlocker"/>.
    /// </summary>
    public static bool HoldsForNulls(SoqlNode condition, IReadOnlyDictionary<string, object?> parameters)
        => TestNulls(condition, parameters) == true;

    private static bool IsNullableRead(SoqlField field) => field is { IsPlainField: true, Arguments: null, PolymorphicType: null };

    // Three-valued: null is unknown.
    private static bool? TestNulls(SoqlNode node, IReadOnlyDictionary<string, object?> parameters)
    {
        switch (node)
        {
            case SoqlBool b:
                return b.Value;

            case SoqlBoolParameter p:
                return parameters.GetValueOrDefault(p.Parameter.Name) is true;

            case SoqlBoolValue v:
                return SalesforceQuerySqlGenerator.ResolveValue(new SoqlValue(v.Value, null), parameters) is true;

            case SoqlBinary { Operator: "AND" } and:
            {
                var left = TestNulls(and.Left, parameters);
                var right = TestNulls(and.Right, parameters);
                return left == false || right == false ? false : left == null || right == null ? null : true;
            }

            case SoqlBinary { Operator: "OR" } or:
            {
                var left = TestNulls(or.Left, parameters);
                var right = TestNulls(or.Right, parameters);
                return left == true || right == true ? true : left == null || right == null ? null : false;
            }

            case SoqlNot not:
                return !TestNulls(not.Operand, parameters);

            // = TODAY is a range (unknown for a null), != TODAY has the nulls.
            case SoqlBinary { Operator: var op, Right: SoqlDateLiteral }:
                return op == "!=" ? true : null;

            case SoqlBinary { Operator: var op, Right: var right } comparison:
            {
                var value = right is SoqlValue soqlValue ? SalesforceQuerySqlGenerator.ResolveValue(soqlValue, parameters) : right;

                // A null text sorts first (checked in an org), also compared with null (sent as NullRange is).
                if (op is "<" or "<=" or ">" or ">=" && comparison.Left is SoqlField field && IsPlainText(field))
                {
                    return CompareRange(op, value == null ? 0 : -1);
                }

                return op switch
                {
                    "=" => value == null,
                    "!=" => value != null,
                    // Compared with null (a variable that's null), a range is false, as the provider sends it.
                    _ => value == null ? false : null
                };
            }

            case SoqlIn @in:
                return @in.Values.Any(v => SalesforceQuerySqlGenerator.ResolveValue(v, parameters) == null);

            case SoqlInParameter inParameter:
                return SalesforceQuerySqlGenerator.ResolveCollection(inParameter, parameters).Any(v => v == null);

            case SoqlLike:
                return false;

            default:
                throw new InvalidOperationException($"The condition '{node.GetType().Name}' can't be evaluated for a row of nulls.");
        }
    }

    /// <summary>The fields the condition reads.</summary>
    public static IEnumerable<SoqlField> Fields(SoqlNode node)
        => node switch
        {
            SoqlBinary { Left: SoqlField field } => [field],
            SoqlBinary binary => Fields(binary.Left).Concat(Fields(binary.Right)),
            SoqlNot not => Fields(not.Operand),
            SoqlIn @in => [@in.Field],
            SoqlInParameter inParameter => [inParameter.Field],
            SoqlLike like => [like.Field],
            _ => []
        };

    /// <summary>The position in a subquery's projection where a filter's field is read.</summary>
    public static int IndexOf(IReadOnlyList<SoqlField> projection, SoqlField field)
    {
        for (var i = 0; i < projection.Count; i++)
        {
            if (projection[i] is { IsPlainField: true, Alias: null, PolymorphicType: null, RecordTypes: null } candidate
                && string.Equals(candidate.Name, field.Name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>The filter reading its fields at their positions in the merged subquery's <paramref name="projection"/>.</summary>
    public SoqlClientFilter Bind(IReadOnlyList<SoqlField> projection)
        => new(Condition, ComparesText, Fields(Condition).Distinct().ToDictionary(f => f, f => IndexOf(projection, f) is var i and >= 0
            ? i
            : throw new InvalidOperationException($"The merged child subquery doesn't select '{f.Name}', which a read filters on.")));

    /// <summary>The rows the condition is true for (the filter <see cref="Bind"/>s its fields first).</summary>
    public IReadOnlyList<ValueBuffer>? Filter(IReadOnlyList<ValueBuffer>? rows, IReadOnlyDictionary<string, object?> parameters)
    {
        if (rows == null)
        {
            return null;
        }

        var indexes = _indexes ?? throw new InvalidOperationException("The client filter isn't bound to the subquery's fields.");

        // The values compared, resolved once for the rows (a parameter's, a collection's).
        var values = new Dictionary<SoqlNode, object?>(ReferenceEqualityComparer.Instance);
        var evaluator = new Evaluator(indexes, values, ComparesText);
        evaluator.Resolve(Condition, parameters);
        return rows.Where(row => evaluator.Test(Condition, row) == true).ToList();
    }

    private enum ValueKind
    {
        None,
        Boolean,
        Integer,
        Date,
        DateTime,

        /// <summary>Text or a picklist, compared with <c>CompareTextOnClient</c>'s comparison.</summary>
        Text,

        /// <summary>A record's Id or a lookup (a key or foreign key), compared as Ids.</summary>
        Id
    }

    private static bool IsComparison(string op) => op is "=" or "!=" or "<" or "<=" or ">" or ">=";

    // Compared with = and != only: checkboxes, and Ids and picklists (text's ranges: IsTextRange).
    private static bool IsEqualityOnly(ValueKind kind) => kind is ValueKind.Boolean || IsTextKind(kind);

    private static bool IsTextKind(ValueKind kind) => kind is ValueKind.Text or ValueKind.Id;

    // Text whose ranges the client evaluates as Salesforce orders text (SalesforceCollation): not an Id (how Salesforce
    // orders a 15- and an 18-character Id wasn't checked), nor a picklist (whose ranges Salesforce evaluates
    // inconsistently, refused by the translator), nor a value with a converter.
    private static bool IsTextRange(SoqlField field, bool compareText)
        => Kind(field, compareText) == ValueKind.Text && IsPlainText(field);

    // A text field (not a picklist, nor stored through a converter): a null sorts first in its ranges.
    private static bool IsPlainText(SoqlField field)
        => Unwrap(field.ProviderClrType) == typeof(string)
           && field is { Function: null, IsAggregate: false, Property: { } property }
           && Unwrap(property.ClrType) == typeof(string)
           && !property.IsSalesforcePicklist()
           && property.GetTypeMapping().Converter == null
           && !property.IsSalesforceReference();

    private static bool CompareRange(string op, int comparison)
        => op switch
        {
            "<" => comparison < 0,
            "<=" => comparison <= 0,
            ">" => comparison > 0,
            ">=" => comparison >= 0,
            _ => throw new InvalidOperationException($"The operator '{op}' can't be evaluated on the client.")
        };

    private static bool IsOwnField(SoqlField field)
        => field is { IsPlainField: true, PolymorphicType: null, RecordTypes: null, Arguments: null } && !field.Name.Contains('.');

    // A field of a kind compared exactly (or text, with a comparison), without a value converter (text: one to text), and
    // a value of the same kind.
    private static bool IsComparable(SoqlField field, SoqlValue? value, bool compareText)
    {
        var kind = Kind(field, compareText);
        return IsOwnField(field)
               && kind is not ValueKind.None
               && (field.Property?.GetTypeMapping().Converter == null || IsTextKind(kind))
               && (value == null
                   || (value.TargetType == null
                       && (value.Value is System.Linq.Expressions.ConstantExpression { Value: null }
                           || (value.Property?.GetTypeMapping().Converter is { } converter
                               ? IsTextKind(kind) && Unwrap(converter.ProviderClrType) == typeof(string)
                               : ValueKindOf(value.Value.Type, kind) == kind
                                 // An enum compared as its underlying number (as EF Core compiles it), made the enum by the property.
                                 || (IsTextKind(kind) && value.Property != null && Unwrap(value.Property.ClrType).IsEnum)))));
    }

    private static ValueKind Kind(SoqlField field, bool compareText)
        => Kind(field.ProviderClrType) is not ValueKind.None and var kind
            ? kind
            : compareText && IsText(field.ProviderClrType)
                // A lookup (IsSalesforceReference: a key, a foreign key, a marked property, or one named as Salesforce's
                // lookups are, OwnerId), or, without a property (a parent's field), a field named as they are.
                ? Unwrap(field.ProviderClrType) == typeof(string)
                  && (field.Property is { } property ? property.IsSalesforceReference() : field.Name.EndsWith("Id", StringComparison.Ordinal))
                    ? ValueKind.Id
                    : ValueKind.Text
                : ValueKind.None;

    // A value's kind, compared with a field of kind fieldKind.
    private static ValueKind ValueKindOf(Type type, ValueKind fieldKind)
        => IsTextKind(fieldKind) ? IsText(type) ? fieldKind : ValueKind.None : Kind(type);

    // Text, or a picklist mapped to an enum (not a [Flags] one, a multi-select picklist).
    private static bool IsText(Type type)
        => Unwrap(type) is var t && (t == typeof(string) || (t.IsEnum && !SalesforceMultiSelect.IsFlagsEnum(t)));

    private static Type Unwrap(Type type) => Nullable.GetUnderlyingType(type) ?? type;

    private static Type? ElementType(Type collection)
        => collection.IsArray
            ? collection.GetElementType()
            : collection.GetInterfaces().Append(collection)
                .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))?.GetGenericArguments()[0];

    private static ValueKind Kind(Type type)
        => (Nullable.GetUnderlyingType(type) ?? type) switch
        {
            var t when t == typeof(bool) => ValueKind.Boolean,
            var t when t == typeof(int) || t == typeof(long) || t == typeof(short) || t == typeof(byte) || t == typeof(sbyte)
                       || t == typeof(ushort) || t == typeof(uint) => ValueKind.Integer,
            var t when t == typeof(DateOnly) => ValueKind.Date,
            var t when t == typeof(DateTime) || t == typeof(DateTimeOffset) => ValueKind.DateTime,
            _ => ValueKind.None
        };

    // Evaluates the condition over rows: the values it compares with are resolved once, for the rows.
    private sealed class Evaluator(Dictionary<SoqlField, int> indexes, Dictionary<SoqlNode, object?> values, bool compareText)
    {
        // The value each comparison compares with (as Salesforce compares it: text uppercased, once), each IN list's, and each
        // boolean condition's.
        public void Resolve(SoqlNode node, IReadOnlyDictionary<string, object?> parameters)
        {
            switch (node)
            {
                case SoqlBoolParameter p:
                    values[node] = parameters.GetValueOrDefault(p.Parameter.Name) is true;
                    break;

                case SoqlBoolValue v:
                    values[node] = SalesforceQuerySqlGenerator.ResolveValue(new SoqlValue(v.Value, null), parameters) is true;
                    break;

                case SoqlBinary { Operator: "AND" or "OR" } logical:
                    Resolve(logical.Left, parameters);
                    Resolve(logical.Right, parameters);
                    break;

                case SoqlNot not:
                    Resolve(not.Operand, parameters);
                    break;

                // A text range compares the text as it is (SalesforceCollation), not uppercased.
                case SoqlBinary { Operator: "<" or "<=" or ">" or ">=", Left: SoqlField field, Right: SoqlValue value } when IsTextRange(field, compareText):
                    values[node] = Normalize(field, SalesforceQuerySqlGenerator.ResolveValue(value, parameters));
                    break;

                case SoqlBinary { Left: SoqlField field, Right: SoqlValue value }:
                    values[node] = Literal(field, SalesforceQuerySqlGenerator.ResolveValue(value, parameters));
                    break;

                case SoqlIn @in:
                    values[node] = @in.Values.Select(v => Literal(@in.Field, SalesforceQuerySqlGenerator.ResolveValue(v, parameters))).ToList();
                    break;

                case SoqlInParameter inParameter:
                    values[node] = SalesforceQuerySqlGenerator.ResolveCollection(inParameter, parameters).Select(v => Literal(inParameter.Field, v)).ToList();
                    break;

                // A null pattern fails, as the query does when it sends one; the pattern is uppercased (an Id's LIKE is refused).
                case SoqlLike like:
                    values[node] = SalesforceCaseMapping.ToUpper(
                        (string?)Literal(like.Field, SalesforceQuerySqlGenerator.ResolveValue(like.Pattern, parameters))
                        ?? throw SalesforceClientText.NullPattern(like.Kind, like.Field.Name));
                    break;
            }
        }

        // Three-valued: null is unknown.
        public bool? Test(SoqlNode node, ValueBuffer row)
        {
            switch (node)
            {
                case SoqlBool b:
                    return b.Value;

                case SoqlBoolParameter or SoqlBoolValue:
                    return (bool)values[node]!;

                case SoqlBinary { Operator: "AND" } and:
                {
                    var left = Test(and.Left, row);
                    var right = Test(and.Right, row);
                    return left == false || right == false ? false : left == null || right == null ? null : true;
                }

                case SoqlBinary { Operator: "OR" } or:
                {
                    var left = Test(or.Left, row);
                    var right = Test(or.Right, row);
                    return left == true || right == true ? true : left == null || right == null ? null : false;
                }

                case SoqlNot not:
                    return !Test(not.Operand, row);

                // Two-valued, a null sorting first (checked in an org), also compared with null (as NullRange sends it).
                case SoqlBinary { Operator: var op, Left: SoqlField field, Right: SoqlValue } when op is "<" or "<=" or ">" or ">=" && IsTextRange(field, compareText):
                    return CompareRange(op, SalesforceCollation.Compare((string?)Read(row, field), (string?)values[node]));

                case SoqlBinary { Left: SoqlField field, Right: SoqlValue } comparison:
                    return Compare(field, comparison.Operator, ReadKey(row, field), values[node]);

                case SoqlIn @in:
                {
                    var stored = ReadKey(row, @in.Field);
                    return ((List<object?>)values[node]!).Any(v => AreEqual(@in.Field, stored, v));
                }

                case SoqlInParameter inParameter:
                {
                    var stored = ReadKey(row, inParameter.Field);
                    return ((List<object?>)values[node]!).Any(v => AreEqual(inParameter.Field, stored, v));
                }

                // LIKE of a null is false, and NOT LIKE true (checked in an org).
                case SoqlLike like:
                    CheckText(like.Field);
                    return SalesforceClientText.IsLikeOfUppercased((string?)Read(row, like.Field), (string)values[node]!, like.Kind);

                default:
                    throw new InvalidOperationException($"The condition '{node.GetType().Name}' can't be evaluated on the client.");
            }
        }

        private void CheckText(SoqlField field)
        {
            if (!compareText)
            {
                throw new InvalidOperationException($"Text ('{field.Name}') is compared on the client only with CompareTextOnClient().");
            }
        }

        private ValueKind Kind(SoqlField field) => SoqlClientFilter.Kind(field, compareText);

        private object? Read(ValueBuffer row, SoqlField field)
            => Normalize(field, row[indexes[field]]);

        // A field's value as it's compared with the values resolved: text uppercased (SalesforceCaseMapping).
        private object? ReadKey(ValueBuffer row, SoqlField field)
            => Uppercased(field, Read(row, field));

        private object? Uppercased(SoqlField field, object? value)
            => Kind(field) == ValueKind.Text && value is string text ? SalesforceCaseMapping.ToUpper(text) : value;

        // A value as Salesforce compares it: the literal the query is sent with, so a date/time to the second, in UTC.
        private object? Literal(SoqlField field, object? value)
            => value == null
                ? null
                : Kind(field) switch
                {
                    ValueKind.DateTime => DateTimeOffset.ParseExact(
                        SalesforceQuerySqlGenerator.FormatLiteral(value), "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal).UtcDateTime,
                    _ => Uppercased(field, Normalize(field, value))
                };

        private object? Normalize(SoqlField field, object? value)
            => value switch
            {
                null => null,
                _ when Kind(field) == ValueKind.Integer => Convert.ToInt64(value, CultureInfo.InvariantCulture),
                // A picklist's value, as stored.
                Enum picklist when IsTextKind(Kind(field)) => SalesforcePicklist.ToValue(picklist),
                DateTimeOffset offset => offset.UtcDateTime,
                DateTime dateTime => dateTime.Kind == DateTimeKind.Local ? dateTime.ToUniversalTime() : DateTime.SpecifyKind(dateTime, DateTimeKind.Utc),
                _ => value
            };

        // Text and Ids are of their kinds only with CompareTextOnClient (Kind); text is uppercased on both sides (ReadKey, Literal).
        private bool AreEqual(SoqlField field, object? stored, object? value)
            => Kind(field) switch
            {
                ValueKind.Text => stored == null || value == null ? stored == null && value == null : string.Equals((string)stored, (string)value, StringComparison.Ordinal),
                ValueKind.Id => SalesforceClientText.AreSameId((string?)stored, (string?)value),
                _ => stored == null || value == null ? stored == null && value == null : Comparer.Default.Compare(stored, value) == 0
            };

        private bool? Compare(SoqlField field, string op, object? stored, object? value)
        {
            if (op is "=" or "!=")
            {
                return AreEqual(field, stored, value) == (op == "=");
            }

            // Compared with null (a variable that's null), a range is false, as the provider sends it; a null field's is unknown.
            if (value == null)
            {
                return false;
            }

            if (stored == null)
            {
                return null;
            }

            return CompareRange(op, Comparer.Default.Compare(stored, value));
        }
    }
}
