using System.Collections;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Sussman.EntityFrameworkCore.Salesforce.Query.Expressions.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Metadata.Internal;

namespace Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

/// <summary>A field of a query, found by resolving an expression over the query's shaper.</summary>
/// <param name="Index">Position in the projection, or -1 for derived items such as date functions.</param>
/// <param name="IsOuter">The field belongs to an enclosing query (a correlated reference).</param>
public readonly record struct SoqlFieldReference(SoqlField Field, int Index, bool IsOuter);

/// <summary>
/// Translates expressions over a query's shaper into SOQL nodes. Lambda parameters must already be replaced by the
/// shaper (see <see cref="ReplacingExpressionVisitor"/>), so members resolve through entity shapers and value-buffer
/// reads. Methods return <c>null</c> when an expression can't be translated, which makes EF Core report a clear
/// translation failure.
/// </summary>
/// <param name="reportEnclosingField">
/// Reports a subquery's comparison with the enclosing row's field (see <c>ReportEnclosingField</c>); <paramref name="reportError"/>
/// when not given. A semi-join's condition reports only those, as an alternative translation may follow.
/// </param>
public class SoqlTranslator(
    SoqlExpression soql,
    Func<Expression, ShapedQueryExpression?>? translateSubquery = null,
    Action<string>? reportError = null,
    Action<string>? reportEnclosingField = null)
{
    private readonly Action<string>? _reportEnclosingField = reportEnclosingField ?? reportError;

    private const string HighlightOnlyInResults =
        "EF.Functions.Highlight can only be selected (in the Select of a Search() query): filter and order by the field itself.";

    /// <summary>The collection and the value of a Contains call (<c>c.Interests.Contains(v)</c>, as an instance or extension method).</summary>
    private static (Expression Collection, Expression Item)? MultiSelectContains(MethodCallExpression call)
        => call.Method.Name != nameof(Enumerable.Contains)
            ? null
            : call switch
            {
                { Object: null, Arguments.Count: 2 } => (call.Arguments[0], call.Arguments[1]),
                { Object: not null, Arguments.Count: 1 } => (call.Object, call.Arguments[0]),
                _ => null
            };

    private static bool SameField(SoqlField a, SoqlField b)
        => a.IsPlainField && b.IsPlainField && string.Equals(a.Name, b.Name, StringComparison.OrdinalIgnoreCase) && a.PolymorphicType == b.PolymorphicType;

    /// <summary>Explains why an expression couldn't be translated (shown with EF Core's translation failure).</summary>
    public void Report(string message) => reportError?.Invoke(message);

    private static readonly MethodInfo StringStartsWith = typeof(string).GetMethod(nameof(string.StartsWith), [typeof(string)])!;
    private static readonly MethodInfo StringEndsWith = typeof(string).GetMethod(nameof(string.EndsWith), [typeof(string)])!;
    private static readonly MethodInfo StringContains = typeof(string).GetMethod(nameof(string.Contains), [typeof(string)])!;
    private static readonly MethodInfo StringIsNullOrEmpty = typeof(string).GetMethod(nameof(string.IsNullOrEmpty), [typeof(string)])!;
    private static readonly MethodInfo ObjectEquals = typeof(object).GetMethod(nameof(Equals), [typeof(object), typeof(object)])!;
    private static readonly MethodInfo StringStaticEquals = typeof(string).GetMethod(nameof(string.Equals), [typeof(string), typeof(string)])!;
    private static readonly MethodInfo DateLiteralMethod = typeof(SalesforceDbFunctionsExtensions).GetMethod(nameof(SalesforceDbFunctionsExtensions.DateLiteral))!;
    private static readonly MethodInfo CurrencyMethod = typeof(SalesforceDbFunctionsExtensions).GetMethod(nameof(SalesforceDbFunctionsExtensions.Currency))!;

    /// <summary>
    /// Set when translating a correlated subquery: the outer field and this query's field compared for equality.
    /// </summary>
    public (SoqlField Outer, SoqlField Inner)? Correlation { get; private set; }

    /// <summary>
    /// Greater than zero while translating an operand of OR or NOT. A correlation there would be turned into an
    /// always-true condition and drop the rest of the branch, so it's rejected.
    /// </summary>
    private int _nonConjunctiveDepth;

    /// <summary>Resolves an expression to a field of this query (or of an enclosing query).</summary>
    public SoqlFieldReference? Resolve(Expression expression)
    {
        expression = StripConvert(expression);

        switch (expression)
        {
            case MemberExpression { Expression: { } instance, Member: var member }:
            {
                // ((Account)t.What.Value).Name, (t.What.Value as Account).Name: a field of a polymorphic parent.
                if (instance is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.TypeAs, Operand: var cast } unary
                    && ResolvePolymorphicValue(cast) is var (polymorphicPath, allowed, model))
                {
                    return model.FindEntityType(unary.Type) is { } parentType && allowed.Contains(unary.Type)
                           && parentType.FindProperty(member) is { } parentProperty
                        ? new SoqlFieldReference(
                            SoqlExpression.CreateField(parentProperty, polymorphicPath) with
                            {
                                PolymorphicType = parentType.GetSalesforceObjectName(),
                                PolymorphicPath = polymorphicPath,
                                IsOptional = true
                            },
                            -1,
                            false)
                        : null;
                }

                var inner = StripConvert(instance);

                // c.Birthdate.Value.Year: the nullable field's date part (null when the field is).
                if (inner is MemberExpression { Member.Name: nameof(Nullable<int>.Value), Expression: { } nullableDate }
                    && Nullable.GetUnderlyingType(nullableDate.Type) != null
                    && DatePartFunction(member) != null)
                {
                    inner = StripConvert(nullableDate);
                }

                if (inner is StructuralTypeShaperExpression shaper)
                {
                    return FromShaper(shaper, FindProperty(shaper.StructuralType as IEntityType, member));
                }

                // a.BillingAddress.City: a member of a complex property, read from the entity's value buffer.
                if (ResolveComplexType(inner) is var (complexShaper, complexType))
                {
                    return FromShaper(complexShaper, complexType.FindProperty(member));
                }

                // EF.Functions.ConvertTimezone(a.CreatedDate).Hour => HOUR_IN_DAY(convertTimezone(CreatedDate))
                if (DatePartFunction(member) is var (zonedFunction, zonedType)
                    && inner is MethodCallExpression { Method.Name: nameof(SalesforceDbFunctionsExtensions.ConvertTimezone) } convert
                    && convert.Method.DeclaringType == typeof(SalesforceDbFunctionsExtensions)
                    && Resolve(convert.Arguments[1]) is { IsOuter: false, Field.IsPlainField: true } zoned
                    && Unwrap(zoned.Field.ProviderClrType) is var zonedClrType
                    && (zonedClrType == typeof(DateTime) || zonedClrType == typeof(DateTimeOffset)))
                {
                    return new SoqlFieldReference(
                        zoned.Field with
                        {
                            Name = $"convertTimezone({zoned.Field.Name})",
                            Function = zonedFunction,
                            ProviderClrType = zonedType,
                            Property = null,
                            FunctionOf = zoned.Field.Property,
                            Alias = null,
                            IsOptional = false
                        },
                        -1,
                        false);
                }

                // a.CreatedDate.Year => CALENDAR_YEAR(CreatedDate)
                if (DatePartFunction(member) is var (function, type)
                    && Resolve(inner) is { IsOuter: false, Field.IsPlainField: true } date
                    && IsDateType(date.Field.ProviderClrType)
                    && (Unwrap(date.Field.ProviderClrType) != typeof(DateOnly) || function is not ("DAY_ONLY" or "HOUR_IN_DAY")))
                {
                    return new SoqlFieldReference(
                        date.Field with { Function = function, ProviderClrType = type, Property = null, FunctionOf = date.Field.Property, Alias = null, IsOptional = false },
                        -1,
                        false);
                }

                return null;
            }

            // Highlights exist only in a search's results: not in its WHERE or ORDER BY.
            case MethodCallExpression { Method.Name: nameof(SalesforceDbFunctionsExtensions.Highlight) } highlight
                when highlight.Method.DeclaringType == typeof(SalesforceDbFunctionsExtensions):
                reportError?.Invoke(HighlightOnlyInResults);
                return null;

            // Subtotals exist only as a GroupBy key, and GROUPING only in the grouped Select.
            case MethodCallExpression { Method.Name: nameof(SalesforceDbFunctionsExtensions.Rollup) or nameof(SalesforceDbFunctionsExtensions.Cube) or nameof(SalesforceDbFunctionsExtensions.Grouping) } subtotals
                when subtotals.Method.DeclaringType == typeof(SalesforceDbFunctionsExtensions):
                reportError?.Invoke(subtotals.Method.Name == nameof(SalesforceDbFunctionsExtensions.Grouping)
                    ? "EF.Functions.Grouping can only be selected from a group, e.g. GroupBy(a => EF.Functions.Rollup(a.Industry)).Select(g => new { g.Key, IsSubtotal = EF.Functions.Grouping(g.Key), Count = g.Count() })."
                    : $"EF.Functions.{subtotals.Method.Name} can only be the whole key of GroupBy, e.g. GroupBy(a => EF.Functions.{subtotals.Method.Name}(new {{ a.Industry, a.Type }})).");
                return null;

            // A projected read defaulted when null (a polymorphic parent's non-nullable member): the field it reads.
            case BinaryExpression { NodeType: ExpressionType.Coalesce, Right: DefaultExpression } coalesce:
                return Resolve(coalesce.Left);

            // EF.Functions.ToLabel(a.Industry) => toLabel(Industry); EF.Functions.Format(a.AnnualRevenue) => FORMAT(AnnualRevenue): text.
            case MethodCallExpression { Method.Name: nameof(SalesforceDbFunctionsExtensions.ToLabel) or nameof(SalesforceDbFunctionsExtensions.Format), Method.IsGenericMethod: true } labelOrFormat
                when labelOrFormat.Method.DeclaringType == typeof(SalesforceDbFunctionsExtensions):
            {
                var function = labelOrFormat.Method.Name == nameof(SalesforceDbFunctionsExtensions.ToLabel) ? "toLabel" : "FORMAT";
                if (Resolve(labelOrFormat.Arguments[1]) is { Field.PolymorphicType: not null } polymorphicArgument)
                {
                    reportError?.Invoke(
                        $"EF.Functions.{labelOrFormat.Method.Name} can't be applied to a field of the polymorphic relationship '{polymorphicArgument.Field.PolymorphicPath}' "
                        + "(SOQL doesn't take it inside TYPEOF). Query the parent object itself for it.");
                    return null;
                }

                if (Resolve(labelOrFormat.Arguments[1]) is not { IsOuter: false, Field: { IsPlainField: true, PolymorphicType: null } field })
                {
                    reportError?.Invoke($"EF.Functions.{labelOrFormat.Method.Name} needs a field of the queried object or of a parent, not '{labelOrFormat.Arguments[1]}'.");
                    return null;
                }

                return new SoqlFieldReference(
                    field with { Function = function, Property = null, FunctionOf = field.Property, ProviderClrType = typeof(string), IsOptional = true, Alias = null },
                    -1,
                    false);
            }

            // EF.Functions.Distance(s.Location, lat, lon, unit) => DISTANCE(Location__c, GEOLOCATION(lat, lon), 'km')
            case MethodCallExpression { Method.Name: nameof(SalesforceDbFunctionsExtensions.Distance), Method.IsGenericMethod: true } distance
                when distance.Method.DeclaringType == typeof(SalesforceDbFunctionsExtensions):
                return TranslateDistance(distance);

            case MethodCallExpression call when call.TryGetEFPropertyArguments(out var instance, out var name):
                return StripConvert(instance) is StructuralTypeShaperExpression efShaper
                    ? FromShaper(efShaper, (efShaper.StructuralType as IEntityType)?.FindProperty(name))
                    : null;

            // A group's key that fails when it's null (x.Key after a Select): the key.
            case MethodCallExpression { Method.IsGenericMethod: true } key
                when key.Method.GetGenericMethodDefinition() == SalesforceShaperMethods.ReadRequiredKeyMethod:
                return Resolve(key.Arguments[0]);

            case MethodCallExpression { Method.IsGenericMethod: true } call
                when call.Method.GetGenericMethodDefinition() == SalesforceShaperMethods.ReadValueMethod
                     && call.Arguments[0] is ProjectionBindingExpression { QueryExpression: SoqlExpression owner }
                     && call.Arguments[1] is ConstantExpression { Value: int index }:
                if (owner.QueryId == soql.QueryId && index < soql.Projection.Count && soql.Projection[index].Function == "highlight")
                {
                    reportError?.Invoke(HighlightOnlyInResults);
                    return null;
                }

                return owner.QueryId == soql.QueryId && index < soql.Projection.Count
                    ? new SoqlFieldReference(soql.Projection[index], index, false)
                    : null;

            default:
                return null;
        }
    }

    private SoqlFieldReference? TranslateDistance(MethodCallExpression distance)
    {
        if (ResolveComplexType(StripConvert(distance.Arguments[1])) is not var (shaper, complexType)
            || complexType.ComplexProperty.GetSalesforceCompoundFieldName() is not { } compound)
        {
            reportError?.Invoke(
                $"EF.Functions.Distance needs a geolocation (a SalesforceGeolocation property, or a complex property mapped with "
                + $"HasSalesforceGeolocation or HasSalesforceFieldPrefix) of the queried entity, not '{distance.Arguments[1]}'.");
            return null;
        }

        // The geolocation's path (a parent's: Account.Location__c), from one of its members'.
        var path = complexType.GetProperties().FirstOrDefault() is { } member && FromShaper(shaper, member) is { Field.Name: var memberName }
                   && memberName.LastIndexOf('.') is var dot and > 0
            ? memberName[..(dot + 1)]
            : "";

        var arguments = distance.Arguments.Skip(2).Select(a => TranslateValue(a, null)).ToList();
        if (arguments.Any(a => a is not SoqlValue))
        {
            reportError?.Invoke("EF.Functions.Distance's point and unit must be constants or variables: SOQL's GEOLOCATION takes literals.");
            return null;
        }

        return new SoqlFieldReference(
            new SoqlField($"{path}{compound}, GEOLOCATION({{0}}, {{1}}), {{2}}", typeof(double), null)
            {
                Function = "DISTANCE",
                Arguments = arguments.Cast<SoqlValue>().ToList(),
                IsOptional = true
            },
            -1,
            false);
    }

    /// <summary>For <c>a.BillingAddress</c> (possibly nested), the entity shaper and the complex type.</summary>
    private static (StructuralTypeShaperExpression Shaper, IComplexType ComplexType)? ResolveComplexType(Expression expression)
    {
        if (expression is not MemberExpression { Expression: { } instance, Member: var member })
        {
            return null;
        }

        var inner = StripConvert(instance);
        if (inner is StructuralTypeShaperExpression { StructuralType: IEntityType entityType } shaper)
        {
            return entityType.FindComplexProperty(member) is { } complexProperty ? (shaper, complexProperty.ComplexType) : null;
        }

        return ResolveComplexType(inner) is var (outerShaper, outerType) && outerType.FindComplexProperty(member) is { } nested
            ? (outerShaper, nested.ComplexType)
            : null;
    }

    private static SoqlNode TranslateEntityTypeCheck(IEntityType entityType, SoqlEntityBlock? block, Type type)
    {
        var path = block?.Path;

        // A polymorphic parent is always loaded as the hierarchy's root (TYPEOF can't read its record type).
        if (block?.PolymorphicType is { } polymorphicType)
        {
            return type.IsAssignableFrom(entityType.ClrType) ? PolymorphicTypeCheck(path!, polymorphicType) : new SoqlBool(false);
        }

        if (type.IsAssignableFrom(entityType.ClrType))
        {
            // A parent restricted to record types is null (absent) for others.
            return path == null
                ? new SoqlBool(true)
                : Metadata.Internal.SalesforceRecordTypes.Filter(entityType) is { } filter
                    ? RecordTypeCheck(path + ".", filter, equal: true)
                    : ParentExists(path);
        }

        var matched = entityType.GetDerivedTypes().Where(t => !t.IsAbstract() && type.IsAssignableFrom(t.ClrType)).ToList();
        var recordTypes = matched.Select(t => t.GetSalesforceRecordType()).OfType<string>().ToList();
        if (matched.Count == 0 || recordTypes.Count != matched.Count)
        {
            // Not an entity type below this one (or, invalid, one without a record type).
            return new SoqlBool(false);
        }

        return RecordTypeCheck(path == null ? "" : path + ".", recordTypes, equal: true);

        static SoqlNode ParentExists(string parentPath)
            => new SoqlBinary("!=", new SoqlField(parentPath + ".Id", typeof(string), null), new SoqlValue(Expression.Constant(null, typeof(string)), null));
    }

    /// <summary>A property of the entity type, or (for <c>((EnterpriseAccount)a).Tier</c>) of one of its derived types.</summary>
    private static IProperty? FindProperty(IEntityType? entityType, MemberInfo member)
        => entityType?.FindProperty(member)
           ?? entityType?.GetDerivedTypes()
               .Where(d => member.DeclaringType != null && member.DeclaringType.IsAssignableFrom(d.ClrType))
               .Select(d => d.FindProperty(member))
               .FirstOrDefault(p => p != null);

    private SoqlFieldReference? FromShaper(StructuralTypeShaperExpression shaper, IProperty? property)
    {
        if (property == null
            || shaper.ValueBufferExpression is not ProjectionBindingExpression { Index: { } offset, QueryExpression: SoqlExpression owner })
        {
            return null;
        }

        var isOuter = owner.QueryId != soql.QueryId;
        var projection = isOuter ? owner.Projection : soql.Projection;
        var block = (isOuter ? owner : soql).FindBlock(offset);
        var position = block == null ? property.GetIndex() : Metadata.Internal.SalesforceRecordTypes.Position(block.EntityType, property);
        if (position < 0)
        {
            return null;
        }

        var index = offset + position;

        // The projection no longer contains the entity (e.g. after an aggregate Select).
        return index < projection.Count && projection[index].Property == property
            ? new SoqlFieldReference(projection[index], index, isOuter)
            : null;
    }

    /// <summary>
    /// <c>t.What.Value</c> for a polymorphic lookup property of the queried entity: the relationship path (<c>What</c>),
    /// the allowed parent types, and the model.
    /// </summary>
    private (string Path, IReadOnlyCollection<Type> Allowed, IModel Model)? ResolvePolymorphicValue(Expression expression)
    {
        if (StripConvert(expression) is not MemberExpression { Member.Name: "Value", Expression: MemberExpression { Member: var unionMember, Expression: { } instance } }
            || StripConvert(instance) is not StructuralTypeShaperExpression
            {
                StructuralType: IEntityType entityType,
                ValueBufferExpression: ProjectionBindingExpression { Index: 0, QueryExpression: SoqlExpression owner }
            }
            || owner.QueryId != soql.QueryId
            || Metadata.Internal.SalesforcePolymorphicProperty.For(entityType).FirstOrDefault(p => p.Property.Name == unionMember.Name) is not { } polymorphic)
        {
            return null;
        }

        var foreignKey = entityType.FindProperty(polymorphic.ForeignKeyPropertyName)!.GetContainingForeignKeys().First();
        return (foreignKey.GetSalesforceParentRelationshipName(), polymorphic.Types, entityType.Model);
    }

    /// <summary>The lookup's Id (<c>t.WhoId</c>) of a polymorphic parent (<c>t.Who.Value</c>), or null for another expression.</summary>
    private MemberExpression? PolymorphicKey(Expression expression)
    {
        if (ResolvePolymorphicValue(expression) == null)
        {
            return null;
        }

        var union = (MemberExpression)((MemberExpression)StripConvert(expression)).Expression!;
        var entityType = (IEntityType)((StructuralTypeShaperExpression)StripConvert(union.Expression!)).StructuralType;
        var name = Metadata.Internal.SalesforcePolymorphicProperty.For(entityType).First(p => p.Property.Name == union.Member.Name).ForeignKeyPropertyName;
        return entityType.FindProperty(name)?.PropertyInfo is { } key ? Expression.Property(union.Expression!, key) : null;
    }

    /// <summary><c>t.Who.Value == null</c> is <c>WhoId = null</c>; an entity isn't compared (its type isn't known here).</summary>
    private SoqlNode? ComparePolymorphicValue(MemberExpression key, Expression other, string op)
    {
        if (op is "=" or "!=" && StripConvert(other) is ConstantExpression { Value: null })
        {
            return TranslateComparison(key, Expression.Constant(null, typeof(string)), op);
        }

        reportError?.Invoke(
            $"A polymorphic lookup's Value is compared only with null: compare its Id ('{key.Member.Name}') with the record's, or test the "
            + "parent's object with 'is'.");
        return null;
    }

    /// <summary>The fields a translated condition reads.</summary>
    public static IEnumerable<SoqlField> Fields(SoqlNode node)
        => node switch
        {
            SoqlField field => [field],
            SoqlBinary binary => Fields(binary.Left).Concat(Fields(binary.Right)),
            SoqlNot not => Fields(not.Operand),
            SoqlLike like => [like.Field],
            SoqlIn @in => [@in.Field],
            SoqlIncludes includes => [includes.Field],
            SoqlInParameter inParameter => [inParameter.Field],
            SoqlInLiterals literals => [literals.Field],
            SoqlSemiJoin semiJoin => [semiJoin.Field],
            SoqlPolymorphicComparison polymorphic => Fields(polymorphic.Comparison),
            SoqlSumComparison sum => Fields(sum.Comparison),
            _ => []
        };

    /// <summary>Translates a field of this query (not of an enclosing one).</summary>
    public SoqlField? TranslateField(Expression expression)
        => Resolve(expression) is { IsOuter: false } reference ? reference.Field : null;

    /// <summary>Translates a boolean predicate.</summary>
    public SoqlNode? TranslatePredicate(Expression expression)
    {
        expression = StripConvert(expression);

        // "".Contains("a"), fallback == dept (from a conditional's branches): known now, or when the query runs.
        if (expression.Type == typeof(bool) && expression is not (ConstantExpression or QueryParameterExpression)
            && ParameterValueExpression.IsQueryIndependent(expression))
        {
            return TranslateValueCondition(expression);
        }

        // (a.Site == null ? a.Name : a.Site) == "x", string.IsNullOrEmpty(c ? a.Name : a.Site): the condition in each branch.
        if (expression is BinaryExpression { NodeType: not (ExpressionType.AndAlso or ExpressionType.OrElse) } or MethodCallExpression
            && expression.Type == typeof(bool)
            && ConditionalFinder.Find(expression) is { } lifted)
        {
            return TranslateConditional(lifted.Test, ReplaceNode(expression, lifted, lifted.IfTrue), ReplaceNode(expression, lifted, lifted.IfFalse));
        }

        switch (expression)
        {
            case ConstantExpression { Value: bool value }:
                return new SoqlBool(value);

            // a is EnterpriseAccount (a record type hierarchy) => RecordType.DeveloperName = 'Enterprise'
            case TypeBinaryExpression { NodeType: ExpressionType.TypeIs, Expression: var tested, TypeOperand: var type }
                when StripConvert(tested) is StructuralTypeShaperExpression
                {
                    StructuralType: IEntityType entityType,
                    ValueBufferExpression: ProjectionBindingExpression { Index: { } offset, QueryExpression: SoqlExpression owner }
                } && owner.QueryId == soql.QueryId:
                return TranslateEntityTypeCheck(entityType, soql.FindBlock(offset), type);

            // t.What.Value is Account => What.Type = 'Account'
            case TypeBinaryExpression { NodeType: ExpressionType.TypeIs, Expression: var tested, TypeOperand: var type }
                when ResolvePolymorphicValue(tested) is var (path, allowed, model):
                // Every allowed type the tested type matches (several for a base class or object; none: never true).
                return allowed.Where(type.IsAssignableFrom)
                    .Select(model.FindEntityType)
                    .OfType<IEntityType>()
                    .Select(parentType => PolymorphicTypeCheck(path, parentType.GetSalesforceObjectName()))
                    .Aggregate((SoqlNode?)null, (or, check) => or == null ? check : new SoqlBinary("OR", or, check))
                       ?? new SoqlBool(false);

            case QueryParameterExpression parameter when parameter.Type == typeof(bool):
                return new SoqlBoolParameter(parameter);

            case BinaryExpression { NodeType: ExpressionType.AndAlso or ExpressionType.OrElse } logical:
            {
                var isAnd = logical.NodeType == ExpressionType.AndAlso;
                var (left, right) = isAnd
                    ? (TranslatePredicate(logical.Left), TranslatePredicate(logical.Right))
                    : NonConjunctive(() => (TranslatePredicate(logical.Left), TranslatePredicate(logical.Right)));
                if (left == null || right == null)
                {
                    return null;
                }

                return Combine(isAnd, left, right);
            }

            case BinaryExpression binary when ComparisonOperator(binary.NodeType) is { } op:
                return TranslateComparison(binary, op);

            // (c.DoNotCall ?? false), c.DoNotCall.GetValueOrDefault(): as compared with true.
            case BinaryExpression { NodeType: ExpressionType.Coalesce } boolCoalesce when boolCoalesce.Type == typeof(bool):
                return TranslateComparison(boolCoalesce, Expression.Constant(true), "=");

            // p.UnitsInStock >= 20 ? false : true => NOT (UnitsInStock >= 20)
            case ConditionalExpression conditional when conditional.Type == typeof(bool) || conditional.Type == typeof(bool?):
                return TranslateConditional(conditional.Test, conditional.IfTrue, conditional.IfFalse);

            // The null branch EF Core makes of a member of a null ((x ? (DateTime?)null : a.Founded).Value.Year == 2024 is
            // x ? null : a.Founded.Year == 2024): a comparison of a null, false as C#'s lifted comparisons are (and so its
            // negation true, as for a null field).
            case ConstantExpression { Value: null } when expression.Type == typeof(bool?):
                return new SoqlBool(false);

            case UnaryExpression { NodeType: ExpressionType.Not } not:
            {
                // !a.IsActive => IsActive = FALSE (reads better and avoids NOT on a bare field)
                if (TranslateField(not.Operand) is { } boolField && IsBoolean(boolField))
                {
                    return Polymorphic(boolField, new SoqlBinary("=", boolField, new SoqlValue(Expression.Constant(false), boolField.Property)), nullMatches: false);
                }

                return NonConjunctive(() => TranslatePredicate(not.Operand)) is { } operand && Negate(operand) is { } negated
                    ? NoSemiJoinUnderOr(negated)
                    : null;
            }

            case MethodCallExpression call:
                // EF.Property<bool>(p, "Discontinued") as a whole condition: a bare boolean member.
                return TranslateMethodCall(call)
                       ?? (Unwrap(call.Type) == typeof(bool) && TranslateField(call) is { } boolMember && IsBoolean(boolMember)
                           ? Polymorphic(boolMember, new SoqlBinary("=", boolMember, new SoqlValue(Expression.Constant(true), boolMember.Property)), nullMatches: false)
                           : null);

            default:
                // A bare boolean member: a.IsActive => IsActive = TRUE
                if (TranslateField(expression) is { } field && IsBoolean(field))
                {
                    return Polymorphic(field, new SoqlBinary("=", field, new SoqlValue(Expression.Constant(true), field.Property)), nullMatches: false);
                }

                return null;
        }
    }

    private static bool IgnoresCase(Expression comparison)
        => StripConvert(comparison) is ConstantExpression { Value: StringComparison value }
           && value is StringComparison.OrdinalIgnoreCase or StringComparison.CurrentCultureIgnoreCase or StringComparison.InvariantCultureIgnoreCase;

    /// <summary>Why a StringComparison can't be translated: case-sensitive, or not known before the query runs.</summary>
    private static string CaseComparisonError(Expression comparison, string method)
        => StripConvert(comparison) is ConstantExpression
            ? $"SOQL compares text case-insensitively, so a case-sensitive {method} can't be translated: use StringComparison.OrdinalIgnoreCase "
              + "(or no comparison), or compare on the client."
            : $"The StringComparison of {method} must be written in the query (e.g. StringComparison.OrdinalIgnoreCase), not passed in a variable: "
              + "SOQL can only compare case-insensitively, which has to be known when the query is translated.";

    /// <summary>AND / OR, folding constant conditions.</summary>
    private static SoqlNode Combine(bool isAnd, SoqlNode left, SoqlNode right)
        => (left, right) switch
        {
            (SoqlBool l, _) => l.Value == isAnd ? right : l,
            (_, SoqlBool r) => r.Value == isAnd ? left : r,

            // A multi-select picklist's INCLUDES ('a') OR INCLUDES ('b') is INCLUDES ('a', 'b'), and EXCLUDES ('a')
            // AND EXCLUDES ('b') is EXCLUDES ('a', 'b').
            (SoqlIncludes l, SoqlIncludes r) when l.Excludes == r.Excludes && l.Excludes == isAnd && SameField(l.Field, r.Field)
                => l with { Values = [..l.Values, ..r.Values] },
            _ => new SoqlBinary(isAnd ? "AND" : "OR", left, right)
        };

    /// <summary>
    /// The condition that holds exactly when a translated condition doesn't (SOQL's NOT, simplified). A translated
    /// condition holds as in LINQ, but Salesforce's range comparisons of a null number, date or date/time are unknown
    /// rather than false, and so is their NOT (as in SQL; text ranges aren't, a null sorting first). Where a NOT would
    /// cover one, it's pushed into the comparison, which then also matches the nulls: <c>!(o.Amount &gt; 5)</c> is
    /// <c>Amount &lt;= 5 OR Amount = null</c>, and <c>!(a &amp;&amp; b)</c> <c>!a OR !b</c> (De Morgan).
    /// </summary>
    private SoqlNode? Negate(SoqlNode node)
        => node switch
        {
            // NOT (F <= v OR F = null), a negated range negated again: F > v (for a null F it's unknown, so not true). Not
            // for text, where F <= v holds for a null F.
            SoqlBinary
            {
                Operator: "OR",
                Left: SoqlBinary { Operator: "<" or "<=" or ">" or ">=", Left: SoqlField field } range,
                Right: SoqlBinary { Operator: "=", Left: SoqlField nullField, Right: SoqlValue { Value: ConstantExpression { Value: null } } }
            } when HasUnknownRanges(field) && nullField == NullCheckField(field)
                => range with { Operator = Complement(range.Operator) },
            // The same with a value that may be null when the query runs: NOT (NOT (F > :v) OR F = null) is F > :v.
            SoqlBinary
            {
                Operator: "OR",
                Left: SoqlNot { Operand: SoqlBinary { Operator: "<" or "<=" or ">" or ">=", Left: SoqlField field } range },
                Right: SoqlBinary { Operator: "=", Left: SoqlField nullField, Right: SoqlValue { Value: ConstantExpression { Value: null } } }
            } when HasUnknownRanges(field) && nullField == NullCheckField(field)
                => range,
            // = with a date literal is a range (unknown for a null), != has the nulls: NOT (F = TODAY) is F != TODAY.
            SoqlBinary { Operator: "=" or "!=", Left: SoqlField, Right: SoqlDateLiteral } dated
                => dated with { Operator = dated.Operator == "=" ? "!=" : "=" },
            SoqlBinary { Operator: "AND" or "OR" } logical when MayBeUnknown(logical)
                => Negate(logical.Left) is { } left && Negate(logical.Right) is { } right
                    ? Combine(logical.Operator == "OR", left, right)
                    : null,
            SoqlBinary { Operator: "<" or "<=" or ">" or ">=", Left: SoqlField field } range when MayBeUnknown(range)
                => NegateRange(range, field),
            // A SUM read as LINQ's (0 for a group of nulls) is true or false: NOT (Sum < v) is Sum >= v (true for a null v).
            SoqlSumComparison sum => sum with { Negated = !sum.Negated },
            SoqlBool b => new SoqlBool(!b.Value),
            SoqlNot not => not.Operand,
            SoqlIncludes includes => includes with { Excludes = !includes.Excludes },
            SoqlSemiJoin semiJoin => semiJoin with { Negated = !semiJoin.Negated },
            SoqlBoolParameter parameter => new SoqlBoolValue(Expression.Not(parameter.Parameter)),
            SoqlBoolValue value => new SoqlBoolValue(Expression.Not(value.Value)),

            // A checkbox of the queried object itself, which is never null: IsActive = TRUE => IsActive = FALSE.
            SoqlBinary { Operator: "=", Left: SoqlField field, Right: SoqlValue { Value: ConstantExpression { Value: bool value } } }
                when IsBoolean(field) && IsOwnField(field) && field.Property is { IsNullable: false }
                => new SoqlBinary("=", field, new SoqlValue(Expression.Constant(!value), field.Property)),
            _ => new SoqlNot(node)
        };

    /// <summary>
    /// <c>NOT (F &gt; v)</c> for a field that may be null: <c>F &lt;= v OR F = null</c>. A date function's nulls are its
    /// field's (<c>CALENDAR_YEAR(CloseDate) &lt;= 2024 OR CloseDate = null</c>).
    /// </summary>
    private SoqlNode? NegateRange(SoqlBinary range, SoqlField field)
    {
        if (field.Function == "DISTANCE")
        {
            var opposite = range.Operator is "<" or "<=" ? ">" : "<";
            reportError?.Invoke(
                $"SOQL leaves the records without a location out of NOT (DISTANCE(...) {range.Operator} d), which LINQ keeps, and compares "
                + $"DISTANCE only with < and >: write the opposite comparison (EF.Functions.Distance(...) {opposite} d), with || and a null "
                + "check of the location's latitude if records without one should match.");
            return null;
        }

        var nullable = NullCheckField(field);
        var isNull = new SoqlBinary("=", nullable, new SoqlValue(Expression.Constant(null), nullable.Property));

        // A value that's null when the query runs makes the range false (it's sent as such), and its negation true: the
        // complement (F <= :v) would be false too, so the range is negated as written.
        return range.Right is SoqlValue { Value: var value } && MayBeNullValue(value)
            ? Combine(false, new SoqlNot(range), isNull)
            : Combine(false, range with { Operator = Complement(range.Operator) }, isNull);
    }

    /// <summary>
    /// An enum stored as a picklist: as its names (without a value converter, or converted to text), not converted to a
    /// number (<c>HasConversion&lt;int&gt;()</c>, a number field).
    /// </summary>
    private static bool IsPicklistEnum(SoqlField? field)
        => field?.Property is { } property
           && Unwrap(property.ClrType).IsEnum
           && Unwrap(property.GetTypeMapping().Converter?.ProviderClrType ?? property.ClrType) is var stored
           && (stored == typeof(string) || stored.IsEnum);

    /// <summary>A property's path from its entity: <c>BillingAddress.CountryCode</c> for a complex type's member.</summary>
    private static string MemberPath(IReadOnlyProperty property)
    {
        var path = property.Name;
        for (var type = property.DeclaringType; type is IReadOnlyComplexType complex; type = complex.ComplexProperty.DeclaringType)
        {
            path = complex.ComplexProperty.Name + "." + path;
        }

        return path;
    }

    /// <summary>Whether a compared value can be null: a null constant, or a parameter or computed value of a nullable type.</summary>
    private static bool MayBeNullValue(Expression value)
        => value is ConstantExpression constant
            ? constant.Value == null
            : !value.Type.IsValueType || Nullable.GetUnderlyingType(value.Type) != null;

    /// <summary>
    /// The field whose null makes a range comparison of <paramref name="field"/> unknown: a date function's (the date
    /// functions are the only ones in filters, besides DISTANCE).
    /// </summary>
    private static SoqlField NullCheckField(SoqlField field)
        => field switch
        {
            { IsAggregate: true } or { Function: null } => field,
            _ => field with
            {
                Function = null,
                Name = field.Name.StartsWith("convertTimezone(", StringComparison.Ordinal) ? field.Name["convertTimezone(".Length..^1] : field.Name,
                ProviderClrType = typeof(DateTime?),
                Alias = null
            }
        };

    /// <summary>
    /// Whether Salesforce may evaluate a condition as unknown (neither true nor false), which its NOT leaves unknown: a
    /// range comparison (<c>&lt;</c>, <c>&gt;</c>, ...) of a number, date, date/time or time that can be null (a nullable
    /// property, a parent's field, a function of one), or <c>=</c> with a date literal (<c>= THIS_MONTH</c>). Other equality
    /// (<c>=</c>, <c>!=</c>, <c>IN</c>) and text ranges are never unknown in Salesforce (checked in an org).
    /// </summary>
    private bool MayBeUnknown(SoqlNode node)
        => node switch
        {
            SoqlBinary { Operator: "AND" or "OR" } logical => MayBeUnknown(logical.Left) || MayBeUnknown(logical.Right),
            SoqlNot not => MayBeUnknown(not.Operand),
            // SUM(Amount) > 5 is unknown for a group of nulls; negated, the comparison is turned around instead.
            SoqlSumComparison => true,
            SoqlBinary { Operator: "<" or "<=" or ">" or ">=", Left: SoqlField field } => HasUnknownRanges(field) && MayBeNull(field, soql),
            SoqlBinary { Operator: "=", Left: SoqlField field, Right: SoqlDateLiteral } => MayBeNull(field, soql),
            _ => false
        };

    /// <summary>Types whose range comparisons Salesforce evaluates as unknown for a null: numbers, dates, date/times, times.</summary>
    internal static bool HasUnknownRanges(SoqlField field)
        => Unwrap(field.ProviderClrType) is var type
           && (type == typeof(int) || type == typeof(long) || type == typeof(short) || type == typeof(byte) || type == typeof(sbyte)
               || type == typeof(uint) || type == typeof(ulong) || type == typeof(ushort)
               || type == typeof(decimal) || type == typeof(double) || type == typeof(float)
               || type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(DateOnly)
               || type == typeof(TimeOnly) || type == typeof(TimeSpan) || field.IsDayInWeek);

    /// <summary>
    /// Whether a field of <paramref name="query"/> can read as null: anything but the key and a non-nullable value-type
    /// property of the queried object itself (a reference type's nullability annotation isn't enforced when values are
    /// read, so <c>string Title = null!</c> can hold a null), and counts. A field of a parent (which may be missing, or not
    /// visible to the user), a function of a field (whose property isn't kept), other aggregates and the grouped fields of a
    /// ROLLUP or CUBE (null in the subtotal rows) can.
    /// </summary>
    internal static bool MayBeNull(SoqlField field, SoqlExpression query)
        => field switch
        {
            { IsAggregate: true, Function: "COUNT" or "COUNT_DISTINCT" } => false,
            { IsAggregate: true } => true,
            _ when query.GroupByModifier != null
                   && query.GroupBy.Any(g => string.Equals(g.Expression, field.Expression, StringComparison.OrdinalIgnoreCase)) => true,
            { Property: { IsNullable: false } property, IsOptional: false, PolymorphicType: null, RecordTypes: null }
                when !field.Name.Contains('.') && (property.IsPrimaryKey() || (property.ClrType.IsValueType && Nullable.GetUnderlyingType(property.ClrType) == null))
                => false,
            _ => true
        };

    private static string Complement(string op)
        => op switch
        {
            ">" => "<=",
            ">=" => "<",
            "<" => ">=",
            "<=" => ">",
            _ => throw new ArgumentOutOfRangeException(nameof(op), op, null)
        };

    /// <summary>A plain field of the queried object, not read through a (possibly absent) parent.</summary>
    private static bool IsOwnField(SoqlField field)
        => field is { IsPlainField: true, IsOptional: false, PolymorphicType: null, RecordTypes: null } && !field.Name.Contains('.');

    /// <summary>
    /// <c>test ? whenTrue : whenFalse</c> for boolean branches: <c>(test AND whenTrue) OR (NOT test AND whenFalse)</c>,
    /// only the chosen branch when the test is constant.
    /// </summary>
    private SoqlNode? TranslateConditional(Expression test, Expression whenTrue, Expression whenFalse)
    {
        var condition = NonConjunctive(() => TranslatePredicate(test));
        switch (condition)
        {
            case null:
                reportError?.Invoke($"The condition of a ?: ('{test}') can't be translated, so neither can the ?:.");
                return null;
            case SoqlBool constant:
                return TranslatePredicate(constant.Value ? whenTrue : whenFalse);
        }

        var (ifTrue, ifFalse) = NonConjunctive(() => (TranslatePredicate(whenTrue), TranslatePredicate(whenFalse)));
        return ifTrue == null || ifFalse == null
            ? null
            : Negate(condition) is { } notCondition
                ? NoSemiJoinUnderOr(Combine(false, Combine(true, condition, ifTrue), Combine(true, notCondition, ifFalse)))
                : null;
    }

    /// <summary>
    /// Salesforce rejects a semi-join or anti-join (<c>Id IN (SELECT ...)</c>) inside OR, which expanding a ?: or a
    /// comparison of conditions produces when one reads a subquery.
    /// </summary>
    private SoqlNode? NoSemiJoinUnderOr(SoqlNode node)
    {
        if (!SemiJoinUnderOr(node, underOr: false))
        {
            return node;
        }

        reportError?.Invoke(
            "SOQL doesn't allow a subquery (Any(), or Contains over a query) inside OR, which a ?: or a comparison of conditions over one "
            + "needs: write the condition with && and || keeping the subquery out of OR, or filter on the client.");
        return null;

        static bool SemiJoinUnderOr(SoqlNode node, bool underOr)
            => node switch
            {
                SoqlSemiJoin => underOr,
                SoqlBinary { Operator: "OR" } or => SemiJoinUnderOr(or.Left, true) || SemiJoinUnderOr(or.Right, true),
                SoqlBinary binary => SemiJoinUnderOr(binary.Left, underOr) || SemiJoinUnderOr(binary.Right, underOr),
                SoqlNot not => SemiJoinUnderOr(not.Operand, underOr),
                _ => false
            };
    }

    /// <summary>A condition that reads nothing of the query: evaluated now, or (with parameters) when the query runs.</summary>
    private SoqlNode? TranslateValueCondition(Expression expression)
    {
        expression = NullPropagator.Instance.Visit(expression)!;
        if (expression is ConstantExpression { Value: bool known })
        {
            return new SoqlBool(known);
        }

        if (ParameterValueExpression.IsComputedValue(expression))
        {
            return new SoqlBoolValue(expression);
        }

        try
        {
            return new SoqlBool(Expression.Lambda<Func<bool>>(expression).Compile(preferInterpretation: true)());
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            reportError?.Invoke($"'{expression}' couldn't be evaluated: {e.Message}");
            return null;
        }
    }

    /// <summary>
    /// Members and methods of a null value are null, as a field's are in a filter, where LINQ to objects would throw: the
    /// null branch of <c>(a.Name == "x" ? null : a.Site).StartsWith("P")</c> (the condition over each branch is translated),
    /// also when the branch is a variable that's null when the query runs.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A condition of a null string (<c>StartsWith</c>, <c>Contains</c>, ...) is false, and its negation true, as <c>LIKE</c>
    /// and <c>NOT ... LIKE</c> of a null text field are in Salesforce (checked in an org). <c>Equals</c> of a null is whether
    /// the argument is null, as <c>c.LastName.Equals(name)</c> is <c>LastName = null</c> for a null name.
    /// </para>
    /// <para>
    /// A null value of a non-nullable type (<c>((DateTime?)null).Value.Year</c>) is null in a comparison, which is then
    /// lifted as C# lifts comparisons of nullable values (<c>==</c> false, <c>!=</c> true, ranges false), as EF Core's
    /// relational providers compare a null. Only reference types propagate: methods of a <see cref="Nullable{T}"/> work on
    /// a null (<c>n.Equals(null)</c>, <c>n.HasValue</c>), except its <c>Value</c>.
    /// </para>
    /// </remarks>
    private sealed class NullPropagator : ExpressionVisitor
    {
        public static readonly NullPropagator Instance = new();

        public override Expression? Visit(Expression? node)
            => node is null or LambdaExpression || node.NodeType == ExpressionType.Extension ? node : base.Visit(node);

        /// <summary>A null known now: a null constant, or a null of a non-nullable type (<see cref="NullOf"/>).</summary>
        private static bool IsNull(Expression expression)
            => StripConvert(expression) is ConstantExpression { Value: null };

        /// <summary>
        /// A null of any type: <c>(T)(T?)null</c> for a non-nullable value type, which only a comparison (or a member of it)
        /// reads, lifted.
        /// </summary>
        private static Expression NullOf(Type type)
            => type == typeof(bool) ? Expression.Constant(false)
                : !type.IsValueType || Nullable.GetUnderlyingType(type) != null ? Expression.Constant(null, type)
                : Expression.Convert(Expression.Constant(null, typeof(Nullable<>).MakeGenericType(type)), type);

        private static bool CanBeNull(Type type)
            => !type.IsValueType || Nullable.GetUnderlyingType(type) != null;

        private static Expression IsNullCheck(Expression value)
            => !value.Type.IsValueType ? Expression.ReferenceEqual(value, Expression.Constant(null, value.Type))
                : Nullable.GetUnderlyingType(value.Type) != null ? Expression.Not(Expression.Property(value, nameof(Nullable<int>.HasValue)))
                : IsNull(value) ? Expression.Constant(true) : Expression.Constant(false);

        /// <summary>Whether a member or method of <paramref name="receiver"/> propagates its null.</summary>
        private static bool Propagates(Expression receiver, System.Reflection.MemberInfo member)
            => Nullable.GetUnderlyingType(receiver.Type) != null
                ? member.Name == nameof(Nullable<int>.Value) && IsNull(receiver)
                : !receiver.Type.IsValueType || IsNull(receiver);

        protected override Expression VisitMember(MemberExpression node)
        {
            var visited = (MemberExpression)base.VisitMember(node);
            if (visited.Expression is not { } receiver || !Propagates(receiver, visited.Member))
            {
                return visited;
            }

            return IsNull(receiver)
                ? NullOf(visited.Type)
                : Guarded(receiver, value => visited.Update(value), NullOf(visited.Type));
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            var visited = (MethodCallExpression)base.VisitMethodCall(node);
            if (visited.Object is not { } receiver || !Propagates(receiver, visited.Method))
            {
                return visited;
            }

            // null.Equals(x): whether x is null, as a null field compared with x is.
            if (visited is { Method.Name: nameof(Equals), Arguments: [var argument] })
            {
                if (IsNull(receiver))
                {
                    return IsNullCheck(argument);
                }

                var bound = Expression.Variable(argument.Type, "argument");
                return Expression.Block(
                    [bound],
                    Expression.Assign(bound, argument),
                    Guarded(receiver, value => visited.Update(value, [bound]), IsNullCheck(bound)));
            }

            return IsNull(receiver)
                ? NullOf(visited.Type)
                : Guarded(receiver, value => visited.Update(value, visited.Arguments), NullOf(visited.Type));
        }

        /// <summary>
        /// A member of a variable's value, which may be null when the query runs: checked then, the value read once.
        /// Constants that aren't null need no check, and nor does a result that can't hold the null (a non-nullable value).
        /// </summary>
        private static Expression Guarded(Expression receiver, Func<Expression, Expression> access, Expression whenNull)
        {
            if (StripConvert(receiver) is ConstantExpression || receiver.Type.IsValueType || whenNull is UnaryExpression)
            {
                return access(receiver);
            }

            var value = Expression.Variable(receiver.Type, "value");
            var accessed = access(value);
            return Expression.Block(
                [value],
                Expression.Assign(value, receiver),
                Expression.Condition(
                    Expression.ReferenceEqual(value, Expression.Constant(null, receiver.Type)),
                    whenNull.Type == accessed.Type ? whenNull : Expression.Convert(whenNull, accessed.Type),
                    accessed));
        }

        protected override Expression VisitUnary(UnaryExpression node)
        {
            var visited = (UnaryExpression)base.VisitUnary(node);
            return visited.NodeType is ExpressionType.Convert or ExpressionType.ConvertChecked or ExpressionType.Negate or ExpressionType.Not
                   && visited.Operand.Type.IsValueType && !CanBeNull(visited.Operand.Type) && IsNull(visited.Operand) && visited.Type != typeof(bool)
                ? NullOf(visited.Type)
                : visited;
        }

        protected override Expression VisitBinary(BinaryExpression node)
        {
            var visited = (BinaryExpression)base.VisitBinary(node);
            if (visited.NodeType is ExpressionType.AndAlso or ExpressionType.OrElse or ExpressionType.Coalesce
                || !(IsLiftedNull(visited.Left) || IsLiftedNull(visited.Right)))
            {
                return visited;
            }

            // ((DateTime?)null).Value.Year == 2000: the comparison of a null, lifted.
            var type = typeof(Nullable<>).MakeGenericType(visited.Left.Type);
            Expression Lift(Expression operand)
                => IsLiftedNull(operand) ? Expression.Constant(null, type) : Expression.Convert(operand, type);
            return visited.NodeType switch
            {
                ExpressionType.Equal or ExpressionType.NotEqual or ExpressionType.LessThan or ExpressionType.LessThanOrEqual
                    or ExpressionType.GreaterThan or ExpressionType.GreaterThanOrEqual
                    when visited.Left.Type == visited.Right.Type
                    => Expression.MakeBinary(visited.NodeType, Lift(visited.Left), Lift(visited.Right), liftToNull: false, method: null),
                // Arithmetic of a null is null.
                _ when visited.Type.IsValueType && !CanBeNull(visited.Type) && visited.Type != typeof(bool) => NullOf(visited.Type),
                _ => visited
            };

            static bool IsLiftedNull(Expression operand)
                => operand.Type.IsValueType && !CanBeNull(operand.Type) && IsNull(operand);
        }
    }

    /// <summary>
    /// The first conditional (<c>?:</c>) in a condition that reads the query, outside lambdas: the condition is then
    /// translated as the conditional's test choosing between the condition over each branch.
    /// </summary>
    private sealed class ConditionalFinder : ExpressionVisitor
    {
        private ConditionalExpression? _found;

        public static ConditionalExpression? Find(Expression expression)
        {
            var finder = new ConditionalFinder();
            finder.Visit(expression);
            return finder._found;
        }

        public override Expression? Visit(Expression? node)
        {
            if (_found != null || node == null || node is LambdaExpression || node.NodeType == ExpressionType.Extension)
            {
                return node;
            }

            // flag ? "x" : "y" over parameters only is a value.
            if (node is ConditionalExpression conditional && !ParameterValueExpression.IsQueryIndependent(conditional))
            {
                _found = conditional;
                return node;
            }

            return base.Visit(node);
        }
    }

    /// <summary>The expression with one of its nodes (found by reference) replaced, converted to its type.</summary>
    private static Expression ReplaceNode(Expression expression, Expression target, Expression replacement)
        => new NodeReplacer(target, replacement.Type == target.Type ? replacement : Expression.Convert(replacement, target.Type)).Visit(expression)!;

    private sealed class NodeReplacer(Expression target, Expression replacement) : ExpressionVisitor
    {
        public override Expression? Visit(Expression? node)
            => ReferenceEquals(node, target) ? replacement
                : node is null or LambdaExpression || node.NodeType == ExpressionType.Extension ? node
                : base.Visit(node);
    }

    private SoqlNode? TranslateComparison(BinaryExpression binary, string op)
    {
        var (left, right) = (StripConvert(binary.Left), StripConvert(binary.Right));
        if (op is "=" or "!=")
        {
            // c.GetType() == typeof(Customer) for an entity type without derived types: known now.
            if ((TranslateGetTypeComparison(left, right) ?? TranslateGetTypeComparison(right, left)) is { } sameType)
            {
                return new SoqlBool(sameType == (op == "="));
            }

            if (left.Type == typeof(bool) && right.Type == typeof(bool) && !IsFieldValueComparison(left, right))
            {
                return TranslateBooleanEquality(left, right, op);
            }
        }

        return TranslateComparison(binary.Left, binary.Right, op);
    }

    /// <summary>A field compared with a value (<c>a.IsActive == flag</c>), which the general comparison translates.</summary>
    private bool IsFieldValueComparison(Expression left, Expression right)
        => (Resolve(left) != null && TranslateValue(right, null) != null) || (TranslateValue(left, null) != null && Resolve(right) != null);

    /// <summary>
    /// Two conditions compared (<c>p.Discontinued == (p.ProductID &gt; 50)</c>): <c>(a AND b) OR (NOT a AND NOT b)</c>,
    /// and for <c>!=</c> <c>(a AND NOT b) OR (NOT a AND b)</c>. Both are non-nullable booleans, so each is either true or
    /// false, as in LINQ.
    /// </summary>
    private SoqlNode? TranslateBooleanEquality(Expression leftExpression, Expression rightExpression, string op)
    {
        var (left, right) = NonConjunctive(() => (TranslatePredicate(leftExpression), TranslatePredicate(rightExpression)));
        if (left == null || right == null)
        {
            return null;
        }

        // A checkbox of a parent reads as null when there's no parent (and a derived type's for records of other types),
        // which equals neither true nor false.
        if (Fields(left).Concat(Fields(right)).FirstOrDefault(f => IsBoolean(f)
                && (!IsOwnField(f) || f.Property?.DeclaringType is IEntityType declaring && !declaring.IsAssignableFrom(soql.EntityType))) is { } absentField)
        {
            reportError?.Invoke(
                $"Comparing conditions can't be translated when one reads the checkbox '{absentField.Name}', which is null for records "
                + "without that parent (or of another record type): write the comparison with && and ||, saying what such records mean.");
            return null;
        }

        if ((Negate(left), Negate(right)) is not ({ } notLeft, { } notRight))
        {
            return null;
        }

        return NoSemiJoinUnderOr(op == "="
            ? Combine(false, Combine(true, left, right), Combine(true, notLeft, notRight))
            : Combine(false, Combine(true, left, notRight), Combine(true, notLeft, right)));
    }

    /// <summary>
    /// For <c>c.GetType()</c> on the queried entity, when its type has no derived types, compared with a type constant:
    /// whether the types are the same.
    /// </summary>
    private bool? TranslateGetTypeComparison(Expression getType, Expression type)
        => getType is MethodCallExpression { Method.Name: nameof(GetType), Arguments.Count: 0, Object: { } instance } call
           && call.Method.DeclaringType == typeof(object)
           && StripConvert(instance) is StructuralTypeShaperExpression
           {
               StructuralType: IEntityType entityType,
               ValueBufferExpression: ProjectionBindingExpression { Index: { } offset, QueryExpression: SoqlExpression owner }
           }
           && owner.QueryId == soql.QueryId
           && soql.FindBlock(offset) is null or { Path: null, PolymorphicType: null }
           && !entityType.GetDerivedTypes().Any()
           && type is ConstantExpression { Value: Type compared }
            ? compared == entityType.ClrType
            : null;

    /// <summary>
    /// <c>c.Equals(customer)</c>, <c>c == customer</c> with a variable entity: EF Core compares entities by key, so
    /// <c>Id = :customer.Id</c> (<c>Id = null</c>, never true, for a null variable).
    /// </summary>
    private SoqlNode? TranslateEntityEquality(Expression entity, Expression other, string op)
    {
        if (StripConvert(entity) is not StructuralTypeShaperExpression { StructuralType: IEntityType entityType } shaper
            || entityType.FindPrimaryKey() is not { Properties: [var key] }
            || ((MemberInfo?)key.PropertyInfo ?? key.FieldInfo) is not { DeclaringType: { } keyOwner } keyMember
            || FromShaper(shaper, key) is not { IsOuter: false, Field: var keyField }
            || StripConvert(other) is not ((ConstantExpression or QueryParameterExpression) and var value)
            || !(value.Type.IsAssignableFrom(entityType.ClrType) || entityType.ClrType.IsAssignableFrom(value.Type)))
        {
            return null;
        }

        var keyType = key.ClrType.IsValueType && Nullable.GetUnderlyingType(key.ClrType) == null
            ? typeof(Nullable<>).MakeGenericType(key.ClrType)
            : key.ClrType;

        // Null (or another type) has no key: compared as null.
        Expression KeyOf(Expression instance)
            => Expression.Condition(
                Expression.TypeIs(instance, keyOwner),
                Expression.Convert(Expression.MakeMemberAccess(Expression.Convert(instance, keyOwner), keyMember), keyType),
                Expression.Constant(null, keyType));

        Expression keyValue = value is ConstantExpression constant
            ? Expression.Constant(Expression.Lambda<Func<object?>>(Expression.Convert(KeyOf(constant), typeof(object))).Compile(preferInterpretation: true)(), keyType)
            : KeyOf(value);
        var soqlValue = new SoqlValue(keyValue, key);
        return PolymorphicComparison(keyField, new SoqlBinary(op, keyField, soqlValue), soqlValue);
    }

    private SoqlNode? TranslateComparison(Expression leftExpression, Expression rightExpression, string op)
    {
        if (op is "=" or "!=" && (TranslateEntityEquality(leftExpression, rightExpression, op) ?? TranslateEntityEquality(rightExpression, leftExpression, op)) is { } entityEquality)
        {
            return entityEquality;
        }

        // 0 > string.Compare(...), "None" == (a.Industry ?? "None"), limit > o.Amount.GetValueOrDefault(): as written the
        // other way round.
        // 1990 < c.Birthdate.GetValueOrDefault().Year too.
        if ((StripConvert(leftExpression) is ConstantExpression && (StripConvert(rightExpression) is MethodCallExpression or BinaryExpression { NodeType: ExpressionType.Coalesce } || CoalesceOf(rightExpression) != null))
            || (CoalesceOf(rightExpression) != null && CoalesceOf(leftExpression) == null
                && ParameterValueExpression.IsQueryIndependent(leftExpression) && !ParameterValueExpression.IsQueryIndependent(rightExpression)))
        {
            return TranslateComparison(rightExpression, leftExpression, Mirror(op));
        }

        // string.Compare(a.Name, "B") < 0, a.Name.CompareTo("B") < 0: Name < 'B'.
        if (StripConvert(rightExpression) is ConstantExpression { Value: 0 }
            && StripConvert(leftExpression) is MethodCallExpression { Method.Name: nameof(string.Compare) or nameof(string.CompareTo) } compare
            && compare.Method.DeclaringType == typeof(string)
            && (compare is { Object: null, Arguments.Count: 2 } || compare is { Object: not null, Arguments.Count: 1 }))
        {
            var (first, second) = compare.Object == null ? (compare.Arguments[0], compare.Arguments[1]) : (compare.Object, compare.Arguments[0]);
            // A null string compares less than any other, as in Salesforce (checked in an org: Name < 'B' has the records
            // without a name), so the comparison is the same.
            return TranslateComparison(first, second, op);
        }

        // (a.Industry ?? "None") == "None": Industry = 'None' OR Industry = null. (o.Amount ?? 0) < limit, as
        // o.Amount.GetValueOrDefault() < limit is written: a non-null field compared, and a null one only if the fallback
        // matches, decided now for constants or when the query runs for parameters. A member of the ?? the same way
        // ((c.Birthdate ?? cutoff).Year > 1990: CALENDAR_YEAR(Birthdate) > 1990, and a null field if cutoff.Year > 1990).
        if (op is "=" or "!=" or "<" or "<=" or ">" or ">=" && CoalesceOf(leftExpression) is { } coalesce
            && ParameterValueExpression.IsQueryIndependent(coalesce.Right) && ParameterValueExpression.IsQueryIndependent(rightExpression)
            // A value only SOQL knows (EF.Functions.DateLiteral("TODAY")) can't be compared with the fallback now.
            && !CallsDbFunction(coalesce.Right) && !CallsDbFunction(rightExpression)
            && Resolve(coalesce.Left) is { IsOuter: false }
            // Whether a null field, read as the fallback, matches. Not for text ranges, which Salesforce orders by its own
            // collation.
            && (op is "=" or "!=" || Unwrap(StripConvert(leftExpression).Type) != typeof(string))
            && FallbackComparison(ReplacingExpressionVisitor.Replace(coalesce, coalesce.Right, leftExpression), rightExpression, op) is { } fallbackComparison)
        {
            var comparedConstant = StripConvert(rightExpression) as ConstantExpression;
            var isMember = StripConvert(leftExpression) != coalesce;

            // Never null: (x ?? c) == null is false, != null true; so is a member of a value type ((x ?? c).Year == null).
            if (comparedConstant is { Value: null } && op is "=" or "!="
                && (isMember
                    ? StripConvert(leftExpression).Type is { IsValueType: true } memberType && Nullable.GetUnderlyingType(memberType) == null
                    : StripConvert(coalesce.Right) is ConstantExpression { Value: not null }))
            {
                return new SoqlBool(op == "!=");
            }

            // A member of a fallback that may be null ((c.Birthdate ?? p).Value.Year with p null) isn't read when it is:
            // a null field then compares as the field's member does (a null isn't > 1990, and is != 1990), as .Value of a
            // nullable field does in a condition, where LINQ would throw.
            if (isMember && (!coalesce.Right.Type.IsValueType || Nullable.GetUnderlyingType(coalesce.Right.Type) != null))
            {
                fallbackComparison = Expression.Condition(
                    Expression.Equal(coalesce.Right, Expression.Constant(null, coalesce.Right.Type)), Expression.Constant(op == "!="), fallbackComparison);
            }

            var fallbackMatches = TranslateValueCondition(fallbackComparison);
            // The member of the field itself: (c.Birthdate ?? cutoff).Year as ((DateOnly)c.Birthdate).Year, CALENDAR_YEAR(Birthdate).
            var direct = isMember
                ? TranslateComparison(
                    ReplacingExpressionVisitor.Replace(coalesce, coalesce.Left.Type == coalesce.Type ? coalesce.Left : Expression.Convert(coalesce.Left, coalesce.Type), leftExpression),
                    rightExpression, op)
                : TranslateComparison(coalesce.Left, rightExpression, op);
            var isNull = TranslateComparison(coalesce.Left, Expression.Constant(null, coalesce.Left.Type), "=");
            var isNotNull = TranslateComparison(coalesce.Left, Expression.Constant(null, coalesce.Left.Type), "!=");
            if (fallbackMatches == null || direct == null || isNull == null || isNotNull == null)
            {
                // A member the provider doesn't send as a date function ((c.Birthdate ?? cutoff).DayNumber); not when the
                // field's comparison failed for another reason, which it reported. (string.Length says why itself.)
                var untranslatedMember = StripConvert(leftExpression) is MemberExpression { Member: var memberInfo, Expression.Type: var memberOf }
                                         && DatePartFunction(memberInfo) == null
                                         && !(memberInfo.Name == nameof(string.Length) && memberOf == typeof(string));
                if (isMember && direct == null && untranslatedMember && Untranslatable(leftExpression) is { } member)
                {
                    reportError?.Invoke(member);
                }

                return null;
            }

            // Compared with a value that isn't null, SOQL leaves the nulls out of =, < and the other ranges, and keeps them
            // in != (as LINQ's lifted operators do).
            // A date function of a null field too (checked in an org: CALENDAR_YEAR(Birthdate) != 1990 keeps the contacts
            // without a birthdate, > 1990 leaves them out).
            var comparedNotNull = comparedConstant is { Value: not null };
            return fallbackMatches switch
            {
                SoqlBool { Value: var matches } when comparedNotNull && matches == (op == "!=") => direct,
                SoqlBool { Value: true } => new SoqlBinary("OR", direct, isNull),
                SoqlBool { Value: false } => new SoqlBinary("AND", direct, isNotNull),
                _ => new SoqlBinary("OR", new SoqlBinary("AND", isNotNull, direct), new SoqlBinary("AND", isNull, fallbackMatches))
            };
        }

        // a.Email.ToLower() == "a@b.com", a.Email.ToLower() != email.ToLower(): the field compared with the value.
        if (op is "=" or "!="
            && (TryTranslateCaseConverted(leftExpression, rightExpression, text => TranslateComparison(text, rightExpression, op), op == "!=", out var converted)
                || TryTranslateCaseConverted(rightExpression, leftExpression, text => TranslateComparison(text, leftExpression, op), op == "!=", out converted)))
        {
            return converted;
        }

        // t.Who.Value == null: the lookup's Id.
        if (PolymorphicKey(leftExpression) is { } leftKey)
        {
            return ComparePolymorphicValue(leftKey, rightExpression, op);
        }

        if (PolymorphicKey(rightExpression) is { } rightKey)
        {
            return ComparePolymorphicValue(rightKey, leftExpression, op);
        }

        var left = Resolve(leftExpression);
        var right = Resolve(rightExpression);

        if (new[] { left?.Field, right?.Field }.FirstOrDefault(f => f?.ProviderClrType == typeof(byte[])) is { } binary)
        {
            reportError?.Invoke($"SOQL can't filter by the binary field '{binary.Name}'.");
            return null;
        }

        // Checked in an org: picklist ranges compare the values as text, and don't treat nulls consistently.
        // An enum mapped to a text field (IsSalesforcePicklist(false)) is compared as text too, consistently (checked in an
        // org), but still not in the enum's order, as LINQ compares enums.
        if (op is "<" or "<=" or ">" or ">=" && new[] { left?.Field, right?.Field }.FirstOrDefault(IsPicklistEnum) is { } picklist)
        {
            reportError?.Invoke(
                (picklist.Property!.IsSalesforceTextEnum()
                    ? $"SOQL compares the text field '{picklist.Name}' as text ('High' < 'Low'), not in the enum's order: "
                    : $"SOQL compares the picklist '{picklist.Name}' as text ('High' < 'Low'), not in the enum's order, and not consistently for nulls: ")
                + $"list the values instead, e.g. new[] {{ {Unwrap(picklist.Property!.ClrType).Name}.A, {Unwrap(picklist.Property.ClrType).Name}.B }}.Contains(x.{picklist.Property.Name}).");
            return null;
        }

        // The same for a string marked as a picklist (IsSalesforcePicklist(), which the scaffolder sets): checked in an org,
        // StartDay < 'M' counts the null rows but StartDay = null AND StartDay < 'M' none, and NOT (CountryCode > 'M')
        // counts rows that are > 'M'.
        if (op is "<" or "<=" or ">" or ">=" && new[] { left?.Field, right?.Field }.FirstOrDefault(f => f?.Property?.IsSalesforcePicklist() == true) is { } text)
        {
            reportError?.Invoke(
                $"Salesforce evaluates text ranges (string.Compare, CompareTo) on the picklist '{text.Name}' inconsistently: nulls and negated "
                + $"ranges don't give the rows a text comparison would. Compare it for equality, or list the values instead, e.g. "
                + $"new[] {{ \"A\", \"B\" }}.Contains(x.{MemberPath(text.Property!)}).");
            return null;
        }

        if (left?.Field is { Function: "FORMAT" } || right?.Field is { Function: "FORMAT" })
        {
            reportError?.Invoke("EF.Functions.Format (FORMAT) can only be selected: SOQL doesn't filter by formatted values. Compare the field itself.");
            return null;
        }

        // Correlation with an enclosing query: outer.Id = inner.ParentId (and outer.Id != null).
        if (left is { IsOuter: true } || right is { IsOuter: true })
        {
            return TranslateCorrelation(left, right, leftExpression, rightExpression, op);
        }

        // SOQL compares DISTANCE only with < and >, and only with a value.
        if (left?.Field is { Function: "DISTANCE" } || right?.Field is { Function: "DISTANCE" })
        {
            if (op is not ("<" or ">"))
            {
                reportError?.Invoke($"SOQL compares DISTANCE only with < or >, not '{op}'.");
                return null;
            }

            if (left != null && right != null
                || StripConvert(left == null ? leftExpression : rightExpression) is ConstantExpression { Value: null })
            {
                reportError?.Invoke("SOQL compares DISTANCE only with a number (a constant or a variable), not with a field or null.");
                return null;
            }
        }

        // c.City == c.City: always true, as in LINQ (null equals null). The same item of the query (the same navigation),
        // or the same derived item (a date function of it).
        if (op is "=" or "!=" && left is { } same && right is { } other
            && (same.Index >= 0 ? same.Index == other.Index : other.Index < 0 && same.Field == other.Field))
        {
            return new SoqlBool(op == "=");
        }

        if (left is { } leftField && TranslateValue(rightExpression, leftField.Field) is { } rightValue)
        {
            return PolymorphicComparison(leftField.Field, new SoqlBinary(op, leftField.Field, rightValue), rightValue);
        }

        if (right is { } rightField && TranslateValue(leftExpression, rightField.Field) is { } leftValue)
        {
            // Keep the field on the left: SOQL requires "Field op value".
            return PolymorphicComparison(rightField.Field, new SoqlBinary(Mirror(op), rightField.Field, leftValue), leftValue);
        }

        // SOQL can't compare two fields (lowered or not: a.Name.ToLower() == a.Site.ToLower()), nor compute.
        left ??= CaseConvertedField(leftExpression);
        right ??= CaseConvertedField(rightExpression);
        if (left == null || right == null)
        {
            ReportCaseConversion(leftExpression, op);
            ReportCaseConversion(rightExpression, op);
        }

        var reason = left is { } leftOperand && right is { } rightOperand
            ? $"SOQL compares a field with a value, not with another field ({leftOperand.Field.Expression} {op} {rightOperand.Field.Expression}): add a formula field "
              + "that compares them (a checkbox) and filter by it, or filter on the client."
            : left == null && right == null
                ? Untranslatable(leftExpression) ?? Untranslatable(rightExpression)
                : Untranslatable(left == null ? leftExpression : rightExpression);
        if (reason != null)
        {
            reportError?.Invoke(reason);
        }

        return null;
    }

    /// <summary>Why an operand that reads a field can't be in a SOQL filter: computations SOQL doesn't have.</summary>
    private string? Untranslatable(Expression expression)
    {
        expression = StripConvert(expression);

        // a.Contacts.Count(...) > 0 in a filter of the rows.
        if (expression is MethodCallExpression { Method: { Name: nameof(Queryable.Count) or nameof(Queryable.LongCount), DeclaringType: var countType }, Arguments: [var counted, ..] }
            && (countType == typeof(Queryable) || countType == typeof(Enumerable)) && typeof(IQueryable).IsAssignableFrom(counted.Type))
        {
            return "SOQL can't filter rows by a count of their children or of another query's records: for Count(...) > 0 use Any(...) "
                   + "(a semi-join, Id IN (SELECT ...)), and for == 0 !Any(...); for other counts, add a roll-up summary field (of a "
                   + "master-detail relationship) and filter by it, or filter on the client.";
        }
        if (!ReadsField(expression))
        {
            return null;
        }

        const string Instead = "add a formula field that computes it and filter by that, or filter on the client";
        return expression switch
        {
            BinaryExpression { NodeType: ExpressionType.Add } concat when concat.Type == typeof(string)
                => $"SOQL filters can't concatenate text with fields: {Instead}.",
            MethodCallExpression { Method: { Name: nameof(string.Concat), DeclaringType: var concatType } } when concatType == typeof(string)
                => $"SOQL filters can't concatenate text with fields: {Instead}.",
            BinaryExpression { NodeType: ExpressionType.Add or ExpressionType.Subtract or ExpressionType.Multiply or ExpressionType.Divide or ExpressionType.Modulo }
                => $"SOQL filters can't compute with fields (arithmetic): {Instead}.",
            MemberExpression { Member.Name: nameof(string.Length), Expression.Type: var lengthOf } when lengthOf == typeof(string)
                => $"SOQL has no string length (LEN only exists in formulas): {Instead}.",
            MethodCallExpression { Method.Name: nameof(string.ToUpper) or nameof(string.ToLower) or nameof(string.ToUpperInvariant) or nameof(string.ToLowerInvariant) } => null,
            MethodCallExpression { Method.DeclaringType: var type, Method.Name: var name } when type == typeof(string)
                => $"SOQL can't apply string.{name}() to a field in a filter: {Instead} (or, for prefixes and parts, use StartsWith, EndsWith or Contains).",
            MethodCallExpression { Method: { DeclaringType: var type, Name: var name } } when name.StartsWith("Add", StringComparison.Ordinal)
                && (type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(DateOnly) || type == typeof(TimeOnly))
                => $"SOQL filters can't compute with fields ({name} of a date): move the computation to the value the field is compared with "
                   + "(c.CreatedDate < DateTime.UtcNow.AddHours(-4) instead of c.CreatedDate.AddHours(4) < DateTime.UtcNow), " + Instead + ".",
            MethodCallExpression { Method.DeclaringType: var type } when type == typeof(Math)
                => $"SOQL has no math functions in filters: {Instead}.",
            BinaryExpression { NodeType: ExpressionType.Coalesce }
                => "SOQL has no fallback for a null field: a ?? of a field (or GetValueOrDefault()) translates only compared with a value (a constant or a variable, "
                   + "with ==, != and, for numbers, dates and times, <, <=, >, >=, e.g. a.NumberOfEmployees.GetValueOrDefault() < 50, also of a date's part, "
                   + "c.Birthdate.GetValueOrDefault().Year > 1990), not with another field, a date literal or a function, nor in OrderBy, a GroupBy key or an "
                   + "aggregate: write it with || and == null (c.ReviewedAt == null || c.ReviewedAt < EF.Functions.DateLiteral(\"TODAY\")), or evaluate it on the client.",
            MemberExpression { Expression: { } coalesced } when CoalesceOf(coalesced) != null
                => "SOQL has no fallback for a null field, so a member of a ?? of a field (or of GetValueOrDefault(), e.g. c.Birthdate.GetValueOrDefault().Year) "
                   + "translates only compared with a value (a constant or a variable: c.Birthdate.GetValueOrDefault().Year > 1990), and only for the members the "
                   + "provider sends as SOQL date functions (a date's Year, Month, Day, DayOfYear, DayOfWeek, Hour and Date; not others, such as Minute or DayNumber): compare such a "
                   + "member with a value, or evaluate it on the client after AsEnumerable().",
            _ => null
        };
    }

    /// <summary>Whether an expression reads a field of the queried object (or its parents).</summary>
    private bool ReadsField(Expression expression)
    {
        var quiet = new SoqlTranslator(soql);
        var finder = new FieldFinder(e => quiet.Resolve(e) is { IsOuter: false });
        finder.Visit(expression);
        return finder.Found;
    }

    private sealed class FieldFinder(Func<Expression, bool> isField) : ExpressionVisitor
    {
        public bool Found { get; private set; }

        public override Expression? Visit(Expression? node)
        {
            if (Found || node == null)
            {
                return node;
            }

            if (node is MemberExpression or MethodCallExpression && isField(node))
            {
                Found = true;
                return node;
            }

            return base.Visit(node);
        }
    }

    /// <summary>
    /// <c>ToLower()</c>, <c>ToUpper()</c>, <c>ToLowerInvariant()</c> or <c>ToUpperInvariant()</c> of text (nested ones too:
    /// the outermost decides): the text converted, whether it's lowered, and the conversion's name.
    /// </summary>
    internal static (Expression Text, bool Lower, string Name)? CaseConversion(Expression expression)
    {
        (Expression Text, bool Lower, string Name)? conversion = null;
        expression = StripConvert(expression);
        while (expression is MethodCallExpression
               {
                   Method.Name: nameof(string.ToUpper) or nameof(string.ToLower) or nameof(string.ToUpperInvariant) or nameof(string.ToLowerInvariant),
                   Object: { } text
               } call
               && call.Method.DeclaringType == typeof(string))
        {
            var lower = conversion?.Lower ?? call.Method.Name is nameof(string.ToLower) or nameof(string.ToLowerInvariant);
            conversion = (StripConvert(text), lower, conversion?.Name ?? call.Method.Name);
            expression = conversion.Value.Text;
        }

        return conversion;
    }

    /// <summary>The field of this query a case conversion converts (<c>a.Name.ToLower()</c>), or null.</summary>
    private SoqlFieldReference? CaseConvertedField(Expression expression)
        => CaseConversion(expression) is ({ } text, _, _) && Resolve(text) is { IsOuter: false } reference ? reference : null;

    /// <summary>
    /// <c>a.Email.ToLower()</c> compared with a value (<c>==</c>, <c>!=</c>, <c>Equals</c>, <c>StartsWith</c>,
    /// <c>EndsWith</c>, <c>Contains</c>): SOQL's <c>=</c> and <c>LIKE</c> ignore case (both sides uppercased with
    /// Unicode's full case mapping, <see cref="SalesforceCaseMapping"/>), so it's the field compared with the value
    /// (<paramref name="compare"/>), when the value is in lowercase (in uppercase for <c>ToUpper()</c>) as the conversion
    /// leaves text. A value that isn't matches no record, as in LINQ: decided now for a constant, when the query runs for
    /// a variable (<c>term.ToLower()</c> is one). Where .NET's case conversion, which maps case one character to one, and
    /// Salesforce's comparison differ (<c>ß</c>, <c>ı</c>, <c>ſ</c>, the Kelvin sign, ...) it's Salesforce's comparison, as
    /// for <c>StringComparison.OrdinalIgnoreCase</c> (docs/querying.md).
    /// </summary>
    /// <returns>
    /// Whether <paramref name="converted"/> is a case conversion of a field of this query compared with a value; then
    /// <paramref name="node"/> is the condition, or null when it can't be translated (reported).
    /// </returns>
    private bool TryTranslateCaseConverted(Expression converted, Expression value, Func<Expression, SoqlNode?> compare, bool negated, out SoqlNode? node)
    {
        node = null;
        // a.Name.ToLower().Equals(o) with an object o: as the text it holds (EF Core boxes Equals' argument).
        value = StripBoxing(value);
        if (CaseConversion(converted) is not ({ } text, var lower, var name) || Resolve(text) is not { IsOuter: false } reference
            || value.Type is var valueType && valueType != typeof(string) && valueType != typeof(object)
            || !ParameterValueExpression.IsQueryIndependent(value) || CallsDbFunction(value))
        {
            return false;
        }

        if (IsId(reference.Field))
        {
            ReportIdConversion(reference.Field, name);
            return true;
        }

        if (compare(text) is not { } comparison
            || TranslateValueCondition(IsFolded(value, lower)) is not { } isFolded)
        {
            return true;
        }

        node = negated
            ? Negate(isFolded) is { } notFolded ? Combine(false, notFolded, comparison) : null
            : Combine(true, isFolded, comparison);
        return true;
    }

    /// <summary>
    /// Whether the value is in the case a conversion leaves text in (a null too): text as <c>ToLowerInvariant()</c>
    /// (<c>ToUpperInvariant()</c>) leaves it; of an object, also that it's text (<c>"x".Equals(5)</c> is false).
    /// </summary>
    internal static Expression IsFolded(Expression value, bool lower)
    {
        var method = lower ? SalesforceClientText.IsLowercaseMethod : SalesforceClientText.IsUppercaseMethod;
        return value.Type == typeof(string)
            ? Expression.Call(method, value)
            : Expression.AndAlso(
                Expression.OrElse(Expression.Equal(value, Expression.Constant(null)), Expression.TypeIs(value, typeof(string))),
                Expression.Call(method, Expression.TypeAs(value, typeof(string))));
    }

    /// <summary>An Id or a lookup (a key, a foreign key, marked, or a field named as Salesforce's lookups are).</summary>
    private static bool IsId(SoqlField field)
        => Unwrap(field.ProviderClrType) == typeof(string)
           && (field.Property is { } property ? property.IsSalesforceReference() : field.Name.EndsWith("Id", StringComparison.Ordinal));

    /// <summary>
    /// An Id or a lookup the model says is one: a key, a foreign key, or a property marked with
    /// <c>IsSalesforceReference()</c> (<c>[SalesforceReference]</c>). A field taken for one only by its name (an unmarked
    /// text field ending in <c>Id</c>, <see cref="IsId"/>) isn't: it may be text (<c>JigsawContactId</c>).
    /// </summary>
    private static bool IsKnownId(SoqlField field)
        => IsId(field) && field.Property is { } property
           && (property.IsPrimaryKey() || property.IsForeignKey() || property.FindAnnotation(SalesforceAnnotationNames.Reference)?.Value is true);

    /// <summary>
    /// The model annotation the EF Core specification tests' Northwind fixture sets (and nothing else should): its string
    /// keys (<c>CustomerID</c>, <c>"ALFKI"</c>) are mapped as Salesforce's <c>Id</c> without being Salesforce Ids, and its
    /// queries filter them with <c>StartsWith</c>, which a real org rejects (LIKE of an Id). With it, LIKE of a key or a
    /// foreign key is sent, for the in-memory executor to evaluate.
    /// </summary>
    internal const string SpecificationLikeOfKeysAnnotation = "Sussman:Specification:LikeOfKeys";

    /// <summary>The Id or lookup of this query an operand reads (<see cref="IsId"/>), or null.</summary>
    private SoqlField? IdField(Expression? operand)
        => operand != null && Resolve(operand) is { IsOuter: false } reference && IsId(reference.Field) ? reference.Field : null;

    /// <summary>
    /// <c>a.OwnerId.Equals(id, StringComparison.OrdinalIgnoreCase)</c> (or <c>string.Equals(a.Id, id, ...)</c>), and with
    /// <c>StringComparison.Ordinal</c> (<paramref name="ignoreCase"/> false): an Id or a lookup compared with a value.
    /// Salesforce matches Ids with their case, and a 15-character Id with its 18-character form; the records' Ids it
    /// returns have 18 characters, unique ignoring case (the last three encode the case of the others). So ignoring case
    /// it's the Id compared with the one Id that equals the value ignoring case
    /// (<see cref="SalesforceClientText.IdIgnoringCase"/>), and ordinally with the value when it's an 18-character Id
    /// (<see cref="SalesforceClientText.ExactId"/>; a 15-character one isn't equal ordinally, though <c>==</c> matches it):
    /// decided now for a constant, when the query runs for a variable. A value no Id equals matches no record (it isn't
    /// sent: Salesforce rejects a value that isn't an Id), and ignoring case a 15-character one fails (the Ids of several
    /// records equal it). Two fields (a correlation, <c>c.AccountId.Equals(a.Id, ...)</c>) are both Ids Salesforce
    /// returns, equal (ignoring case or not) only when they're equal, so they're compared as they are. A field taken for a
    /// lookup only by its name is refused (<see cref="IsKnownId"/>).
    /// </summary>
    /// <returns>Whether an operand is an Id compared with a value; then <paramref name="node"/> is the condition, or null (reported).</returns>
    private bool TryTranslateIdEquals(Expression left, Expression right, bool ignoreCase, out SoqlNode? node)
    {
        node = null;
        var (field, idOperand, value) = IdField(left) is { } leftId ? (leftId, left, right)
            : IdField(right) is { } rightId ? (rightId, right, left)
            : (null, null, null);
        if (field == null || StripConvert(value!) is not { } text || text.Type != typeof(string)
            || !ParameterValueExpression.IsQueryIndependent(text) || CallsDbFunction(text))
        {
            return false;
        }

        if (!IsKnownId(field))
        {
            ReportGuessedId(field, $"string.Equals() with a StringComparison");
            return true;
        }

        if (text is ConstantExpression { Value: var constant })
        {
            try
            {
                var id = ignoreCase ? SalesforceClientText.IdIgnoringCase((string?)constant, field.Name) : SalesforceClientText.ExactId((string?)constant);
                node = constant != null && id == null ? new SoqlBool(false) : TranslateComparison(idOperand!, Expression.Constant(id, typeof(string)), "=");
            }
            catch (InvalidOperationException e)
            {
                reportError?.Invoke(e.Message);
            }

            return true;
        }

        var name = Expression.Constant(field.Name);
        var (idValue, matches) = ignoreCase
            ? (Expression.Call(SalesforceClientText.IdIgnoringCaseMethod, text, name), Expression.Call(SalesforceClientText.MatchesIdIgnoringCaseMethod, text, name))
            : (Expression.Call(SalesforceClientText.ExactIdMethod, text), Expression.Call(SalesforceClientText.MatchesExactIdMethod, text));
        if (TranslateComparison(idOperand!, idValue, "=") is { } comparison && TranslateValueCondition(matches) is { } holds)
        {
            node = Combine(true, holds, comparison);
        }

        return true;
    }

    /// <summary>
    /// Whether a LIKE (<c>StartsWith</c>, <c>EndsWith</c>, <c>Contains</c>, <c>EF.Functions.Like</c>) of the field is refused
    /// (reported): of an Id or a lookup, which Salesforce rejects, or of a field taken for one by its name.
    /// </summary>
    private bool RefusesLike(SoqlField field, string method)
    {
        if (!IsId(field))
        {
            return false;
        }

        if (!IsKnownId(field))
        {
            ReportGuessedId(field, method);
        }
        else if (field.Property is { } property && property.DeclaringType.Model.FindAnnotation(SpecificationLikeOfKeysAnnotation)?.Value is true
                 && (property.IsPrimaryKey() || property.IsForeignKey()))
        {
            return false;
        }
        else
        {
            reportError?.Invoke(
                $"Salesforce can't filter an Id or a lookup with LIKE ('{field.Name}' is an Id: Salesforce rejects LIKE of one as an "
                + $"INVALID_QUERY_FILTER_OPERATOR), so {method} of it can't be translated: compare the Id with == (or Contains of a list of Ids), "
                + "test the object a polymorphic lookup points to with is (t.What.Value is Opportunity), or filter on the client after the query.");
        }

        return true;
    }

    /// <summary>A comparison of a field the model doesn't say is a lookup or text, taken for a lookup by its name.</summary>
    private void ReportGuessedId(SoqlField field, string method)
        => reportError?.Invoke(
            $"'{field.Name}' is taken for a lookup only because its name ends in Id, and {method} of it translates differently for a lookup "
            + "(Salesforce matches an Id with its case, and rejects LIKE of one) and for text (compared ignoring case), so it isn't translated "
            + "on a guess. Mark the property with IsSalesforceReference() ([SalesforceReference]) if it's a lookup, or with "
            + "IsSalesforceReference(false) if it's a text field (the scaffolder marks both; ValidateSalesforceModelAsync reports unmarked ones).");

    private void ReportIdConversion(SoqlField field, string conversion)
        => reportError?.Invoke(
            $"Salesforce matches Ids with their case ('{field.Name}' is an Id: the Id in lowercase doesn't match it), so {conversion}() of it "
            + "can't be translated: compare the Id itself. A text field named like a lookup (ending in Id) is marked as text with "
            + "IsSalesforceReference(false).");

    /// <summary>
    /// The text a case conversion converts, under a comparison that ignores case (where it changes nothing), the
    /// expression itself if it isn't one, or null for a conversion of an Id (reported).
    /// </summary>
    private Expression? WithoutCaseConversion(Expression expression)
    {
        if (CaseConversion(expression) is not ({ } text, _, var name))
        {
            return expression;
        }

        if (Resolve(text) is { IsOuter: false } reference && IsId(reference.Field))
        {
            ReportIdConversion(reference.Field, name);
            return null;
        }

        return text;
    }

    /// <summary>A case conversion of a field (<c>a.Name.ToLower()</c>) in a filter that can't be translated.</summary>
    private void ReportCaseConversion(Expression expression, string? op)
    {
        if (CaseConversion(expression) is not ({ } text, _, var name) || Resolve(text) is not { IsOuter: false })
        {
            return;
        }

        reportError?.Invoke(op is "<" or "<=" or ">" or ">="
            ? $"SOQL compares text ranges in the order Salesforce sorts text, which ignores the case of ASCII letters already (not of others: "
              + $"'É' < 'é'), so {name}() of a field can't be translated in a range: compare the field itself (string.Compare(a.Name, \"m\") < 0), "
              + "or compare on the client."
            : $"{name}() of a field translates only compared with a value (a constant or a variable), as SOQL's = or LIKE, which ignore case: "
              + "a.Email.ToLower() == email.ToLower(), a.Name.ToLower().Contains(term.ToLower()); or compare the field itself, as "
              + "a.Name == \"acme\" also matches \"Acme\".");
    }

    private SoqlNode? TranslateCorrelation(
        SoqlFieldReference? left, SoqlFieldReference? right, Expression leftExpression, Expression rightExpression, string op)
    {
        var (outer, other, otherExpression) = left is { IsOuter: true }
            ? (left.Value, right, rightExpression)
            : (right!.Value, left, leftExpression);

        if (_nonConjunctiveDepth > 0)
        {
            ReportEnclosingField(outer, other, op);
            return null;
        }

        // outer.Id != null: record Ids are never null.
        if (other == null && StripConvert(otherExpression) is ConstantExpression { Value: null } && outer.Field.Property?.IsPrimaryKey() == true)
        {
            return op switch
            {
                "!=" => new SoqlBool(true),
                "=" => new SoqlBool(false),
                _ => null
            };
        }

        if (op == "=" && other is { IsOuter: false, Field.IsPlainField: true } inner
            && (Correlation == null || (Correlation.Value.Outer == outer.Field && Correlation.Value.Inner == inner.Field)))
        {
            Correlation = (outer.Field, inner.Field);
            return new SoqlBool(true);
        }

        ReportEnclosingField(outer, other, op);
        return null;
    }

    /// <summary>
    /// A second correlation of a subquery with the enclosing row (<c>c.LastName == a.Name</c>, or another lookup compared
    /// with its Id) besides <paramref name="relationship"/>, the one it's the children of: a comparison with its field.
    /// </summary>
    public void ReportEnclosingComparison((SoqlField Outer, SoqlField Inner) correlation, (SoqlField Outer, SoqlField Inner)? relationship)
        => ReportEnclosingField(new SoqlFieldReference(correlation.Outer, -1, true), new SoqlFieldReference(correlation.Inner, -1, false), "=", relationship);

    /// <summary>
    /// A subquery's condition comparing with the enclosing row's field (<c>a.Contacts.Any(c =&gt; c.OwnerId == a.OwnerId)</c>):
    /// SOQL compares a field only with a value, also in a subquery (checked in an org: <c>Id IN (SELECT AccountId FROM
    /// Contact WHERE OwnerId = Account.OwnerId)</c> and <c>(SELECT Id FROM Contacts WHERE OwnerId = Account.OwnerId)</c>
    /// are MALFORMED_QUERY). A comparison of the enclosing row's key is its correlation, unless the subquery is already
    /// correlated by another lookup (<paramref name="relationship"/>, or the subquery's).
    /// </summary>
    private void ReportEnclosingField(SoqlFieldReference outer, SoqlFieldReference? other, string op, (SoqlField Outer, SoqlField Inner)? relationship = null)
    {
        if (_reportEnclosingField == null || outer.Field.Property is not { } outerProperty || outerProperty.DeclaringType is not IEntityType outerType)
        {
            return;
        }

        relationship ??= soql.Correlation;
        var child = soql.EntityType.GetSalesforceObjectName();
        var parent = outerType.GetSalesforceObjectName();

        // The lookup the subquery is the children of, of several to the parent (its correlation's).
        var lookup = parent;
        if ((relationship?.Inner.Property?.GetContainingForeignKeys()
                ?? soql.EntityType.GetForeignKeys().Where(fk => fk.PrincipalEntityType.IsAssignableFrom(outerType)))
            .FirstOrDefault(fk => fk.PrincipalEntityType.IsAssignableFrom(outerType)) is { } foreignKey)
        {
            try
            {
                lookup = foreignKey.GetSalesforceParentRelationshipName();
            }
            catch (InvalidOperationException)
            {
            }
        }

        if (outerProperty.IsPrimaryKey())
        {
            // c.ReportsToId == a.Id in a.Contacts.Any(...): the children of AccountId compared by another lookup too.
            if (op == "=" && other is { IsOuter: false } otherLookup && relationship is var (_, inner) && inner != otherLookup.Field)
            {
                _reportEnclosingField(
                    $"The subquery of {child} is {parent}'s children by {inner.Name} (its relationship), and also compares {otherLookup.Field.Name} "
                    + $"with the enclosing {parent} row's Id: a subquery is matched to the enclosing row by one lookup, and SOQL compares a field "
                    + $"only with a value. Test the other lookup in a condition of its own: Any over a query of {child} that matches {otherLookup.Field.Name} "
                    + "to the row's Id (a second semi-join), or combine the conditions on the client.");
            }

            return;
        }

        var compared = other is { IsOuter: false } field ? field.Field.Name : "a value";
        var formula = other is { IsOuter: false } formulaField ? $"{formulaField.Field.Name} {op} {lookup}.{outer.Field.Name}" : $"{lookup}.{outer.Field.Name}";
        _reportEnclosingField(
            $"The subquery of {child} compares {compared} with the enclosing {parent} row's field {outer.Field.Name}, which SOQL can't do: "
            + "it compares a field only with a value, also in a subquery (Salesforce rejects a field on the right of a comparison as a "
            + $"MALFORMED_QUERY). Add a formula field on {child} that computes the comparison (a checkbox: {formula}) and filter by it, "
            + "compare with a variable instead, or load the children and filter on the client. (In a Select, a child relationship's "
            + "filter that compares Ids, checkboxes, whole numbers, dates or date/times with the enclosing row's fields is applied on the client.)");
    }

    private T NonConjunctive<T>(Func<T> translate)
    {
        _nonConjunctiveDepth++;
        try
        {
            return translate();
        }
        finally
        {
            _nonConjunctiveDepth--;
        }
    }

    private SoqlNode? TranslateMethodCall(MethodCallExpression call)
    {
        var method = call.Method;

        // EF.Functions.Grouping in a filter: Resolve says where it goes.
        if (method is { Name: nameof(SalesforceDbFunctionsExtensions.Grouping) } && method.DeclaringType == typeof(SalesforceDbFunctionsExtensions))
        {
            Resolve(call);
            return null;
        }

        // values.Any(v => c.Interests.Contains(v)) over a variable's values => Interests INCLUDES ('a', 'b', ...)
        if (method is { Name: nameof(Enumerable.Any), DeclaringType: var anyType } && anyType == typeof(Enumerable)
            && call.Arguments is [var source, LambdaExpression { Parameters: [var anyItem], Body: MethodCallExpression contains }]
            && StripConvert(source) is (QueryParameterExpression or ConstantExpression) and var values
            && MultiSelectContains(contains) is var (multiSelectCollection, looked)
            && StripConvert(looked) == anyItem
            && TranslateField(StripSpanConversion(multiSelectCollection)) is { } anyField
            && SalesforceMultiSelect.IsStringCollection(anyField.ProviderClrType))
        {
            return Polymorphic(anyField, new SoqlIncludes(anyField, [new SoqlValue(values, null)], Excludes: false), nullMatches: false);
        }

        // Nearly that: say what's needed instead of a generic failure.
        if (method is { Name: nameof(Enumerable.Any) } && method.DeclaringType == typeof(Enumerable)
            && call.Arguments is [_, LambdaExpression { Parameters: [var nearItem], Body: MethodCallExpression nearContains }]
            && MultiSelectContains(nearContains) is var (nearCollection, nearLooked) && StripConvert(nearLooked) == nearItem
            && TranslateField(StripSpanConversion(nearCollection)) is { } nearField && SalesforceMultiSelect.IsStringCollection(nearField.ProviderClrType))
        {
            reportError?.Invoke(
                $"values.Any(v => ...{nearField.Name}.Contains(v)) needs a variable (or constant) collection of values: compute it before the "
                + "query, e.g. var values = list.Where(...).ToList().");
            return null;
        }

        // EF.Functions.Like(a.Name, "Ac%"): the pattern as written.
        if (method is { Name: nameof(DbFunctionsExtensions.Like), DeclaringType: var likeType } && likeType == typeof(DbFunctionsExtensions))
        {
            if (call.Arguments.Count != 3)
            {
                reportError?.Invoke("SOQL's LIKE escapes wildcards with a backslash (\\% and \\_): use EF.Functions.Like(field, pattern) without an escape character.");
                return null;
            }

            if (TranslateField(call.Arguments[1]) is { } idField && RefusesLike(idField, "EF.Functions.Like"))
            {
                return null;
            }

            return TranslateField(call.Arguments[1]) is { } likeField && TranslateValue(call.Arguments[2], null) is SoqlValue likePattern
                ? Polymorphic(likeField, new SoqlLike(likeField, likePattern, SoqlLikeKind.Pattern), nullMatches: false)
                : null;
        }

        // a.Name.StartsWith("x", StringComparison.OrdinalIgnoreCase) and the like: SOQL ignores case, as asked.
        if (method.DeclaringType == typeof(string) && call.Object != null
            && method.Name is nameof(string.StartsWith) or nameof(string.EndsWith) or nameof(string.Contains) or nameof(string.Equals)
            && call.Arguments is [{ Type: var argumentType } argument, { Type: var comparisonType } comparison]
            && argumentType == typeof(string) && comparisonType == typeof(StringComparison))
        {
            // a.OwnerId.StartsWith("005", StringComparison.Ordinal): Salesforce rejects LIKE of an Id, whatever the comparison.
            if (method.Name != nameof(string.Equals) && IdField(call.Object) is { } likedId && RefusesLike(likedId, $"{method.Name}()"))
            {
                return null;
            }

            // a.OwnerId.Equals(id, StringComparison.Ordinal): Salesforce matches Ids with their case.
            if (method.Name == nameof(string.Equals) && !IgnoresCase(comparison) && StripConvert(comparison) is ConstantExpression
                && (IdField(call.Object) != null || IdField(argument) != null))
            {
                return TryTranslateIdEquals(call.Object, argument, ignoreCase: false, out var exact) ? exact : TranslateEquals(call.Object, argument);
            }

            if (!IgnoresCase(comparison))
            {
                reportError?.Invoke(CaseComparisonError(comparison, $"string.{method.Name}()"));
                return null;
            }

            // a.Name.ToLower().StartsWith("X", StringComparison.OrdinalIgnoreCase): the case conversion changes nothing.
            if (WithoutCaseConversion(call.Object) is not { } instance || WithoutCaseConversion(argument) is not { } unconverted)
            {
                return null;
            }

            argument = unconverted;
            return method.Name == nameof(string.Equals)
                ? TryTranslateIdEquals(instance, argument, ignoreCase: true, out var idEquals) ? idEquals : TranslateEquals(instance, argument)
                : TranslateMethodCall(Expression.Call(instance,
                    method.Name == nameof(string.StartsWith) ? StringStartsWith : method.Name == nameof(string.EndsWith) ? StringEndsWith : StringContains,
                    argument));
        }

        // string.Equals(a.Name, "x", StringComparison.OrdinalIgnoreCase)
        if (method.DeclaringType == typeof(string) && call.Object == null && method.Name == nameof(string.Equals)
            && call.Arguments is [var first, var second, { Type: var staticComparisonType } staticComparison] && staticComparisonType == typeof(StringComparison))
        {
            if (!IgnoresCase(staticComparison) && StripConvert(staticComparison) is ConstantExpression
                && (IdField(first) != null || IdField(second) != null))
            {
                return TryTranslateIdEquals(first, second, ignoreCase: false, out var exact) ? exact : TranslateEquals(first, second);
            }

            if (!IgnoresCase(staticComparison))
            {
                reportError?.Invoke(CaseComparisonError(staticComparison, "string.Equals()"));
                return null;
            }

            return WithoutCaseConversion(first) is { } firstText && WithoutCaseConversion(second) is { } secondText
                ? TryTranslateIdEquals(firstText, secondText, ignoreCase: true, out var idEquals) ? idEquals : TranslateEquals(firstText, secondText)
                : null;
        }

        // a.Name.StartsWith("x") / EndsWith / Contains
        if (method == StringStartsWith || method == StringEndsWith || method == StringContains)
        {
            var field = call.Object == null ? null : TranslateField(call.Object);

            // a.Email.ToLower().Contains(term.ToLower()): the field's LIKE, when the value is lowercase too.
            if (field == null && call.Object != null
                && TryTranslateCaseConverted(call.Object, call.Arguments[0], text => TranslateMethodCall(Expression.Call(text, method, call.Arguments[0])),
                    negated: false, out var converted))
            {
                return converted;
            }

            // Before the pattern: a.OwnerId.StartsWith(a.Name) is refused as LIKE of an Id, too.
            if (field != null && RefusesLike(field, $"{method.Name}()"))
            {
                return null;
            }

            if (field == null || TranslateValue(call.Arguments[0], null) is not SoqlValue pattern)
            {
                if (call.Object != null)
                {
                    ReportCaseConversion(call.Object, null);
                    if (field == null && Untranslatable(call.Object) is { } reason)
                    {
                        reportError?.Invoke(reason);
                    }
                }

                return null;
            }

            var kind = method == StringStartsWith ? SoqlLikeKind.StartsWith
                : method == StringEndsWith ? SoqlLikeKind.EndsWith
                : SoqlLikeKind.Contains;
            return Polymorphic(field, new SoqlLike(field, pattern, kind), nullMatches: false);
        }

        // string.IsNullOrEmpty(a.Name)
        if (method == StringIsNullOrEmpty && TranslateField(call.Arguments[0]) is { } nullOrEmptyField)
        {
            return Polymorphic(nullOrEmptyField, new SoqlBinary(
                "OR",
                new SoqlBinary("=", nullOrEmptyField, new SoqlValue(Expression.Constant(null, typeof(string)), null)),
                new SoqlBinary("=", nullOrEmptyField, new SoqlValue(Expression.Constant(""), null))), nullMatches: true);
        }

        // object.Equals(a, b) (generated by EF Core for relationship correlations), string.Equals(a, b) and a.Equals(b)
        if (method == ObjectEquals || method == StringStaticEquals)
        {
            return TranslateEquals(call.Arguments[0], call.Arguments[1]);
        }

        if (method.Name == nameof(Equals) && call is { Object: not null, Arguments.Count: 1 })
        {
            return TranslateEquals(call.Object, call.Arguments[0]);
        }

        // a.Contacts.Any(...) => Id IN (SELECT AccountId FROM Contact WHERE ...)
        if (method.Name == nameof(Queryable.Any)
            && (method.DeclaringType == typeof(Queryable) || method.DeclaringType == typeof(Enumerable))
            && call.Arguments.Count is 1 or 2)
        {
            return TranslateSemiJoin(call.Arguments[0], call.Arguments.Count == 2 ? call.Arguments[1] : null);
        }

        // a.Contacts.All(c => ...) as !a.Contacts.Any(c => !(...)): Id NOT IN (SELECT AccountId FROM Contact WHERE NOT ...)
        if (method.Name == nameof(Queryable.All)
            && (method.DeclaringType == typeof(Queryable) || method.DeclaringType == typeof(Enumerable))
            && call.Arguments.Count == 2
            && StripQuote(call.Arguments[1]) is LambdaExpression all)
        {
            return TranslateSemiJoin(call.Arguments[0], Expression.Lambda(Expression.Not(all.Body), all.Parameters)) is { } any
                ? Negate(any)
                : null;
        }

        // a.Interests.HasFlag(Interest.Golf) on a [Flags] enum multi-select picklist => Interests INCLUDES ('Golf')
        if (method.Name == nameof(Enum.HasFlag) && method.DeclaringType == typeof(Enum) && call.Object != null
            && TranslateField(call.Object) is { } flagsField && SalesforceMultiSelect.IsFlagsEnum(flagsField.ProviderClrType))
        {
            return TranslateValue(StripConvert(call.Arguments[0]), flagsField) is SoqlValue flag
                ? Polymorphic(flagsField, new SoqlIncludes(flagsField, [flag], Excludes: false), nullMatches: false)
                : null;
        }

        // values.Contains(a.Field): Enumerable.Contains, List<T>.Contains or MemoryExtensions.Contains
        if (method.Name == nameof(Enumerable.Contains))
        {
            var (collection, item) = call switch
            {
                { Object: null, Arguments.Count: 2 } => (call.Arguments[0], call.Arguments[1]),
                { Object: not null, Arguments.Count: 1 } => (call.Object, call.Arguments[0]),
                _ => (null, null)
            };

            // a.Interests.Contains("Golf") on a multi-select picklist => Interests INCLUDES ('Golf')
            if (collection != null && item != null
                && TranslateField(StripSpanConversion(collection)) is { } multiSelect
                && SalesforceMultiSelect.IsStringCollection(multiSelect.ProviderClrType))
            {
                return TranslateValue(item, null) is SoqlValue value
                    ? Polymorphic(multiSelect, new SoqlIncludes(multiSelect, [value], Excludes: false), nullMatches: false)
                    : null;
            }

            // A date's part too: days.Contains(a.CreatedDate.DayOfWeek) => DAY_IN_WEEK(CreatedDate) IN (1, 7)
            if (collection != null && item != null && TranslateField(item) is { } inField && (inField.IsPlainField || IsDatePart(inField)))
            {
                // context.Contacts.Select(c => c.AccountId).Contains(a.Id) => Id IN (SELECT AccountId FROM Contact)
                if (IsQuery(StripSpanConversion(collection)))
                {
                    return TranslateContainsSemiJoin(inField, StripSpanConversion(collection));
                }

                return TranslateIn(inField, StripSpanConversion(collection)) is { } @in
                    ? Polymorphic(inField, @in, nullMatches: false)
                    : null;
            }
        }

        return null;
    }

    /// <summary>
    /// <c>RecordType.DeveloperName = 'Enterprise'</c> (or <c>IN (...)</c> for several), through a parent relationship when
    /// <paramref name="pathPrefix"/> is set (<c>Account.</c>).
    /// </summary>
    public static SoqlNode RecordTypeCheck(string pathPrefix, IReadOnlyList<string> recordTypes, bool equal)
    {
        var field = new SoqlField(pathPrefix + Metadata.Internal.SalesforceRecordTypes.DiscriminatorField, typeof(string), null);
        if (recordTypes.Count == 1)
        {
            return new SoqlBinary(equal ? "=" : "!=", field, new SoqlValue(Expression.Constant(recordTypes[0]), null));
        }

        var @in = new SoqlIn(field, recordTypes.Select(t => new SoqlValue(Expression.Constant(t), null)).ToList());
        return equal ? @in : new SoqlNot(@in);
    }

    /// <summary><c>What.Type = 'Account'</c>: the polymorphic relationship's parent is of this type.</summary>
    public static SoqlNode PolymorphicTypeCheck(string path, string type, bool equal = true)
        => new SoqlBinary(equal ? "=" : "!=", new SoqlField(path + ".Type", typeof(string), null), new SoqlValue(Expression.Constant(type), null));

    /// <summary>
    /// A filter on a field of a polymorphic parent (e.g. <c>t.WhatAccount.Name</c>). For parents of other types the
    /// field is null in EF Core, so the filter is <c>Type = T AND filter</c>, or <c>Type != T OR filter</c> when a null
    /// value matches (e.g. <c>!= "x"</c>). SOQL only allows filtering polymorphic relationships by Id and Name.
    /// </summary>
    private SoqlNode? Polymorphic(SoqlField field, SoqlNode node, bool nullMatches)
    {
        // ((EnterpriseAccount)a).Tier on a query of the hierarchy's root: the field is shared by all record types, but only
        // the derived type's records have the property.
        if (field is { RecordTypes: null, PolymorphicType: null, Property.DeclaringType: IEntityType { BaseType: not null } declaring }
            && field.Name.EndsWith(field.Property.GetSalesforceFieldName(), StringComparison.Ordinal)
            && Metadata.Internal.SalesforceRecordTypes.Filter(declaring) is { } filter)
        {
            var prefix = field.Name[..^field.Property.GetSalesforceFieldName().Length];
            var restricted = prefix.Length == 0
                ? !declaring.IsAssignableFrom(soql.EntityType)
                : soql.Blocks.FirstOrDefault(b => b.Path + "." == prefix) is { } parent && !declaring.IsAssignableFrom(parent.EntityType);
            if (restricted)
            {
                node = new SoqlBinary("AND", RecordTypeCheck(prefix, filter, equal: true), node);
            }
        }

        // A field of a parent mapped to a record type: the same, with the parent's record type.
        if (field is { PolymorphicType: null, RecordTypes: { } recordTypes, RecordTypePath: { } recordTypePath })
        {
            return nullMatches
                ? new SoqlBinary("OR", RecordTypeCheck(recordTypePath + ".", recordTypes, equal: false), node)
                : new SoqlBinary("AND", RecordTypeCheck(recordTypePath + ".", recordTypes, equal: true), node);
        }

        if (field.PolymorphicType is not { } type)
        {
            return node;
        }

        if (field.PolymorphicLeaf is not ("Id" or "Name") && !(type == "User" && UserNameFields.Contains(field.PolymorphicLeaf!)))
        {
            reportError?.Invoke(
                $"SOQL can only filter a polymorphic relationship ('{field.PolymorphicPath}') by Id and Name"
                + (type == "User" ? $" (and a User by {string.Join(", ", UserNameFields)})" : "")
                + $", not '{field.PolymorphicLeaf}'. Filter by a query of the parents instead: context.Set<Parent>().Where(p => ...).Select(p => p.Id)"
                + ".Contains(x.LookupId), a semi-join.");
            return null;
        }

        return nullMatches
            ? new SoqlBinary("OR", PolymorphicTypeCheck(field.PolymorphicPath!, type, equal: false), node)
            : new SoqlBinary("AND", PolymorphicTypeCheck(field.PolymorphicPath!, type), node);
    }

    /// <summary>
    /// The fields of the Name object, which SOQL reads a polymorphic relationship as in a filter, that hold a user's values
    /// (checked in an org). For other parents they can be blank where the record's own aren't: <c>Who.Email</c> was null for a contact
    /// with an email.
    /// </summary>
    private static readonly string[] UserNameFields = ["Alias", "Email", "FirstName", "IsActive", "LastName", "ProfileId", "Username"];

    /// <summary>
    /// A comparison on a field of a polymorphic parent. For <c>=</c> and <c>!=</c>, whether a null field matches depends
    /// on the value, which may be a parameter: decided when the SOQL is generated. Other operators never match null.
    /// </summary>
    private SoqlNode? PolymorphicComparison(SoqlField field, SoqlBinary comparison, SoqlNode value)
    {
        // g.Sum(o => o.Amount) < 5: a group of nulls sums to 0 in LINQ, and to null in Salesforce.
        if (field is { IsAggregate: true, Function: "SUM" } && value is SoqlValue or SoqlCurrencyLiteral)
        {
            return new SoqlSumComparison(comparison);
        }

        if (field is { PolymorphicType: null, RecordTypes: { } recordTypes, RecordTypePath: { } recordTypePath })
        {
            return comparison.Operator is ("=" or "!=") && value is SoqlValue recordTypeValue
                ? new SoqlPolymorphicComparison(recordTypePath, "", comparison, recordTypeValue, recordTypes)
                : Polymorphic(field, comparison, nullMatches: false);
        }

        if (field.PolymorphicType is not { } type || comparison.Operator is not ("=" or "!=") || value is not SoqlValue soqlValue)
        {
            return Polymorphic(field, comparison, nullMatches: false);
        }

        // Validates the field (Id and Name only).
        return Polymorphic(field, comparison, nullMatches: false) == null
            ? null
            : new SoqlPolymorphicComparison(field.PolymorphicPath!, type, comparison, soqlValue);
    }

    /// <summary>
    /// <c>Equals</c> compares types as well as values: <c>((int?)1).Equals(1L)</c> is false. Values of different types
    /// are never equal, whatever SOQL would say.
    /// </summary>
    private SoqlNode? TranslateEquals(Expression left, Expression right)
    {
        // Only the boxing to object that Equals(object) adds is ignored; casts written in the query count.
        var leftType = Unwrap(StripBoxing(left).Type);
        var rightType = Unwrap(StripBoxing(right).Type);

        // An entity and a variable of a type of its hierarchy are compared by key.
        var entityOfHierarchy = (StripConvert(StripBoxing(left)) is StructuralTypeShaperExpression || StripConvert(StripBoxing(right)) is StructuralTypeShaperExpression)
                                && (leftType.IsAssignableFrom(rightType) || rightType.IsAssignableFrom(leftType));
        return leftType != rightType && leftType != typeof(object) && rightType != typeof(object) && !entityOfHierarchy
            ? new SoqlBool(false)
            : TranslateComparison(left, right, "=");
    }

    /// <summary>
    /// Explains a failed translation caused by a member that isn't mapped (e.g. a computed property), which is the most
    /// common reason and otherwise produces only a generic error.
    /// </summary>
    public void ReportUnmappedMembers(Expression expression)
    {
        if (reportError == null)
        {
            return;
        }

        new UnmappedMemberFinder(reportError).Visit(expression);
    }

    private sealed class UnmappedMemberFinder(Action<string> reportError) : ExpressionVisitor
    {
        protected override Expression VisitMember(MemberExpression node)
        {
            if (node.Expression is { } instance
                && StripConvert(instance) is StructuralTypeShaperExpression { StructuralType: IEntityType entityType }
                && entityType.FindProperty(node.Member) == null
                && entityType.FindNavigation(node.Member) == null
                && entityType.FindComplexProperty(node.Member) == null
                // Mapped, though not as a property of the model: the translation says what can be done with it.
                && Metadata.Internal.SalesforcePolymorphicProperty.For(entityType).All(p => p.Property.Name != node.Member.Name))
            {
                reportError(CoreStrings.QueryUnableToTranslateMember(node.Member.Name, entityType.DisplayName()));
            }

            return base.VisitMember(node);
        }

        protected override Expression VisitExtension(Expression node) => node;
    }

    private SoqlNode? TranslateSemiJoin(Expression source, Expression? predicate)
    {
        if (translateSubquery?.Invoke(source) is not { QueryExpression: SoqlExpression child } subquery
            || child.IsCount
            || child.IsAggregate)
        {
            return null;
        }

        // The correlation comes from a navigation (a.Contacts.Any(...)) or is written in Any's predicate
        // (context.Contacts.Any(c => c.AccountId == a.Id && ...)).
        var correlation = child.Correlation;

        if (predicate != null)
        {
            var lambda = (LambdaExpression)StripQuote(predicate);
            var body = ReplacingExpressionVisitor.Replace(lambda.Parameters[0], subquery.ShaperExpression, lambda.Body);
            var predicateTranslator = new SoqlTranslator(child, translateSubquery, reportEnclosingField: _reportEnclosingField);
            var translated = predicateTranslator.TranslatePredicate(body);

            if (predicateTranslator.Correlation is { } predicateCorrelation)
            {
                if (correlation != null && correlation != predicateCorrelation)
                {
                    // c.LastName == a.Name, taken for a correlation: a comparison with the enclosing row's field.
                    predicateTranslator.ReportEnclosingComparison(predicateCorrelation, correlation);
                    return null;
                }

                correlation = predicateCorrelation;
            }

            switch (translated)
            {
                case null:
                    return null;
                case SoqlBool { Value: false }:
                    return new SoqlBool(false);
                case SoqlBool { Value: true }:
                    break;
                default:
                    child = child.WithPredicate(translated);
                    break;
            }
        }

        if (correlation is not var (outer, inner))
        {
            return null;
        }

        // As Salesforce takes a semi-join (verified against an org): not paged, and with no semi-join of its own.
        if (child.HasLimitOrOffset)
        {
            reportError?.Invoke("Any() and All() over a query in a filter become a semi-join (Id IN (SELECT ...)), which SOQL can't page: remove Take and Skip from the subquery.");
            return null;
        }

        if (child.Predicate != null && HasSemiJoin(child.Predicate))
        {
            reportError?.Invoke("SOQL doesn't nest semi-joins: the condition of Any() or All() over a query in a filter can't use another subquery "
                                + "(Any(), All(), or Contains over a query of another object). Filter by one of them, and the other in a separate query or on the client.");
            return null;
        }

        // Refused by Salesforce ("The inner and outer selects should not be on the same object type", "Entity 'Task' is not
        // supported for semi join inner selects"): a count of the children is evaluated on the client instead.
        var sameObject = string.Equals(child.ObjectName, soql.ObjectName, StringComparison.OrdinalIgnoreCase);
        if (sameObject || NoSemiJoinObjects.Contains(child.ObjectName))
        {
            reportError?.Invoke(
                $"Any() and All() over a query in a filter become a semi-join ({outer.Name} IN (SELECT {inner.Name} FROM {child.ObjectName} ...)), and "
                + (sameObject
                    ? $"SOQL's semi-joins can't query the same object as the outer query ({child.ObjectName})"
                    : $"Salesforce doesn't allow {child.ObjectName} in a semi-join's inner query")
                + ". Compare a count of the child relationship instead (x.Children.Count(...) > 0, or == 0), which reads the rows with their children and "
                + $"filters them on the client, or query {child.ObjectName} for its '{inner.Name}' values first and filter by them with Contains.");
            return null;
        }

        // The subquery selects only the correlated field: Id IN (SELECT AccountId FROM Contact WHERE ...)
        return new SoqlSemiJoin(outer, child.WithProjection([inner], []), Negated: false);
    }

    /// <summary>A query of an object (<c>context.Contacts.Select(c =&gt; c.AccountId)</c>), not a list of values.</summary>
    private static bool IsQuery(Expression expression)
    {
        while (expression is MethodCallExpression { Arguments.Count: > 0 } call
               && (call.Method.DeclaringType == typeof(Queryable) || call.Method.DeclaringType == typeof(Enumerable)))
        {
            expression = call.Arguments[0];
        }

        return expression is EntityQueryRootExpression;
    }

    // Objects Salesforce doesn't allow in a semi-join's inner query (verified against an org, but for EventAttendee).
    private static readonly HashSet<string> NoSemiJoinObjects = new(StringComparer.OrdinalIgnoreCase)
    {
        "ActivityHistory", "Attachment", "ContentDocumentLink", "Event", "EventAttendee", "Note", "OpenActivity", "Task"
    };

    /// <summary>
    /// <c>context.Contacts.Select(c =&gt; c.AccountId).Contains(a.Id)</c>: the semi-join <c>Id IN (SELECT AccountId FROM
    /// Contact)</c>, as Salesforce allows it (verified against an org): Id or lookup fields of the two objects themselves,
    /// pointing to the same object, the inner query on another object, without ORDER BY, LIMIT or its own semi-joins.
    /// A null matches a null in the inner query's results, as in LINQ (verified against an org: <c>AccountId IN (SELECT
    /// AccountId FROM Opportunity)</c> has a contact with no account when an opportunity has none, and <c>NOT IN</c>
    /// doesn't, and the inner query's nulls don't empty a <c>NOT IN</c> as they would in SQL).
    /// </summary>
    private SoqlNode? TranslateContainsSemiJoin(SoqlField outer, Expression source)
    {
        var subquery = translateSubquery?.Invoke(source);
        if (subquery is not { QueryExpression: SoqlExpression child })
        {
            reportError?.Invoke("Contains over a query of another object becomes a semi-join (Id IN (SELECT ...)), but its query can't be translated.");
            return null;
        }

        // Distinct (or GroupBy(x).Select(g => g.Key)) doesn't change which values the query has.
        if (child is { GroupBy.Count: 1, Having: null, GroupByModifier: null, HasLimitOrOffset: false, IsCount: false }
            && child.Projection.All(f => !f.IsAggregate))
        {
            child = child.WithGroupBy([]).WithProjection(child.Projection.Select(f => f with { Alias = null, IsOptional = f.Name.Contains('.') }).ToList(), child.Blocks);
            subquery = subquery.UpdateQueryExpression(child);
        }

        var inner = new SoqlTranslator(child).TranslateField(subquery.ShaperExpression);
        var objectName = child.ObjectName;
        string? refused = child switch
        {
            { IsRaw: true } or { IsSearch: true } => "its query can't be a FromSoql or Search() query",
            { IsCount: true } or { CountsRows: true } or { IsAggregate: true } => "its query can't be grouped or aggregated",
            { HasLimitOrOffset: true } => "SOQL doesn't allow LIMIT or OFFSET in it: remove Take and Skip from the inner query",
            { Correlation: not null } => "its query can't read the outer row (as a navigation's collection does): use Any with a condition instead, "
                                         + "e.g. a.Contacts.Any(c => c.LastName == x)",
            _ when string.Equals(objectName, soql.ObjectName, StringComparison.OrdinalIgnoreCase)
                => $"SOQL's semi-joins can't query the same object as the outer query ({objectName})",
            _ when NoSemiJoinObjects.Contains(objectName) => $"Salesforce doesn't allow {objectName} in a semi-join's inner query",
            _ when child.Predicate != null && HasSemiJoin(child.Predicate)
                => "SOQL doesn't nest semi-joins: the inner query's filter can't use Any() or Contains over another query",
            _ when inner is not { IsPlainField: true } || inner.Name.Contains('.')
                => $"its query must select one field of {objectName} itself (an Id or a lookup), not a computed value or a parent's field",
            _ when outer.Name.Contains('.') => $"the value tested must be a field of the queried object itself, not a parent's ('{outer.Name}')",
            _ when !IsReference(outer) => $"SOQL's semi-joins compare Id or lookup fields, and '{outer.Name}' isn't the key or a foreign key of the model",
            _ when !IsReference(inner) => $"SOQL's semi-joins compare Id or lookup fields, and the inner query's '{inner.Name}' isn't the key or a foreign key of the model",
            _ when ReferencedObjects(outer) is { } left && ReferencedObjects(inner) is { } right && !left.Overlaps(right)
                => $"'{outer.Name}' and '{inner.Name}' don't point to the same object ({string.Join("/", left)} and {string.Join("/", right)})",
            _ => null
        };
        if (refused != null)
        {
            reportError?.Invoke($"Contains over a query of {objectName} becomes a semi-join ({outer.Name} IN (SELECT ... FROM {objectName})), but {refused}.");
            return null;
        }

        // The order doesn't change which values the query has (and SOQL doesn't allow it in the inner query).
        return new SoqlSemiJoin(outer, child.AsInnerQuery().WithOrderings([]).WithProjection([inner! with { Alias = null }], []), Negated: false);
    }

    private static bool HasSemiJoin(SoqlNode node)
        => node switch
        {
            SoqlSemiJoin => true,
            SoqlBinary binary => HasSemiJoin(binary.Left) || HasSemiJoin(binary.Right),
            SoqlNot not => HasSemiJoin(not.Operand),
            _ => false
        };

    /// <summary>An Id or lookup field: the entity's key, or a foreign key.</summary>
    private static bool IsReference(SoqlField field)
        => field.Property is { } property && (property.IsPrimaryKey() || property.IsForeignKey());

    /// <summary>The objects an Id or lookup field points to (the entity's own for its key), or null when not known.</summary>
    private static HashSet<string>? ReferencedObjects(SoqlField field)
    {
        if (field.Property is not { } property)
        {
            return null;
        }

        var objects = property.IsPrimaryKey() && property.DeclaringType is IEntityType owner
            ? [owner.GetRootType().GetSalesforceObjectName()]
            : property.GetContainingForeignKeys().Select(fk => fk.PrincipalEntityType.GetRootType().GetSalesforceObjectName()).ToList();
        return objects.Count == 0 ? null : new HashSet<string>(objects, StringComparer.OrdinalIgnoreCase);
    }

    private static SoqlNode? TranslateIn(SoqlField field, Expression collection)
    {
        switch (collection)
        {
            case QueryParameterExpression parameter:
                return new SoqlInParameter(field, new SoqlValue(parameter, field.Property) { TargetType = field.ComparedAs });

            case ConstantExpression { Value: IEnumerable values and not string }:
                return new SoqlIn(field, values.Cast<object?>()
                    .Select(v => new SoqlValue(Expression.Constant(v), field.Property) { TargetType = field.ComparedAs })
                    .ToList());

            case NewArrayExpression { NodeType: ExpressionType.NewArrayInit } array:
            {
                var items = array.Expressions.Select(e => TranslateValue(e, field) as SoqlValue).ToList();
                return items.Any(i => i == null) ? null : new SoqlIn(field, items!);
            }

            default:
                return null;
        }
    }

    /// <summary>
    /// A value must be a constant, a query parameter or a date literal; anything referencing the query is rejected.
    /// </summary>
    private static SoqlNode? TranslateValue(Expression expression, SoqlField? comparedTo)
    {
        var stripped = StripConvert(expression);

        // DateOnly.FromDateTime(EF.Functions.DateLiteral(...)) for Date fields
        if (stripped is MethodCallExpression { Method.Name: nameof(DateOnly.FromDateTime), Arguments: [var dateTime] } fromDateTime
            && fromDateTime.Method.DeclaringType == typeof(DateOnly)
            && StripConvert(dateTime) is MethodCallExpression { } inner
            && inner.Method == DateLiteralMethod)
        {
            stripped = inner;
        }

        if (stripped is MethodCallExpression call && call.Method == DateLiteralMethod)
        {
            return StripConvert(call.Arguments[1]) is var literal && literal is ConstantExpression or QueryParameterExpression
                ? new SoqlDateLiteral(literal)
                : null;
        }

        // EF.Functions.Currency("USD", 5000) => USD5000
        if (stripped is MethodCallExpression currency && currency.Method == CurrencyMethod)
        {
            return StripConvert(currency.Arguments[1]) is var isoCode && isoCode is ConstantExpression or QueryParameterExpression
                   && StripConvert(currency.Arguments[2]) is var amount && amount is ConstantExpression or QueryParameterExpression
                ? new SoqlCurrencyLiteral(isoCode, amount)
                : null;
        }

        // new TimeSpan(10, 30, 0), new DateTime(...): EF Core leaves constructors over constants to the provider.
        if (stripped is not (ConstantExpression or QueryParameterExpression) && ConstantEvaluator.TryEvaluate(stripped, out var evaluated))
        {
            stripped = evaluated;
        }

        return stripped is ConstantExpression or QueryParameterExpression || ParameterValueExpression.IsComputedValue(stripped)
            ? new SoqlValue(stripped, comparedTo?.Property)
            {
                TargetType = comparedTo?.ComparedAs
            }
            : null;
    }

    /// <summary>Evaluates expressions built only from constants, such as <c>new TimeSpan(10, 30, 0)</c>.</summary>
    private sealed class ConstantEvaluator : ExpressionVisitor
    {
        private bool _evaluatable = true;

        public static bool TryEvaluate(Expression expression, out ConstantExpression constant)
        {
            var checker = new ConstantEvaluator();
            checker.Visit(expression);

            if (!checker._evaluatable)
            {
                constant = null!;
                return false;
            }

            var value = Expression.Lambda<Func<object?>>(Expression.Convert(expression, typeof(object))).Compile(preferInterpretation: true)();
            constant = Expression.Constant(value, expression.Type);
            return true;
        }

        public override Expression? Visit(Expression? node)
        {
            // Anything that depends on the query (shapers, reads, parameters, lambdas) can't be evaluated up front.
            if (node is ParameterExpression or LambdaExpression or MethodCallExpression || node?.NodeType == ExpressionType.Extension)
            {
                _evaluatable = false;
                return node;
            }

            return _evaluatable ? base.Visit(node) : node;
        }
    }

    private static (string Function, Type Type)? DatePartFunction(MemberInfo member)
        => member.Name switch
        {
            nameof(DateTime.Year) => ("CALENDAR_YEAR", typeof(int)),
            nameof(DateTime.Month) => ("CALENDAR_MONTH", typeof(int)),
            nameof(DateTime.Day) => ("DAY_IN_MONTH", typeof(int)),
            nameof(DateTime.DayOfYear) => ("DAY_IN_YEAR", typeof(int)),
            // 1 (Sunday) to 7 (Saturday), .NET's 0 to 6: converted as values are written and read (SoqlField.IsDayInWeek).
            nameof(DateTime.DayOfWeek) => ("DAY_IN_WEEK", typeof(DayOfWeek)),
            nameof(DateTime.Hour) => ("HOUR_IN_DAY", typeof(int)),
            nameof(DateTime.Date) => ("DAY_ONLY", typeof(DateOnly)),
            _ => null
        };

    private static bool IsDatePart(SoqlField field)
        => field.Function is "CALENDAR_YEAR" or "CALENDAR_MONTH" or "DAY_IN_MONTH" or "DAY_IN_YEAR" or "DAY_IN_WEEK" or "HOUR_IN_DAY" or "DAY_ONLY";

    private static bool IsDateType(Type type)
        => Unwrap(type) is var t && (t == typeof(DateTime) || t == typeof(DateTimeOffset) || t == typeof(DateOnly));

    private static Type Unwrap(Type type) => Nullable.GetUnderlyingType(type) ?? type;

    private static Expression StripSpanConversion(Expression expression)
    {
        // C# 14 binds array.Contains(x) to MemoryExtensions.Contains(ReadOnlySpan<T>, T) via op_Implicit.
        while (expression is MethodCallExpression { Method.Name: "op_Implicit", Arguments.Count: 1 } implicitCall)
        {
            expression = implicitCall.Arguments[0];
        }

        return StripConvert(expression);
    }

    internal static Expression StripConvert(Expression expression)
    {
        while (expression is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert)
        {
            expression = convert.Operand;
        }

        return expression;
    }

    private static Expression StripBoxing(Expression expression)
    {
        while (expression is UnaryExpression { NodeType: ExpressionType.Convert, Type: var type } convert && type == typeof(object))
        {
            expression = convert.Operand;
        }

        return expression;
    }

    internal static Expression StripQuote(Expression expression)
        => expression is UnaryExpression { NodeType: ExpressionType.Quote } quote ? quote.Operand : expression;

    private static bool IsBoolean(SoqlField field) => Unwrap(field.ProviderClrType) == typeof(bool);

    private static string? ComparisonOperator(ExpressionType nodeType)
        => nodeType switch
        {
            ExpressionType.Equal => "=",
            ExpressionType.NotEqual => "!=",
            ExpressionType.GreaterThan => ">",
            ExpressionType.GreaterThanOrEqual => ">=",
            ExpressionType.LessThan => "<",
            ExpressionType.LessThanOrEqual => "<=",
            _ => null
        };

    /// <summary>
    /// The <c>??</c> an operand is, or whose member it is (<c>(c.Birthdate ?? cutoff).Year</c>,
    /// <c>c.Birthdate.GetValueOrDefault().Month</c>), or null.
    /// </summary>
    internal static BinaryExpression? CoalesceOf(Expression expression)
    {
        var operand = StripConvert(expression);
        while (operand is MemberExpression { Expression: { } instance })
        {
            operand = StripConvert(instance);
        }

        // Not a member of a read the shaper defaults (a polymorphic parent's non-nullable member): the member of the read.
        return operand is BinaryExpression { NodeType: ExpressionType.Coalesce } coalesce
               && (operand == StripConvert(expression) || coalesce.Right is not DefaultExpression)
            ? coalesce
            : null;
    }

    private static bool CallsDbFunction(Expression expression)
    {
        var finder = new FieldFinder(e => e is MethodCallExpression call && call.Method.GetParameters().Any(p => p.ParameterType == typeof(DbFunctions)));
        finder.Visit(expression);
        return finder.Found;
    }

    /// <summary>
    /// The fallback compared with the value as Salesforce compares them (text as SOQL's <c>=</c>, ignoring case; the rest as
    /// LINQ does), or null for types without the operator.
    /// </summary>
    private static Expression? FallbackComparison(Expression fallback, Expression value, string op)
    {
        if (op is "=" or "!=" && fallback.Type == typeof(string) && value.Type == typeof(string))
        {
            Expression equal = Expression.Call(typeof(SalesforceClientText).GetMethod(nameof(SalesforceClientText.AreEqual))!, fallback, value);
            return op == "=" ? equal : Expression.Not(equal);
        }

        var type = op switch
        {
            "=" => ExpressionType.Equal,
            "!=" => ExpressionType.NotEqual,
            "<" => ExpressionType.LessThan,
            "<=" => ExpressionType.LessThanOrEqual,
            ">" => ExpressionType.GreaterThan,
            _ => ExpressionType.GreaterThanOrEqual
        };
        try
        {
            return Expression.MakeBinary(type, fallback, value);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static string Mirror(string op)
        => op switch
        {
            ">" => "<",
            ">=" => "<=",
            "<" => ">",
            "<=" => ">=",
            _ => op
        };
}
