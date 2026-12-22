using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;

namespace Sussman.EntityFrameworkCore.Salesforce.Query.Expressions.Internal;

/// <summary>
/// Query root for <c>FromSoql</c>: a hand-written SOQL query whose rows are materialized as the entity type.
/// <see cref="Format"/> holds <c>{0}</c>-style placeholders for <see cref="Arguments"/>, which EF Core turns into query
/// parameters (like captured variables), so one compiled query serves every argument value.
/// </summary>
/// <summary>Holds a FromSoql argument so that it is extracted as a query parameter.</summary>
public sealed class FromSoqlArgument(object? value)
{
    public readonly object? Value = value;
}

public sealed class FromSoqlQueryRootExpression : EntityQueryRootExpression
{
    public FromSoqlQueryRootExpression(IAsyncQueryProvider queryProvider, IEntityType entityType, string format, IReadOnlyList<Expression> arguments)
        : base(queryProvider, entityType)
    {
        Format = format;
        Arguments = arguments;
    }

    public FromSoqlQueryRootExpression(IEntityType entityType, string format, IReadOnlyList<Expression> arguments)
        : base(entityType)
    {
        Format = format;
        Arguments = arguments;
    }

    public string Format { get; }

    public IReadOnlyList<Expression> Arguments { get; }

    public override Expression DetachQueryProvider() => new FromSoqlQueryRootExpression(EntityType, Format, Arguments);

    public override EntityQueryRootExpression UpdateEntityType(IEntityType entityType)
        => QueryProvider == null
            ? new FromSoqlQueryRootExpression(entityType, Format, Arguments)
            : new FromSoqlQueryRootExpression(QueryProvider, entityType, Format, Arguments);

    protected override Expression VisitChildren(ExpressionVisitor visitor)
    {
        var arguments = Arguments.Select(visitor.Visit).ToList();
        return arguments.SequenceEqual(Arguments)
            ? this
            : QueryProvider == null
                ? new FromSoqlQueryRootExpression(EntityType, Format, arguments!)
                : new FromSoqlQueryRootExpression(QueryProvider, EntityType, Format, arguments!);
    }

    protected override void Print(ExpressionPrinter expressionPrinter)
        => expressionPrinter.Append($"FromSoql({EntityType.DisplayName()}, \"{Format}\")");

    // Part of EF Core's compiled-query cache key.
    public override bool Equals(object? obj)
        => obj is FromSoqlQueryRootExpression other
           && base.Equals(other)
           && Format == other.Format
           && Arguments.SequenceEqual(other.Arguments, ExpressionEqualityComparer.Instance);

    public override int GetHashCode() => HashCode.Combine(base.GetHashCode(), Format, Arguments.Count);
}
