using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Sussman.Salesforce;
using Microsoft.EntityFrameworkCore;

namespace Sussman.EntityFrameworkCore.Salesforce.Query.Expressions.Internal;

/// <summary>Base type of the translated SOQL predicate tree.</summary>
public abstract record SoqlNode;

/// <summary>
/// A selectable item: a field (e.g. <c>Name</c>, <c>Account.Name</c>), a function over a field
/// (<c>CALENDAR_YEAR(CreatedDate)</c>, <c>SUM(Amount)</c>), or a child relationship subquery.
/// </summary>
/// <param name="Name">The field path. For a subquery column, the child relationship name.</param>
/// <param name="ProviderClrType">The CLR type values are read as (after value conversion).</param>
/// <param name="Property">The mapped property, if the item is a plain field.</param>
public sealed record SoqlField(string Name, Type ProviderClrType, IProperty? Property) : SoqlNode
{
    /// <summary>A SOQL function applied to the field, e.g. <c>CALENDAR_YEAR</c> or <c>SUM</c>.</summary>
    public string? Function { get; init; }

    /// <summary>
    /// For a function of a mapped field (<c>CALENDAR_YEAR(CreatedDate)</c>, <c>SUM(Amount)</c>, whose <see cref="Property"/>
    /// is null): the field's property, for what Salesforce can do with the field (filter on it, sort by it).
    /// </summary>
    public IProperty? FunctionOf { get; init; }

    /// <summary>Whether <see cref="Function"/> is an aggregate (only valid in SELECT, HAVING and ORDER BY of grouped queries).</summary>
    public bool IsAggregate { get; init; }

    /// <summary>Alias in the SELECT list; results are read by alias when set.</summary>
    public string? Alias { get; init; }

    /// <summary>Read through an optional (left-joined) parent relationship, so it may be null for any type.</summary>
    public bool IsOptional { get; init; }

    /// <summary>For a child relationship subquery column: the subquery.</summary>
    public SoqlExpression? Subquery { get; init; }

    /// <summary>
    /// For a field of a parent reached through a polymorphic relationship (e.g. <c>What</c> on Task, which can be an
    /// Account or an Opportunity): the parent object this field belongs to. The field is selected inside
    /// <c>TYPEOF {PolymorphicPath} WHEN {PolymorphicType} THEN ... END</c> and is null for parents of other types.
    /// </summary>
    public string? PolymorphicType { get; init; }

    /// <summary>The polymorphic relationship path, e.g. <c>What</c>.</summary>
    public string? PolymorphicPath { get; init; }

    /// <summary>The field's name relative to the polymorphic relationship, e.g. <c>Name</c> for <c>What.Name</c>.</summary>
    public string PolymorphicLeaf => PolymorphicPath == null ? Name : Name[(PolymorphicPath.Length + 1)..];

    /// <summary>
    /// For a field of a parent mapped to record types (<c>HasSalesforceRecordType</c>, or a derived type of a record type
    /// hierarchy): their developer names. The field reads as null when the parent at <see cref="RecordTypePath"/> is of
    /// another record type, so such a parent isn't loaded as this entity.
    /// </summary>
    public IReadOnlyList<string>? RecordTypes { get; init; }

    /// <summary>The parent relationship path checked for <see cref="RecordTypes"/>, e.g. <c>Account</c>.</summary>
    public string? RecordTypePath { get; init; }

    /// <summary>
    /// Values written into <see cref="Name"/>'s <c>{0}</c>, <c>{1}</c>, ... when the SOQL is generated, e.g. the point
    /// of <c>DISTANCE(Location__c, GEOLOCATION({0}, {1}), {2})</c>.
    /// </summary>
    public IReadOnlyList<SoqlValue>? Arguments { get; init; }

    /// <summary>
    /// For an aggregate of a group's rows that match a condition (<c>g.Count(o =&gt; o.IsWon)</c>): the condition. SOQL's
    /// aggregates take none, so the field isn't selected by its own query: it's read from another query of the groups,
    /// whose <c>WHERE</c> adds the condition, and joined with its group by the key (see <see cref="Query.Internal.SoqlConditionalAggregates"/>).
    /// </summary>
    public SoqlNode? Condition { get; init; }

    /// <summary>
    /// Whether this is <c>DAY_IN_WEEK</c>, whose values, 1 (Sunday) to 7 (Saturday), are read as and compared with .NET's
    /// <see cref="DayOfWeek"/>, 0 to 6.
    /// </summary>
    public bool IsDayInWeek => Function == "DAY_IN_WEEK";

    /// <summary>
    /// For a function, the type the values compared with it are written as (<see cref="SoqlValue.TargetType"/>). A
    /// <see cref="DayOfWeek"/> only for <c>DAY_IN_WEEK</c>, not for an aggregate of a picklist mapped to that enum.
    /// </summary>
    public Type? ComparedAs
        => Function == null || (!IsDayInWeek && (Nullable.GetUnderlyingType(ProviderClrType) ?? ProviderClrType) == typeof(DayOfWeek))
            ? null
            : ProviderClrType;

    public bool IsPlainField => Function == null && Subquery == null;

    /// <summary>Name of the property holding the value in a JSON record.</summary>
    public string ResultName => Alias ?? Name;

    /// <summary>The field as written in WHERE, GROUP BY, HAVING and ORDER BY.</summary>
    public string Expression => Function == null ? Name : $"{Function}({Name})";
}

/// <summary>
/// A value: a <see cref="ConstantExpression"/> or a query parameter resolved when the query executes.
/// <paramref name="Property"/> is the property it is compared to, used to apply value converters.
/// </summary>
public sealed record SoqlValue(Expression Value, IProperty? Property) : SoqlNode
{
    /// <summary>Type the value must be rendered as, when it differs from the CLR value (e.g. a date for DAY_ONLY, a <see cref="DayOfWeek"/> for DAY_IN_WEEK).</summary>
    public Type? TargetType { get; init; }
}

/// <summary>A comparison (<c>=</c>, <c>!=</c>, <c>&lt;</c>, ...) or logical (<c>AND</c>, <c>OR</c>) operation.</summary>
public sealed record SoqlBinary(string Operator, SoqlNode Left, SoqlNode Right) : SoqlNode;

public sealed record SoqlNot(SoqlNode Operand) : SoqlNode;

/// <summary>
/// <c>SUM(field) op value</c> in HAVING, as LINQ's <c>Sum</c> evaluates it. Salesforce's <c>SUM</c> of a group whose
/// values are all null is null, where LINQ's is 0, so the null groups match when the comparison holds for 0
/// (<c>SUM(Amount) &lt; 5 OR SUM(Amount) = null</c>) and only then (<c>SUM(Amount) != 0 AND SUM(Amount) != null</c>).
/// Whether it holds is known once the value is: a parameter's when the query runs. <paramref name="Negated"/>: the
/// condition that holds exactly when the comparison doesn't (the opposite comparison, or for a null value, true).
/// </summary>
public sealed record SoqlSumComparison(SoqlBinary Comparison, bool Negated = false) : SoqlNode;

/// <summary>A constant condition. SOQL has no boolean literals, so it renders as an always true/false Id test.</summary>
public sealed record SoqlBool(bool Value) : SoqlNode;

public enum SoqlLikeKind
{
    StartsWith,
    EndsWith,
    Contains,

    /// <summary>A pattern as written, with its % and _ wildcards (<c>EF.Functions.Like</c>).</summary>
    Pattern
}

public sealed record SoqlLike(SoqlField Field, SoqlValue Pattern, SoqlLikeKind Kind) : SoqlNode;

/// <summary><c>Field IN (...)</c>; <paramref name="Values"/> holds the values (constants or parameters).</summary>
public sealed record SoqlIn(SoqlField Field, IReadOnlyList<SoqlValue> Values) : SoqlNode;

/// <summary>
/// <c>Field INCLUDES ('a;b')</c> on a multi-select picklist: the field has all of a value's selections (several values
/// are ORed). <c>EXCLUDES</c> when <paramref name="Excludes"/>.
/// </summary>
public sealed record SoqlIncludes(SoqlField Field, IReadOnlyList<SoqlValue> Values, bool Excludes) : SoqlNode;

/// <summary><c>Field IN :collection</c> where the collection is a query parameter.</summary>
public sealed record SoqlInParameter(SoqlField Field, SoqlValue Collection) : SoqlNode;

/// <summary>
/// <c>field = value</c> or <c>field != value</c> on a field of a polymorphic parent (<c>t.WhatAccount.Name</c>). For
/// parents of other types the field is null in EF Core, so this becomes <c>Type = T AND filter</c>, or
/// <c>Type != T OR filter</c> when a null field satisfies the comparison, which for a parameter is only known when
/// the query runs.
/// </summary>
/// <remarks>
/// With <paramref name="RecordTypes"/>, the same for a field of a parent mapped to record types (<paramref name="Type"/>
/// unused), checked with <c>Path.RecordType.DeveloperName</c>.
/// </remarks>
public sealed record SoqlPolymorphicComparison(
    string Path, string Type, SoqlBinary Comparison, SoqlValue Value, IReadOnlyList<string>? RecordTypes = null) : SoqlNode;

/// <summary><c>Field IN (...)</c> with pre-formatted literals, used when a long IN list is split into batches.</summary>
public sealed record SoqlInLiterals(SoqlField Field, IReadOnlyList<string> Literals) : SoqlNode;

/// <summary>A SOQL date literal such as <c>TODAY</c> or <c>LAST_N_DAYS:30</c>, validated when rendered.</summary>
public sealed record SoqlDateLiteral(Expression Literal) : SoqlNode;

/// <summary>A boolean parameter used as a whole condition (<c>Where(c =&gt; flag)</c>): always true or always false.</summary>
public sealed record SoqlBoolParameter(QueryParameterExpression Parameter) : SoqlNode;

/// <summary>
/// A condition computed only from query parameters (e.g. <c>fallback == dept</c>, from a branch of a <c>?:</c>): always
/// true or always false, decided when the query runs.
/// </summary>
public sealed record SoqlBoolValue(Expression Value) : SoqlNode;

/// <summary>A currency literal such as <c>USD5000</c>: an amount in a given currency, validated when rendered.</summary>
public sealed record SoqlCurrencyLiteral(Expression IsoCode, Expression Amount) : SoqlNode;

/// <summary>
/// A semi-join (<c>Field IN (SELECT ...)</c>) or anti-join (<c>Field NOT IN (SELECT ...)</c>).
/// <paramref name="Subquery"/> selects a single Id or reference field.
/// </summary>
public sealed record SoqlSemiJoin(SoqlField Field, SoqlExpression Subquery, bool Negated) : SoqlNode;

public sealed record SoqlOrdering(SoqlField Field, bool IsAscending)
{
    /// <summary>
    /// Nulls sort as the highest value, last ascending and first descending (<c>ASC NULLS LAST</c>, <c>DESC NULLS FIRST</c>),
    /// rather than as the lowest: an ordering by <c>field ?? fallback</c> whose fallback is above every value the field
    /// can hold (<c>c.Birthdate ?? DateOnly.MaxValue</c>). Reversing the ordering keeps it.
    /// </summary>
    public bool NullsHigh { get; init; }

    /// <summary>
    /// An ordering by <c>Field ?? Fallback</c> (a constant or a query parameter) sorted on the client, because where the
    /// fallback sorts among the field's values isn't known: never sent as SOQL (see <see cref="Query.Internal.SoqlClientSort"/>).
    /// </summary>
    public System.Linq.Expressions.Expression? Fallback { get; init; }

    /// <summary>
    /// A child subquery's ordering by <see cref="Fallback"/> whose children are sorted on the client
    /// (<see cref="Query.Internal.SoqlClientOrdering.OfCoalesces"/>): sent when the query runs as the field's ordering with its
    /// nulls first or last if the fallback's value is below or above every value the field can hold, and otherwise left out
    /// of the subquery, with its <c>LIMIT</c> (<see cref="Query.Internal.SalesforceQuerySqlGenerator.AsSent"/>).
    /// </summary>
    public bool SortedOnClient { get; init; }
}

/// <summary>
/// An entity materialized from a contiguous range of the value buffer, starting at <paramref name="Offset"/>.
/// <paramref name="Path"/> is the parent relationship path (e.g. <c>Account</c> or <c>Account.Owner</c>), or
/// <c>null</c> for the queried object itself.
/// </summary>
public sealed record SoqlEntityBlock(IEntityType EntityType, int Offset, string? Path, bool IsOptional, string? PolymorphicType = null);

/// <summary>
/// A single-object SOQL query:
/// <c>SELECT items FROM Object [WHERE ...] [GROUP BY ...] [HAVING ...] [ORDER BY ...] [LIMIT n] [OFFSET m]</c>.
/// Instances are immutable; the <c>With*</c> methods return modified copies that keep the same <see cref="QueryId"/>.
/// </summary>
public class SoqlExpression : Expression
{
    public SoqlExpression(IEntityType entityType)
    {
        EntityType = entityType;
        QueryId = new object();
        Projection = CreateEntityProjection(entityType, path: null, optional: false);
        Blocks = [new SoqlEntityBlock(entityType, 0, null, false)];
    }

    public override ExpressionType NodeType => ExpressionType.Extension;
    public override Type Type => typeof(object);

    /// <summary>Identifies the query across immutable copies, e.g. to tell outer from inner references.</summary>
    public object QueryId { get; }

    public IEntityType EntityType { get; }

    public string ObjectName => EntityType.GetSalesforceObjectName();

    /// <summary>For a child relationship subquery: the relationship name used in FROM (e.g. <c>Contacts</c>).</summary>
    public string? FromRelationship { get; private set; }

    /// <summary>Items selected, in value-buffer order.</summary>
    public IReadOnlyList<SoqlField> Projection { get; private set; }

    /// <summary>Entities materialized from the value buffer (the queried object and joined parents).</summary>
    public IReadOnlyList<SoqlEntityBlock> Blocks { get; private set; }

    public SoqlNode? Predicate { get; private set; }
    public IReadOnlyList<SoqlField> GroupBy { get; private set; } = [];

    /// <summary><c>ROLLUP</c> or <c>CUBE</c> around the <see cref="GroupBy"/> fields, or null.</summary>
    public string? GroupByModifier { get; private set; }
    public SoqlNode? Having { get; private set; }
    public IReadOnlyList<SoqlOrdering> Orderings { get; private set; } = [];
    public Expression? Limit { get; private set; }
    public Expression? Offset { get; private set; }

    /// <summary>When set, the query is <c>SELECT COUNT() ...</c> and yields a single row containing the count.</summary>
    public bool IsCount { get; private set; }

    /// <summary>
    /// Counts the rows of a grouped query (the number of groups) instead of returning them; an aggregate query's
    /// <c>totalSize</c> is its number of groups.
    /// </summary>
    public bool CountsRows { get; private set; }

    public SoqlExpression AsRowCount()
    {
        var copy = Copy();
        copy.CountsRows = true;
        copy.Orderings = [];
        return copy;
    }

    /// <summary>Include deleted and archived records (executes through <c>queryAll</c>).</summary>
    public bool IncludeDeleted { get; private set; }

    /// <summary>
    /// For a correlated subquery: the outer field and this query's field that must be equal (e.g. the outer
    /// <c>Account.Id</c> and <c>Contact.AccountId</c>).
    /// </summary>
    public (SoqlField Outer, SoqlField Inner)? Correlation { get; private set; }

    /// <summary>
    /// Stop reading after this many rows (for <c>First</c>/<c>Single</c> over a <c>FromSoql</c> query, whose text can't
    /// get a LIMIT).
    /// </summary>
    public int? ClientRowLimit { get; private set; }

    /// <summary>
    /// A child subquery whose order is its read's reversed (<c>Last</c>): merged with another read of the relationship
    /// that takes some of the children in no order, that read would take them from the end.
    /// </summary>
    public bool IsOrderReversed { get; private set; }

    public SoqlExpression WithOrderReversed()
    {
        var copy = Copy();
        copy.IsOrderReversed = true;
        return copy;
    }

    public SoqlExpression WithClientRowLimit(int limit)
    {
        var copy = Copy();
        copy.ClientRowLimit = limit;
        return copy;
    }

    /// <summary>
    /// What the client computes from the rows instead of returning them: a count of a page (<c>Take(5).Count()</c>), the
    /// groups of a final <c>GroupBy</c>, or <c>DefaultIfEmpty</c>'s default. Nothing can be composed onto it.
    /// </summary>
    public SoqlClientOperation? ClientOperation { get; private set; }

    public SoqlExpression WithClientOperation(SoqlClientOperation? operation)
    {
        var copy = Copy();
        copy.ClientOperation = operation;
        return copy;
    }

    /// <summary>For <c>FromSoql</c>: the SOQL text, with <c>{0}</c>-style placeholders for <see cref="RawArguments"/>.</summary>
    public string? RawSoql { get; private set; }

    public IReadOnlyList<Expression> RawArguments { get; private set; } = [];

    /// <summary>A hand-written query: nothing can be composed onto it.</summary>
    public bool IsRaw => RawSoql != null;

    public SoqlExpression AsRaw(string soql, IReadOnlyList<Expression> arguments)
    {
        var copy = Copy();
        copy.RawSoql = soql;
        copy.RawArguments = arguments;
        return copy;
    }

    /// <summary>For <c>Search</c>: the SOSL search terms (a constant or a query parameter).</summary>
    public Expression? SearchTerms { get; private set; }

    /// <summary>For <c>Search</c>: the fields searched.</summary>
    public SalesforceSearchScope SearchScope { get; private set; }

    /// <summary>A SOSL search (<c>FIND {...} RETURNING Object(...)</c>) instead of a SOQL query.</summary>
    public bool IsSearch => SearchTerms != null;

    public SoqlExpression AsSearch(Expression? terms, SalesforceSearchScope scope)
    {
        var copy = Copy();
        copy.SearchTerms = terms;
        copy.SearchScope = scope;
        return copy;
    }

    public bool HasLimitOrOffset => Limit != null || Offset != null;

    public bool IsAggregate => GroupBy.Count > 0 || Projection.Any(f => f.IsAggregate);

    private SoqlExpression Copy() => (SoqlExpression)MemberwiseClone();

    public SoqlExpression WithProjection(IReadOnlyList<SoqlField> projection, IReadOnlyList<SoqlEntityBlock> blocks)
    {
        var copy = Copy();
        copy.Projection = projection;
        copy.Blocks = blocks;
        return copy;
    }

    public SoqlExpression WithPredicate(SoqlNode predicate)
    {
        var copy = Copy();
        copy.Predicate = Predicate == null ? predicate : new SoqlBinary("AND", Predicate, predicate);
        return copy;
    }

    public SoqlExpression ReplacePredicate(SoqlNode? predicate)
    {
        var copy = Copy();
        copy.Predicate = predicate;
        return copy;
    }

    public SoqlExpression WithHaving(SoqlNode having)
    {
        var copy = Copy();
        copy.Having = Having == null ? having : new SoqlBinary("AND", Having, having);
        return copy;
    }

    public SoqlExpression WithoutHaving()
    {
        var copy = Copy();
        copy.Having = null;
        return copy;
    }

    public SoqlExpression WithGroupBy(IReadOnlyList<SoqlField> groupBy, string? modifier = null)
    {
        var copy = Copy();
        copy.GroupBy = groupBy;
        copy.GroupByModifier = modifier;
        // Orderings before GroupBy don't affect the groups.
        copy.Orderings = [];
        return copy;
    }

    public SoqlExpression WithOrderings(IReadOnlyList<SoqlOrdering> orderings)
    {
        var copy = Copy();
        copy.Orderings = orderings;
        copy.IsOrderedByConstant = false;
        return copy;
    }

    /// <summary>
    /// Ordered by a value that's the same for every row (<c>OrderBy(c =&gt; 3)</c>): no ORDER BY, so the rows have no order
    /// (for <c>Last</c> and <c>ElementAt</c>), but a <c>ThenBy</c> can follow.
    /// </summary>
    public bool IsOrderedByConstant { get; private set; }

    public SoqlExpression WithConstantOrdering()
    {
        var copy = Copy();
        copy.Orderings = [];
        copy.IsOrderedByConstant = true;
        return copy;
    }

    public SoqlExpression WithLimit(Expression? limit)
    {
        var copy = Copy();
        copy.Limit = limit;
        return copy;
    }

    public SoqlExpression WithOffset(Expression? offset)
    {
        var copy = Copy();
        copy.Offset = offset;
        return copy;
    }

    /// <summary>Adds <c>WITH USER_MODE</c> (only to the top-level query; SOQL doesn't allow it in subqueries).</summary>
    public bool UserMode { get; private set; }

    public SoqlExpression WithUserMode()
    {
        var copy = Copy();
        copy.UserMode = true;
        return copy;
    }

    /// <summary>Read through a Bulk API 2.0 query job (<c>WithBulkApi()</c>).</summary>
    public bool UsesBulkApi { get; private set; }

    public SoqlExpression WithBulkApi()
    {
        var copy = Copy();
        copy.UsesBulkApi = true;
        return copy;
    }

    public SoqlExpression WithoutBulkApi()
    {
        var copy = Copy();
        copy.UsesBulkApi = false;
        return copy;
    }

    public SoqlExpression WithIncludeDeleted()
    {
        var copy = Copy();
        copy.IncludeDeleted = true;
        return copy;
    }

    public SoqlExpression WithCorrelation(SoqlField outer, SoqlField inner)
    {
        var copy = Copy();
        copy.Correlation = (outer, inner);
        return copy;
    }

    /// <summary>The query as a subquery of another: its user mode and Bulk API use are the enclosing query's.</summary>
    public SoqlExpression AsInnerQuery()
    {
        var copy = Copy();
        copy.UserMode = false;
        copy.UsesBulkApi = false;
        return copy;
    }

    /// <summary>The query on its own, no longer correlated to an enclosing one.</summary>
    public SoqlExpression WithoutCorrelation()
    {
        var copy = Copy();
        copy.Correlation = null;
        return copy;
    }

    public SoqlExpression AsChildSubquery(string relationshipName)
    {
        var copy = Copy();
        copy.FromRelationship = relationshipName;
        copy.Correlation = null;
        return copy;
    }

    public SoqlExpression AsCount()
    {
        var copy = Copy();
        copy.Projection = [];
        copy.Blocks = [];
        copy.Orderings = [];
        copy.IsCount = true;
        return copy;
    }

    /// <summary>Selects only aggregate (and grouped) items; entity blocks are dropped.</summary>
    public SoqlExpression AsAggregate(IReadOnlyList<SoqlField> items)
    {
        var copy = Copy();
        copy.Projection = items;
        copy.Blocks = [];
        if (GroupBy.Count == 0)
        {
            copy.Orderings = [];
        }

        return copy;
    }

    /// <summary>Appends a parent entity reached through <paramref name="path"/> and returns its offset.</summary>
    /// <param name="polymorphicType">
    /// For a polymorphic relationship (e.g. <c>What</c>), the parent object type this join reads (e.g. <c>Account</c>).
    /// </param>
    public SoqlExpression AddJoin(IEntityType entityType, string path, bool optional, out int offset, string? polymorphicType = null)
    {
        offset = Projection.Count;
        var copy = Copy();

        // A parent mapped to record types is null when it's of another type.
        var recordTypes = Metadata.Internal.SalesforceRecordTypes.Filter(entityType);
        if (polymorphicType != null && (recordTypes != null || entityType.IsAbstract()))
        {
            // TYPEOF branches can't select the parent's record type, so it couldn't be checked. (A hierarchy's root without
            // a record type is loaded as the root type.)
            throw new InvalidOperationException(
                $"'{entityType.DisplayName()}' is mapped to record types, so it can't be the parent of the polymorphic "
                + $"relationship '{path}': SOQL can't read a polymorphic parent's record type. Use an entity type without "
                + "HasSalesforceRecordType (the root of a record type hierarchy) in the polymorphic lookup's allowed types.");
        }

        var recordType = recordTypes;
        optional |= recordType != null;
        var fields = CreateEntityProjection(entityType, path, optional);
        if (polymorphicType != null)
        {
            fields = fields.Select(f => f with { PolymorphicType = polymorphicType, PolymorphicPath = path }).ToList();
        }

        if (recordType != null)
        {
            fields = fields.Select(f => f with { RecordTypes = recordType, RecordTypePath = path }).ToList();
            copy.Projection = [..Projection, ..fields, new SoqlField(path + ".RecordType.DeveloperName", typeof(string), null) { IsOptional = true, RecordTypePath = path }];
        }
        else
        {
            copy.Projection = [..Projection, ..fields];
        }

        copy.Blocks = [..Blocks, new SoqlEntityBlock(entityType, offset, path, optional, polymorphicType)];
        return copy;
    }

    /// <summary>Appends a child relationship subquery column and returns its index.</summary>
    public SoqlExpression AddSubquery(SoqlExpression subquery, out int index)
    {
        index = Projection.Count;
        var copy = Copy();
        copy.Projection =
        [
            ..Projection,
            new SoqlField(subquery.FromRelationship!, typeof(IReadOnlyList<Microsoft.EntityFrameworkCore.Storage.ValueBuffer>), null)
            {
                Subquery = subquery
            }
        ];
        return copy;
    }

    public SoqlEntityBlock? FindBlock(int offset) => Blocks.FirstOrDefault(b => b.Offset == offset);

    public static IReadOnlyList<SoqlField> CreateEntityProjection(IEntityType entityType, string? path, bool optional)
        // Flattened: complex type members (e.g. BillingAddress.City) are read from the entity's own value buffer.
        // Record type hierarchies: the fields of every type the rows can be (see SalesforceRecordTypes.Layout).
        => Metadata.Internal.SalesforceRecordTypes.Layout(entityType)
            .Select(p => CreateField(p, path) with { IsOptional = optional })
            .ToList();

    public static SoqlField CreateField(IProperty property, string? path = null)
        => new(
            path == null ? property.GetSalesforceFieldName() : path + "." + property.GetSalesforceFieldName(),
            property.GetTypeMapping().Converter?.ProviderClrType ?? property.ClrType,
            property);

    protected override Expression VisitChildren(ExpressionVisitor visitor) => this;

    public override string ToString()
        => new Query.Internal.SalesforceQuerySqlGenerator().Generate(this);
}

public enum SoqlClientOperationKind
{
    /// <summary><c>Count()</c> of a page (after <c>Skip</c>/<c>Take</c>): its rows, counted on the client.</summary>
    Count,
    LongCount,
    Any,
    All,

    /// <summary>A final <c>GroupBy</c>: the rows, grouped on the client by their key's values.</summary>
    Groups,

    /// <summary><c>DefaultIfEmpty()</c>: the rows, or the default when there are none.</summary>
    DefaultIfEmpty,

    /// <summary>
    /// <c>Sum</c>, <c>Average</c>, <c>Min</c> or <c>Max</c> of values SOQL can't aggregate (a page's, a <c>GROUP BY</c>'s):
    /// the values, aggregated on the client (<see cref="SoqlClientOperation.RowsResult"/>).
    /// </summary>
    Aggregate,

    /// <summary>
    /// The rows filtered or ordered by aggregates of their children (<c>Where(a =&gt; a.Contacts.Count &gt; 2)</c>,
    /// <c>OrderByDescending(a =&gt; a.Contacts.Count)</c>), which SOQL can't: read with their children's subqueries and
    /// filtered and sorted on the client (<see cref="SoqlClientOperation.RowFilters"/>, <see cref="SoqlClientOperation.RowOrderings"/>)
    /// before they're shaped, then paged (<see cref="SoqlClientOperation.RowsPaging"/>) and counted or aggregated
    /// (<see cref="SoqlClientOperation.RowsResult"/>) there too.
    /// </summary>
    ChildAggregates,

    /// <summary>
    /// Groups filtered or ordered by a conditional aggregate (<c>Where(x =&gt; x.Won &gt; 2)</c> after
    /// <c>Select(g =&gt; new { g.Key, Won = g.Count(o =&gt; o.IsWon) })</c>), which is read from another query (see
    /// <see cref="SoqlField.Condition"/>): every group is read, then filtered, sorted and paged on the client
    /// (<see cref="SoqlClientOperation.GroupFilters"/>, <see cref="SoqlClientOperation.GroupOrderings"/>,
    /// <see cref="SoqlClientOperation.GroupOffset"/>, <see cref="SoqlClientOperation.GroupLimits"/>) before they're shaped.
    /// Only <c>Where</c>, <c>OrderBy</c>/<c>ThenBy</c>, <c>Skip</c>/<c>Take</c>, <c>First</c> and <c>Select</c> can follow.
    /// </summary>
    ConditionalGroups
}

/// <summary>See <see cref="SoqlExpression.ClientOperation"/>.</summary>
public sealed record SoqlClientOperation(SoqlClientOperationKind Kind)
{
    /// <summary>
    /// For <c>Count</c>/<c>Any</c>/<c>All</c> with a condition, after <c>Skip</c>/<c>Take</c>: <c>SELECT COUNT()</c> of
    /// the rows matching it, run for the Ids of the page's rows (<see cref="IdField"/> <c>IN</c> those).
    /// </summary>
    public SoqlExpression? CountQuery { get; init; }

    public SoqlField? IdField { get; init; }

    /// <summary>
    /// For <c>DefaultIfEmpty</c>: the row when there are none (the default, or a constant selected after it); null for the
    /// query's shaper over a row of nulls (after a <c>Select</c> of the row's fields).
    /// </summary>
    public Expression? DefaultRow { get; init; }

    /// <summary>
    /// For <c>DefaultIfEmpty</c> followed by a <c>Where</c>: its condition, which the query's rows are filtered by in SOQL
    /// and the default row is tested with, as a record whose fields are all null (see
    /// <see cref="Query.Internal.SoqlClientFilter.HoldsForNulls"/>); the default row is returned when it holds and
    /// <see cref="ExistsQuery"/> reads no row.
    /// </summary>
    public SoqlNode? Condition { get; init; }

    /// <summary>For <c>DefaultIfEmpty</c> with a <see cref="Condition"/>: the query before it, reading at most one row.</summary>
    public SoqlExpression? ExistsQuery { get; init; }

    /// <summary>
    /// For <c>Count</c>/<c>Any</c>/<c>All</c> with a condition, after <c>Skip</c>/<c>Take</c> of distinct values or groups
    /// (which have no Ids): the condition, evaluated on the client over the page's rows as Salesforce evaluates it.
    /// </summary>
    public Query.Internal.SoqlClientFilter? ClientFilter { get; init; }

    /// <summary>
    /// For <c>Groups</c>: what's computed from the groups on the client (<c>groups =&gt; groups.Where(...).Take(5)</c>), a
    /// sequence (of one value for <c>Count</c>, <c>Any</c> or <c>All</c>), or null for the groups themselves.
    /// </summary>
    public LambdaExpression? GroupsResult { get; init; }

    /// <summary>
    /// For <c>Aggregate</c>, <c>ChildAggregates</c> followed by a count or an aggregate, and <c>DefaultIfEmpty</c> followed by an aggregate SOQL can't compute: what's computed from the
    /// rows (with the default row) on the client (<c>rows =&gt; new[] { rows.Max() }</c>), a sequence of one value.
    /// </summary>
    public LambdaExpression? RowsResult { get; init; }

    /// <summary>
    /// For <c>ChildAggregates</c>: the conditions of the rows (over the value buffer, as a shaper reads it) they're filtered
    /// by on the client, computed from their children's subqueries (<c>a.Contacts.Count() &gt; 2</c>).
    /// </summary>
    public IReadOnlyList<Expression> RowFilters { get; init; } = [];

    /// <summary>
    /// For <c>ChildAggregates</c>: the keys (over the value buffer) the rows are sorted by on the client, first, with a
    /// stable sort over the rows read in the query's own <c>ORDER BY</c> (the orderings written after them).
    /// </summary>
    public IReadOnlyList<(Expression Key, bool Ascending)> RowOrderings { get; init; } = [];

    /// <summary>For <c>ChildAggregates</c>: a <c>ThenBy</c> of a field (sent as SOQL's <c>ORDER BY</c>) follows <see cref="RowOrderings"/>.</summary>
    public bool FieldOrderingsFollow { get; init; }

    /// <summary>
    /// For <c>ConditionalGroups</c>: conditions of the groups evaluated on the client, comparisons of counts and sums
    /// (a sum of nulls as 0, as LINQ's) with values, all of them to hold.
    /// </summary>
    public IReadOnlyList<SoqlNode> GroupFilters { get; init; } = [];

    /// <summary>
    /// For <c>ConditionalGroups</c>: orderings of the groups by counts and sums (a sum of nulls as 0), sorted on the client
    /// with a stable sort over the groups in the query's own <c>ORDER BY</c> (the orderings written after them).
    /// </summary>
    public IReadOnlyList<SoqlOrdering> GroupOrderings { get; init; } = [];

    /// <summary>For <c>ConditionalGroups</c>: the groups skipped on the client, after the filters and orderings (a constant or a parameter).</summary>
    public Expression? GroupOffset { get; init; }

    /// <summary>For <c>ConditionalGroups</c>: the most groups returned, after <see cref="GroupOffset"/>: the smallest of these (<c>Take(5).First()</c>).</summary>
    public IReadOnlyList<Expression> GroupLimits { get; init; } = [];

    /// <summary>
    /// For <c>ChildAggregates</c>: the page taken of the rows filtered and sorted on the client, in the order written:
    /// <c>Skip</c>, <c>Take</c> or <c>ElementAt</c> (<see cref="System.Linq.Queryable"/>'s method name) and its count or
    /// index (a constant or a query parameter). SOQL then reads every row, with no <c>LIMIT</c> or <c>OFFSET</c>.
    /// </summary>
    public IReadOnlyList<(string Method, Expression Count)> RowsPaging { get; init; } = [];

    /// <summary>For <c>ChildAggregates</c>: <c>Last</c>, the last row of the sorted (and paged) rows.</summary>
    public bool RowsLast { get; init; }

    /// <summary>
    /// For <c>ChildAggregates</c> paged on the client and followed by <c>Count</c>, <c>LongCount</c>, <c>Any</c> or <c>All</c>
    /// with a condition (<c>Take(10).Any(a =&gt; a.Industry == "Tech")</c>): the count of the page's rows that match it, by
    /// Salesforce over their Ids (<see cref="CountQuery"/> and <see cref="IdField"/>), as after a page SOQL takes.
    /// </summary>
    public SoqlClientOperation? PageCount { get; init; }
}

/// <summary>
/// Shaper placeholder for the groups of a final <c>GroupBy</c> with operators composed onto them on the client
/// (<c>GroupBy(a =&gt; a.Industry).Where(g =&gt; g.Count() &gt; 1).Take(5)</c>): the query grouped and its grouping, and
/// <see cref="Result"/>, LINQ to Objects over the groups (a sequence of this expression's type). Nothing but more of
/// those operators can be composed onto it.
/// </summary>
public sealed class SoqlClientGroupsExpression(ShapedQueryExpression rows, SoqlGroupingExpression grouping, LambdaExpression result) : Expression
{
    public ShapedQueryExpression Rows { get; } = rows;
    public SoqlGroupingExpression Grouping { get; } = grouping;
    public LambdaExpression Result { get; } = result;

    public override ExpressionType NodeType => ExpressionType.Extension;
    public override Type Type { get; } = Query.Internal.SalesforceClientGroups.ElementType(result.ReturnType);

    protected override Expression VisitChildren(ExpressionVisitor visitor) => this;
}

/// <summary>
/// Shaper placeholder for the result of <c>GroupBy</c> before an aggregate <c>Select</c>: carries the key and
/// element expressions (over the source shaper) and the grouped fields, and the filters and orderings of the groups
/// written before the <c>Select</c> (<c>Where(g =&gt; g.Count() &gt; 1)</c>), applied with it.
/// </summary>
public sealed class SoqlGroupingExpression(
    Expression keySelector, Expression elementSelector, Type type, IReadOnlyList<SoqlGroupOperation>? operations = null,
    ShapedQueryExpression? rows = null, bool isClientOnly = false) : Expression
{
    public Expression KeySelector { get; } = keySelector;
    public Expression ElementSelector { get; } = elementSelector;
    public IReadOnlyList<SoqlGroupOperation> Operations { get; } = operations ?? [];

    /// <summary>The query being grouped, before <c>GROUP BY</c>: a final <c>GroupBy</c> reads its rows and groups them on the client.</summary>
    public ShapedQueryExpression? Rows { get; } = rows;

    /// <summary>A key SOQL can't group by (e.g. an entity): only grouped on the client, as a final <c>GroupBy</c>.</summary>
    public bool IsClientOnly { get; } = isClientOnly;

    public SoqlGroupingExpression WithOperation(SoqlGroupOperation operation)
        => new(KeySelector, ElementSelector, Type, [..Operations, operation], Rows, IsClientOnly);

    public override ExpressionType NodeType => ExpressionType.Extension;
    public override Type Type { get; } = type;

    protected override Expression VisitChildren(ExpressionVisitor visitor) => this;
}

/// <summary>A filter (<c>Where</c>) or an ordering (<c>OrderBy</c>/<c>ThenBy</c>) of groups, over the grouping.</summary>
public sealed record SoqlGroupOperation(string Method, LambdaExpression Lambda, bool Ascending = true);

/// <summary>
/// Shaper placeholder for a child collection read from a subquery column of the value buffer.
/// </summary>
/// <remarks>
/// The rows are the window <see cref="ClientOffset"/>/<see cref="ClientLimit"/> of the subquery's (<c>Skip</c> and
/// <c>Take</c> of the children, or the element <c>c.Orders.ElementAt(n)</c> reads): the subquery itself has no
/// <c>OFFSET</c> (Salesforce allows it in a child subquery only when the query returns one record), and may return
/// more rows once merged with another read of the same relationship. Merged, the read may also filter the rows again
/// (<see cref="ClientFilter"/>), sort them in its own order (<see cref="ClientOrdering"/>) or take them in the reversed
/// order (<see cref="IsReversed"/>), before its window.
/// </remarks>
public sealed class SoqlCollectionShaperExpression(
    int columnIndex,
    Expression childShaper,
    SoqlExpression childQuery,
    INavigationBase? navigation,
    Type elementType,
    Type type,
    Expression? clientOffset = null,
    Expression? clientLimit = null,
    Query.Internal.SoqlClientFilter? clientFilter = null,
    bool isReversed = false,
    Query.Internal.SoqlClientOrdering? clientOrdering = null) : Expression
{
    public int ColumnIndex { get; } = columnIndex;
    public Expression ChildShaper { get; } = childShaper;
    public SoqlExpression ChildQuery { get; } = childQuery;
    public INavigationBase? Navigation { get; } = navigation;
    public Type ElementType { get; } = elementType;

    /// <summary>The subquery rows skipped (null for none): a constant, a query parameter, or a value computed from them.</summary>
    public Expression? ClientOffset { get; } = clientOffset;

    /// <summary>The most rows read after <see cref="ClientOffset"/> (null for all).</summary>
    public Expression? ClientLimit { get; } = clientLimit;

    /// <summary>
    /// The read's own filter, applied to the rows of a subquery merged with reads that filter differently (it reads the
    /// rows any of them reads), or null.
    /// </summary>
    public Query.Internal.SoqlClientFilter? ClientFilter { get; } = clientFilter;

    /// <summary>
    /// The rows are read from the last: the read orders the children the opposite way of the merged subquery
    /// (<c>OrderBy(c =&gt; c.LastName).FirstOrDefault()</c> merged with <c>LastOrDefault()</c>).
    /// </summary>
    public bool IsReversed { get; } = isReversed;

    /// <summary>
    /// The read's own order, applied to the rows of a subquery merged with reads that order them differently, or null.
    /// </summary>
    public Query.Internal.SoqlClientOrdering? ClientOrdering { get; } = clientOrdering;

    public override ExpressionType NodeType => ExpressionType.Extension;
    public override Type Type { get; } = type;

    public SoqlCollectionShaperExpression WithColumnIndex(int index)
        => Update(index, ChildShaper, ChildQuery);

    public SoqlCollectionShaperExpression Update(int columnIndex, Expression childShaper, SoqlExpression childQuery)
        => new(columnIndex, childShaper, childQuery, Navigation, ElementType, Type, ClientOffset, ClientLimit, ClientFilter, IsReversed, ClientOrdering);

    public SoqlCollectionShaperExpression WithMergedRows(Query.Internal.SoqlClientFilter? clientFilter, bool isReversed, Query.Internal.SoqlClientOrdering? clientOrdering = null)
        => new(ColumnIndex, ChildShaper, ChildQuery, Navigation, ElementType, Type, ClientOffset, ClientLimit, clientFilter, isReversed, clientOrdering);

    protected override Expression VisitChildren(ExpressionVisitor visitor) => this;
}

/// <summary>
/// An entity whose polymorphic lookup property (e.g. <c>Task.What</c>) is filled from the parent selected with
/// <c>TYPEOF</c>: <see cref="Parents"/> holds one shaper per allowed type, and only the one matching the record's parent
/// type is non-null.
/// </summary>
public sealed class SoqlPolymorphicIncludeExpression(
    Expression entity,
    Sussman.EntityFrameworkCore.Salesforce.Metadata.Internal.SalesforcePolymorphicProperty property,
    IReadOnlyList<Expression> parents) : Expression
{
    public Expression Entity { get; } = entity;
    public Sussman.EntityFrameworkCore.Salesforce.Metadata.Internal.SalesforcePolymorphicProperty Lookup { get; } = property;
    public IReadOnlyList<Expression> Parents { get; } = parents;

    public override ExpressionType NodeType => ExpressionType.Extension;
    public override Type Type => Entity.Type;

    protected override Expression VisitChildren(ExpressionVisitor visitor)
    {
        var entity = visitor.Visit(Entity)!;
        var parents = Parents.Select(p => visitor.Visit(p)!).ToList();
        return entity == Entity && parents.SequenceEqual(Parents) ? this : new SoqlPolymorphicIncludeExpression(entity, Lookup, parents);
    }
}
