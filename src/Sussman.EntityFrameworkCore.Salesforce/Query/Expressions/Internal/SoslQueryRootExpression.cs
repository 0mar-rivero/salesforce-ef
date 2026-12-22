using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;

namespace Sussman.EntityFrameworkCore.Salesforce.Query.Expressions.Internal;

/// <summary>
/// Query root for <c>Search</c>: the records of the entity's object that a SOSL search finds. <see cref="Terms"/> is
/// extracted as a query parameter, so one compiled query serves every search.
/// </summary>
public sealed class SoslQueryRootExpression : EntityQueryRootExpression
{
    public SoslQueryRootExpression(IAsyncQueryProvider queryProvider, IEntityType entityType, Expression terms, SalesforceSearchScope scope)
        : base(queryProvider, entityType)
    {
        Terms = terms;
        Scope = scope;
    }

    public SoslQueryRootExpression(IEntityType entityType, Expression terms, SalesforceSearchScope scope)
        : base(entityType)
    {
        Terms = terms;
        Scope = scope;
    }

    public Expression Terms { get; }

    public SalesforceSearchScope Scope { get; }

    public override Expression DetachQueryProvider() => new SoslQueryRootExpression(EntityType, Terms, Scope);

    public override EntityQueryRootExpression UpdateEntityType(IEntityType entityType)
        => QueryProvider == null
            ? new SoslQueryRootExpression(entityType, Terms, Scope)
            : new SoslQueryRootExpression(QueryProvider, entityType, Terms, Scope);

    protected override Expression VisitChildren(ExpressionVisitor visitor)
    {
        var terms = visitor.Visit(Terms);
        return terms == Terms
            ? this
            : QueryProvider == null
                ? new SoslQueryRootExpression(EntityType, terms, Scope)
                : new SoslQueryRootExpression(QueryProvider, EntityType, terms, Scope);
    }

    protected override void Print(ExpressionPrinter expressionPrinter)
        => expressionPrinter.Append($"Search({EntityType.DisplayName()}, {Scope})");

    // Part of EF Core's compiled-query cache key.
    public override bool Equals(object? obj)
        => obj is SoslQueryRootExpression other
           && base.Equals(other)
           && Scope == other.Scope
           && ExpressionEqualityComparer.Instance.Equals(Terms, other.Terms);

    public override int GetHashCode() => HashCode.Combine(base.GetHashCode(), Scope);
}
