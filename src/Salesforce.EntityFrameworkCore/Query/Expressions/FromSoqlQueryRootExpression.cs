using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;

namespace Salesforce.EntityFrameworkCore.Query.Expressions;

/// <summary>
/// Query root for <c>FromSoql</c>: a hand-written SOQL query whose rows are materialized as the entity type.
/// <see cref="Format"/> holds <c>{0}</c>-style placeholders for <see cref="Arguments"/>.
/// </summary>
public sealed class FromSoqlQueryRootExpression : EntityQueryRootExpression
{
    public FromSoqlQueryRootExpression(IAsyncQueryProvider queryProvider, IEntityType entityType, string format, object?[] arguments)
        : base(queryProvider, entityType)
    {
        Format = format;
        Arguments = arguments;
    }

    public FromSoqlQueryRootExpression(IEntityType entityType, string format, object?[] arguments)
        : base(entityType)
    {
        Format = format;
        Arguments = arguments;
    }

    public string Format { get; }

    public object?[] Arguments { get; }

    public override Expression DetachQueryProvider() => new FromSoqlQueryRootExpression(EntityType, Format, Arguments);

    public override EntityQueryRootExpression UpdateEntityType(IEntityType entityType)
        => QueryProvider == null
            ? new FromSoqlQueryRootExpression(entityType, Format, Arguments)
            : new FromSoqlQueryRootExpression(QueryProvider, entityType, Format, Arguments);

    protected override void Print(ExpressionPrinter expressionPrinter)
        => expressionPrinter.Append($"FromSoql({EntityType.DisplayName()}, \"{Format}\")");

    // Part of EF Core's compiled-query cache key.
    public override bool Equals(object? obj)
        => obj is FromSoqlQueryRootExpression other
           && base.Equals(other)
           && Format == other.Format
           && Arguments.SequenceEqual(other.Arguments);

    public override int GetHashCode() => HashCode.Combine(base.GetHashCode(), Format, Arguments.Length);
}
