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
/// SOQL's semantics, checked in an org: <c>=</c> and <c>!=</c> are two-valued (<c>Field != x</c> has the records where
/// the field is null, <c>NOT (Field = x)</c> too), while a range comparison (<c>&lt;</c>, <c>&gt;</c>, ...) of a null is
/// unknown: neither <c>Field &gt; x</c> nor <c>NOT (Field &gt; x)</c> has the records where the field is null, and
/// AND/OR/NOT combine unknowns as three-valued logic does. A row is kept when its condition is true.
/// </remarks>
public sealed class SoqlClientFilter(SoqlNode condition)
{
    public SoqlNode Condition { get; } = condition;

    /// <summary>
    /// Whether the condition is evaluated on the client as Salesforce evaluates it: null checks of any field;
    /// comparisons of checkboxes (= and !=), whole numbers, dates and date/times with values of the field's own type;
    /// IN lists of those; AND, OR, NOT and constant conditions. Not text (Salesforce's case-insensitive comparison and
    /// collation, 15- and 18-character Ids), picklists, fractional numbers (currency fields compare converted amounts
    /// in multi-currency orgs), parents' fields, functions, LIKE, INCLUDES, date literals or semi-joins.
    /// </summary>
    public static bool CanEvaluate(SoqlNode node)
        => node switch
        {
            SoqlBool or SoqlBoolParameter or SoqlBoolValue => true,
            SoqlBinary { Operator: "AND" or "OR" } logical => CanEvaluate(logical.Left) && CanEvaluate(logical.Right),
            SoqlNot not => CanEvaluate(not.Operand),
            SoqlBinary { Operator: "=" or "!=", Left: SoqlField field, Right: SoqlValue { Value: System.Linq.Expressions.ConstantExpression { Value: null }, TargetType: null } }
                => IsOwnField(field),
            SoqlBinary { Operator: var op, Left: SoqlField field, Right: SoqlValue value } when IsComparison(op)
                => IsComparable(field, value) && (op is "=" or "!=" || Kind(field) != ValueKind.Boolean),
            SoqlIn @in => @in.Values.All(v => IsComparable(@in.Field, v)),
            SoqlInParameter inParameter => IsComparable(inParameter.Field, null)
                                            && inParameter.Collection.Property?.GetTypeMapping().Converter == null
                                            && ElementType(inParameter.Collection.Value.Type) is { } element
                                            && Kind(element) == Kind(inParameter.Field),
            _ => false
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

    /// <summary>The rows the condition is true for, each field read at its position in <paramref name="projection"/>.</summary>
    public IReadOnlyList<ValueBuffer>? Filter(
        IReadOnlyList<ValueBuffer>? rows, IReadOnlyList<SoqlField> projection, IReadOnlyDictionary<string, object?> parameters)
    {
        if (rows == null)
        {
            return null;
        }

        var indexes = Fields(Condition).Distinct().ToDictionary(f => f, f => IndexOf(projection, f));
        return rows.Where(row => Test(Condition, row, indexes, parameters) == true).ToList();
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
           && (value == null || (value.TargetType == null && value.Property?.GetTypeMapping().Converter == null && Kind(value.Value.Type) == Kind(field)));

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

    // Three-valued: null is unknown.
    private static bool? Test(SoqlNode node, ValueBuffer row, Dictionary<SoqlField, int> indexes, IReadOnlyDictionary<string, object?> parameters)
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
                var left = Test(and.Left, row, indexes, parameters);
                var right = Test(and.Right, row, indexes, parameters);
                return left == false || right == false ? false : left == null || right == null ? null : true;
            }

            case SoqlBinary { Operator: "OR" } or:
            {
                var left = Test(or.Left, row, indexes, parameters);
                var right = Test(or.Right, row, indexes, parameters);
                return left == true || right == true ? true : left == null || right == null ? null : false;
            }

            case SoqlNot not:
                return !Test(not.Operand, row, indexes, parameters);

            case SoqlBinary { Left: SoqlField field, Right: SoqlValue value } comparison:
                return Compare(comparison.Operator, Read(row, indexes, field), Literal(field, SalesforceQuerySqlGenerator.ResolveValue(value, parameters)));

            case SoqlIn @in:
            {
                var stored = Read(row, indexes, @in.Field);
                return @in.Values.Any(v => AreEqual(stored, Literal(@in.Field, SalesforceQuerySqlGenerator.ResolveValue(v, parameters))));
            }

            case SoqlInParameter inParameter:
            {
                var stored = Read(row, indexes, inParameter.Field);
                return SalesforceQuerySqlGenerator.ResolveCollection(inParameter, parameters)
                    .Any(v => AreEqual(stored, Literal(inParameter.Field, v)));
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

        if (stored == null || value == null)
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
