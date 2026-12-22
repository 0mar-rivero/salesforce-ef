using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

/// <summary>
/// Methods called by compiled shapers: value-buffer reads and relationship fixup for includes.
/// </summary>
public static class SalesforceShaperMethods
{
    public static readonly MethodInfo ReadValueMethod = GetMethod(nameof(ReadValue));
    public static readonly MethodInfo ReadRequiredAggregateMethod = GetMethod(nameof(ReadRequiredAggregate));
    public static readonly MethodInfo ReadRequiredKeyMethod = GetMethod(nameof(ReadRequiredKey));
    public static readonly MethodInfo SliceMethod = GetMethod(nameof(Slice));
    public static readonly MethodInfo IncludeReferenceMethod = GetMethod(nameof(IncludeReference));
    public static readonly MethodInfo IncludeCollectionMethod = GetMethod(nameof(IncludeCollection));
    public static readonly MethodInfo MaterializeCollectionMethod = GetMethod(nameof(MaterializeCollection));
    public static readonly MethodInfo DateOnlyToDateTimeMethod = GetMethod(nameof(DateOnlyToDateTime));
    public static readonly MethodInfo SetPolymorphicMethod = GetMethod(nameof(SetPolymorphic));
    public static readonly MethodInfo WindowMethod = GetMethod(nameof(Window));
    public static readonly MethodInfo RowsThroughMethod = GetMethod(nameof(RowsThrough));
    public static readonly MethodInfo ElementOffsetMethod = GetMethod(nameof(ElementOffset));
    public static readonly MethodInfo ElementLimitMethod = GetMethod(nameof(ElementLimit));
    public static readonly MethodInfo CheckPositionMethod = GetMethod(nameof(CheckPosition));
    public static readonly MethodInfo FilterRowsMethod = GetMethod(nameof(FilterRows));
    public static readonly MethodInfo ReverseRowsMethod = GetMethod(nameof(ReverseRows));
    public static readonly MethodInfo SortRowsMethod = GetMethod(nameof(SortRows));
    public static readonly MethodInfo NullForNonNullableMethod = GetMethod(nameof(NullForNonNullable));

    /// <summary>
    /// Applies <paramref name="converter"/> to <paramref name="providerValue"/>, a value read from a row (null when the
    /// field is blank), as <paramref name="resultType"/>. A null is the converter's when it converts nulls
    /// (<see cref="ValueConverter.ConvertsNulls"/>); otherwise it's null when <paramref name="resultType"/> can hold one,
    /// and fails naming <paramref name="property"/> when it can't (a non-nullable property read from a blank field).
    /// </summary>
    internal static Expression FromProvider(Expression providerValue, ValueConverter converter, Type resultType, IPropertyBase? property)
    {
        var fromProvider = converter.ConvertFromProviderExpression;
        var parameterType = fromProvider.Parameters[0].Type;
        var converted = ReplacingExpressionVisitor.Replace(
            fromProvider.Parameters[0], providerValue.Type == parameterType ? providerValue : Expression.Convert(providerValue, parameterType), fromProvider.Body);
        converted = converted.Type == resultType ? converted : Expression.Convert(converted, resultType);

        // A converter of nulls takes one only where its parameter can hold it.
        if (converter.ConvertsNulls && CanBeNull(parameterType))
        {
            return converted;
        }

        return Expression.Condition(
            Expression.Equal(providerValue, Expression.Constant(null, providerValue.Type)),
            CanBeNull(resultType)
                ? Expression.Default(resultType)
                : Expression.Throw(Expression.Call(NullForNonNullableMethod, Expression.Constant(property, typeof(IPropertyBase))), resultType),
            converted);
    }

    // Object.Field, as the rows' reader names it (a complex type's member: its own field).
    private static string FieldName(IPropertyBase property)
        => property is IProperty p
            ? (p.DeclaringType.ContainingEntityType is { } entityType ? entityType.GetSalesforceObjectName() + "." : "") + p.GetSalesforceFieldName()
            : property.Name;

    private static bool CanBeNull(Type type) => !type.IsValueType || Nullable.GetUnderlyingType(type) != null;

    /// <summary>The error for a blank field read into a non-nullable property, as the rows' reader reports it.</summary>
    public static Exception NullForNonNullable(IPropertyBase? property)
        => new InvalidOperationException(property == null
            ? "Salesforce returned null for a field read into a non-nullable value. Make it nullable to read records where the field is blank."
            : $"Salesforce returned null for field '{FieldName(property)}', but property "
              + $"'{property.DeclaringType.DisplayName()}.{property.Name}' is of non-nullable type '{property.ClrType.Name}'. "
              + "Make the property nullable to read records where this field is blank.");

    /// <summary>
    /// The rows a child subquery reads for the window <c>Skip(offset).Take(limit)</c>: <c>offset + limit</c>, with a
    /// negative count as 0 (as LINQ's Skip and Take take it), and at most <see cref="int.MaxValue"/>.
    /// </summary>
    public static int RowsThrough(int offset, int limit)
        => (int)Math.Min((long)Math.Max(offset, 0) + Math.Max(limit, 0), int.MaxValue);

    /// <summary>The window's offset for <c>ElementAt(position)</c> of <c>Skip(offset)</c>: the row at offset + position.</summary>
    public static int ElementOffset(int offset, int position)
        => RowsThrough(offset, position);

    /// <summary>
    /// The window's limit for <c>ElementAt(position)</c> of a page of <paramref name="limit"/> rows: 1 when the position
    /// is in the page, 0 when it's after it or negative (<c>ElementAtOrDefault</c> is then the default).
    /// </summary>
    public static int ElementLimit(int position, int limit)
        => position >= 0 && position < limit ? 1 : 0;

    /// <summary><c>ElementAt</c> with a negative position throws, as LINQ's does (<c>ElementAtOrDefault</c> doesn't).</summary>
    public static void CheckPosition(int position)
    {
        if (position < 0)
        {
            throw new ArgumentOutOfRangeException("index", position, "ElementAt's position must not be negative.");
        }
    }

    /// <summary>
    /// The rows of a child subquery that a read of it uses (<c>c.Orders.OrderBy(...).Skip(1).Take(2)</c>, or the element
    /// <c>ElementAt(n)</c> reads): the subquery has no <c>OFFSET</c>, and may return more rows when it serves other
    /// reads of the same relationship too.
    /// </summary>
    public static IReadOnlyList<ValueBuffer>? Window(IReadOnlyList<ValueBuffer>? rows, int offset, int limit)
    {
        if (rows == null || (offset <= 0 && limit >= rows.Count))
        {
            return rows;
        }

        return rows.Skip(Math.Max(offset, 0)).Take(Math.Max(limit, 0)).ToList();
    }

    /// <summary>The rows of a merged child subquery a read's own filter keeps (see <see cref="SoqlClientFilter"/>).</summary>
    public static IReadOnlyList<ValueBuffer>? FilterRows(
        IReadOnlyList<ValueBuffer>? rows, SoqlClientFilter filter, IReadOnlyDictionary<string, object?> parameters)
        => filter.Filter(rows, parameters);

    /// <summary>The rows of a merged child subquery in a read's own order (see <see cref="SoqlClientOrdering"/>).</summary>
    public static IReadOnlyList<ValueBuffer>? SortRows(
        IReadOnlyList<ValueBuffer>? rows, SoqlClientOrdering ordering, IReadOnlyDictionary<string, object?> parameters)
        => ordering.Sort(rows, parameters);

    /// <summary>The rows of a merged child subquery from the last, for a read in the opposite order.</summary>
    public static IReadOnlyList<ValueBuffer>? ReverseRows(IReadOnlyList<ValueBuffer>? rows)
        => rows?.Reverse().ToList();

    /// <summary>
    /// Fills a polymorphic lookup property (e.g. <c>Task.What</c>) with the parent that matched the record's parent type
    /// (the others are null), and records it as loaded, so saving doesn't take it for an assignment.
    /// </summary>
    public static object? SetPolymorphic(object? entity, Metadata.Internal.SalesforcePolymorphicProperty property, object?[] parents)
    {
        // An assignment not saved yet (task.What = x, then the query runs again) is kept, as EF Core keeps changes to
        // tracked entities.
        if (entity != null && !Storage.Internal.SalesforcePolymorphicSaveInterceptor.HasPendingAssignment(entity, property))
        {
            var parent = parents.FirstOrDefault(p => p != null);
            property.SetValue(entity, parent);
            Storage.Internal.SalesforcePolymorphicSaveInterceptor.Loaded(entity, property, parent);
        }

        return entity;
    }

    private static MethodInfo GetMethod(string name)
        => typeof(SalesforceShaperMethods).GetMethod(name, BindingFlags.Public | BindingFlags.Static)!;

    /// <summary>Reads a value, returning <c>default</c> for null.</summary>
    public static T? ReadValue<T>(ValueBuffer valueBuffer, int index)
        => valueBuffer[index] is T value ? value : default;

    /// <summary>A date (e.g. from <c>DAY_ONLY</c>) where the LINQ expression is a <see cref="DateTime"/> (<c>CreatedDate.Date</c>).</summary>
    public static DateTime? DateOnlyToDateTime(DateOnly? date)
        => date?.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);

    /// <summary>Reads an aggregate (MIN/MAX/AVG) into a non-nullable type; null means the input was empty.</summary>
    public static T ReadRequiredAggregate<T>(ValueBuffer valueBuffer, int index)
        => valueBuffer[index] is T value ? value : throw new InvalidOperationException("Sequence contains no elements.");

    /// <summary>
    /// A group's key read into a non-nullable type whose default is also a real key (Sunday, midnight's hour): a null
    /// key fails instead of reading as another group's.
    /// </summary>
    public static T ReadRequiredKey<T>(T? key, string expression)
        where T : struct
        => key ?? throw new InvalidOperationException(
            $"A group's key {expression} is null (the rows without a date, or a subtotal of ROLLUP or CUBE), and reading it as "
            + $"{typeof(T).Name} would make it the group of '{default(T)}'. Group by the nullable value, e.g. "
            + (typeof(T) == typeof(DayOfWeek)
                ? "GroupBy(c => (DayOfWeek?)c.Birthdate.Value.DayOfWeek)"
                : $"GroupBy(c => ({(typeof(T) == typeof(int) ? "int" : typeof(T).Name)}?)c.ClosedAt.Value.Hour)")
            + ", or filter out the rows without a date before grouping.");

    /// <summary>The values of a joined entity, which start at <paramref name="offset"/>.</summary>
    public static ValueBuffer Slice(ValueBuffer valueBuffer, int offset)
    {
        var values = new object?[valueBuffer.Count - offset];
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = valueBuffer[offset + i];
        }

        return new ValueBuffer(values);
    }

    public static TEntity IncludeReference<TEntity, TRelated>(
        QueryContext queryContext,
        TEntity entity,
        TRelated? related,
        INavigationBase navigation,
        bool tracking)
    {
        if (entity == null)
        {
            return entity;
        }

        if (tracking)
        {
            // The state manager fixes up navigations between tracked entities.
            if (related == null)
            {
                queryContext.SetNavigationIsLoaded(entity, navigation);
            }

            return entity;
        }

        if (related != null)
        {
            SetReference(entity, navigation, related);
            if (navigation.Inverse is { } inverse)
            {
                if (inverse.IsCollection)
                {
                    inverse.GetCollectionAccessor()!.Add(related, entity, forMaterialization: true);
                }
                else
                {
                    SetReference(related, inverse, entity);
                }
            }
        }

        return entity;
    }

    public static TEntity IncludeCollection<TEntity, TChild>(
        QueryContext queryContext,
        TEntity entity,
        IReadOnlyList<ValueBuffer>? rows,
        Func<QueryContext, ValueBuffer, TChild> childShaper,
        INavigationBase navigation,
        bool tracking)
    {
        if (entity == null)
        {
            return entity;
        }

        var accessor = navigation.GetCollectionAccessor()!;
        accessor.GetOrCreate(entity, forMaterialization: true);

        foreach (var row in rows ?? [])
        {
            // Materializing a tracked child fixes up both navigations through the state manager.
            var child = childShaper(queryContext, row);

            if (!tracking && child != null)
            {
                if (!accessor.Contains(entity, child))
                {
                    accessor.Add(entity, child, forMaterialization: true);
                }

                if (navigation.Inverse is { IsCollection: false } inverse)
                {
                    SetReference(child, inverse, entity);
                }
            }
        }

        if (tracking)
        {
            queryContext.SetNavigationIsLoaded(entity, navigation);
        }

        return entity;
    }

    /// <summary>A child collection projected without an Include, e.g. <c>Select(a => new { a.Name, a.Contacts })</c>.</summary>
    public static List<TChild> MaterializeCollection<TChild>(
        QueryContext queryContext,
        IReadOnlyList<ValueBuffer>? rows,
        Func<QueryContext, ValueBuffer, TChild> childShaper)
        => (rows ?? []).Select(row => childShaper(queryContext, row)).ToList();

    private static void SetReference(object entity, INavigationBase navigation, object? value)
    {
        if (navigation.PropertyInfo is { CanWrite: true } property)
        {
            property.SetValue(entity, value);
        }
        else if (navigation.FieldInfo is { } field)
        {
            field.SetValue(entity, value);
        }
    }
}
