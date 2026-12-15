using System.Collections;
using System.Globalization;
using Microsoft.EntityFrameworkCore.Storage;
using Sussman.EntityFrameworkCore.Salesforce.Query.Expressions;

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
/// unknowns as three-valued logic does. (Text ranges are two-valued, a null sorting first, and picklist ranges aren't
/// consistent: neither is evaluated here.) A row is kept when its condition is true.
/// </remarks>
public sealed class SoqlClientFilter(SoqlNode condition)
{
    private readonly Dictionary<SoqlField, int>? _indexes;

    private SoqlClientFilter(SoqlNode condition, Dictionary<SoqlField, int> indexes)
        : this(condition)
        => _indexes = indexes;

    public SoqlNode Condition { get; } = condition;

    /// <summary>
    /// Whether the condition is evaluated on the client as Salesforce evaluates it: null checks of any field;
    /// comparisons of checkboxes (= and !=), whole numbers, dates and date/times with values of the field's own type;
    /// IN lists of whole numbers, dates and date/times; AND, OR, NOT and constant conditions. Not text (Salesforce's
    /// case-insensitive comparison and collation, 15- and 18-character Ids), picklists, fractional numbers (currency
    /// fields compare converted amounts in multi-currency orgs), parents' fields, functions, LIKE, INCLUDES, date
    /// literals or semi-joins.
    /// </summary>
    public static bool CanEvaluate(SoqlNode node) => Blocker(node) == null;

    /// <summary>The first part of the condition that can't be evaluated on the client (see <see cref="CanEvaluate"/>), or null.</summary>
    public static SoqlNode? Blocker(SoqlNode node)
        => node switch
        {
            SoqlBool or SoqlBoolParameter or SoqlBoolValue => null,
            SoqlBinary { Operator: "AND" or "OR" } logical => Blocker(logical.Left) ?? Blocker(logical.Right),
            SoqlNot not => Blocker(not.Operand),
            SoqlBinary { Operator: "=" or "!=", Left: SoqlField field, Right: SoqlValue { Value: System.Linq.Expressions.ConstantExpression { Value: null }, TargetType: null } }
                => IsOwnField(field) ? null : node,
            SoqlBinary { Operator: var op, Left: SoqlField field, Right: SoqlValue value } when IsComparison(op)
                => IsComparable(field, value) && (op is "=" or "!=" || Kind(field) != ValueKind.Boolean) ? null : node,
            // A null in an IN list matches a null field (checked in an org for whole numbers, dates and date/times; a
            // checkbox is never null, and wasn't).
            SoqlIn @in => Kind(@in.Field) != ValueKind.Boolean && @in.Values.All(v => IsComparable(@in.Field, v)) ? null : node,
            SoqlInParameter inParameter => Kind(inParameter.Field) != ValueKind.Boolean
                                           && IsComparable(inParameter.Field, null)
                                           && inParameter.Collection.Property?.GetTypeMapping().Converter == null
                                           && ElementType(inParameter.Collection.Value.Type) is { } element
                                           && Kind(element) == Kind(inParameter.Field)
                ? null
                : node,
            _ => node
        };

    /// <summary>The fields the condition reads.</summary>
    public static IEnumerable<SoqlField> Fields(SoqlNode node)
        => node switch
        {
            SoqlBinary { Left: SoqlField field } => [field],
            SoqlBinary binary => Fields(binary.Left).Concat(Fields(binary.Right)),
            SoqlNot not => Fields(not.Operand),
            SoqlIn @in => [@in.Field],
            SoqlInParameter inParameter => [inParameter.Field],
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
        => new(Condition, Fields(Condition).Distinct().ToDictionary(f => f, f => IndexOf(projection, f) is var i and >= 0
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
        Resolve(Condition, values, parameters);
        return rows.Where(row => Test(Condition, row, indexes, values) == true).ToList();
    }

    private enum ValueKind
    {
        None,
        Boolean,
        Integer,
        Date,
        DateTime
    }

    private static bool IsComparison(string op) => op is "=" or "!=" or "<" or "<=" or ">" or ">=";

    private static bool IsOwnField(SoqlField field)
        => field is { IsPlainField: true, PolymorphicType: null, RecordTypes: null, Arguments: null } && !field.Name.Contains('.');

    // A field of a kind compared exactly, without a value converter, and a value of the same kind.
    private static bool IsComparable(SoqlField field, SoqlValue? value)
        => IsOwnField(field)
           && field.Property?.GetTypeMapping().Converter == null
           && Kind(field) is not ValueKind.None
           && (value == null
               || (value.TargetType == null
                   && value.Property?.GetTypeMapping().Converter == null
                   && (value.Value is System.Linq.Expressions.ConstantExpression { Value: null } || Kind(value.Value.Type) == Kind(field))));

    private static ValueKind Kind(SoqlField field) => Kind(field.ProviderClrType);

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

    // The value each comparison compares with (as Salesforce compares it), each IN list's, and each boolean condition's.
    private static void Resolve(SoqlNode node, Dictionary<SoqlNode, object?> values, IReadOnlyDictionary<string, object?> parameters)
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
                Resolve(logical.Left, values, parameters);
                Resolve(logical.Right, values, parameters);
                break;

            case SoqlNot not:
                Resolve(not.Operand, values, parameters);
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
        }
    }

    // Three-valued: null is unknown.
    private static bool? Test(SoqlNode node, ValueBuffer row, Dictionary<SoqlField, int> indexes, Dictionary<SoqlNode, object?> values)
    {
        switch (node)
        {
            case SoqlBool b:
                return b.Value;

            case SoqlBoolParameter or SoqlBoolValue:
                return (bool)values[node]!;

            case SoqlBinary { Operator: "AND" } and:
            {
                var left = Test(and.Left, row, indexes, values);
                var right = Test(and.Right, row, indexes, values);
                return left == false || right == false ? false : left == null || right == null ? null : true;
            }

            case SoqlBinary { Operator: "OR" } or:
            {
                var left = Test(or.Left, row, indexes, values);
                var right = Test(or.Right, row, indexes, values);
                return left == true || right == true ? true : left == null || right == null ? null : false;
            }

            case SoqlNot not:
                return !Test(not.Operand, row, indexes, values);

            case SoqlBinary { Left: SoqlField field, Right: SoqlValue } comparison:
                return Compare(comparison.Operator, Read(row, indexes, field), values[node]);

            case SoqlIn @in:
            {
                var stored = Read(row, indexes, @in.Field);
                return ((List<object?>)values[node]!).Any(v => AreEqual(stored, v));
            }

            case SoqlInParameter inParameter:
            {
                var stored = Read(row, indexes, inParameter.Field);
                return ((List<object?>)values[node]!).Any(v => AreEqual(stored, v));
            }

            default:
                throw new InvalidOperationException($"The condition '{node.GetType().Name}' can't be evaluated on the client.");
        }
    }

    private static object? Read(ValueBuffer row, Dictionary<SoqlField, int> indexes, SoqlField field)
        => Normalize(field, row[indexes[field]]);

    // A value as Salesforce compares it: the literal the query is sent with, so a date/time to the second, in UTC.
    private static object? Literal(SoqlField field, object? value)
        => value == null
            ? null
            : Kind(field) switch
            {
                ValueKind.DateTime => DateTimeOffset.ParseExact(
                    SalesforceQuerySqlGenerator.FormatLiteral(value), "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal).UtcDateTime,
                _ => Normalize(field, value)
            };

    private static object? Normalize(SoqlField field, object? value)
        => value switch
        {
            null => null,
            _ when Kind(field) == ValueKind.Integer => Convert.ToInt64(value, CultureInfo.InvariantCulture),
            DateTimeOffset offset => offset.UtcDateTime,
            DateTime dateTime => dateTime.Kind == DateTimeKind.Local ? dateTime.ToUniversalTime() : DateTime.SpecifyKind(dateTime, DateTimeKind.Utc),
            _ => value
        };

    private static bool AreEqual(object? stored, object? value)
        => stored == null || value == null ? stored == null && value == null : Comparer.Default.Compare(stored, value) == 0;

    private static bool? Compare(string op, object? stored, object? value)
    {
        if (op is "=" or "!=")
        {
            return AreEqual(stored, value) == (op == "=");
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

        var comparison = Comparer.Default.Compare(stored, value);
        return op switch
        {
            "<" => comparison < 0,
            "<=" => comparison <= 0,
            ">" => comparison > 0,
            ">=" => comparison >= 0,
            _ => throw new InvalidOperationException($"The operator '{op}' can't be evaluated on the client.")
        };
    }
}
