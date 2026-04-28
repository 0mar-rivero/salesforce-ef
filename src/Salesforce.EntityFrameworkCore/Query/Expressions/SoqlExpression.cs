using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Salesforce.EntityFrameworkCore.Query.Expressions;

public record Ordering(Expression Expression, bool IsAscending);

public class SoqlExpression : Expression
{
    public SoqlExpression(IEntityType entityType)
        : this(entityType, null, null, null, null, null)
    {
    }

    private SoqlExpression(
        IEntityType entityType, 
        IReadOnlyList<Expression>? projection, 
        Expression? predicate, 
        IReadOnlyList<Ordering>? orderings,
        Expression? limit, 
        Expression? offset)
    {
        EntityType = entityType;
        Projection = projection;
        Predicate = predicate;
        Orderings = orderings;
        Limit = limit;
        Offset = offset;
    }

    public override ExpressionType NodeType => ExpressionType.Extension;
    public override Type Type => typeof(object);

    public IEntityType EntityType { get; }
    public IReadOnlyList<Expression>? Projection { get; }
    public Expression? Predicate { get; }
    public IReadOnlyList<Ordering>? Orderings { get; }
    public Expression? Limit { get; }
    public Expression? Offset { get; }

    public SoqlExpression Update(
        IReadOnlyList<Expression>? projection, 
        Expression? predicate, 
        IReadOnlyList<Ordering>? orderings,
        Expression? limit, 
        Expression? offset)
    {
        return projection == Projection && predicate == Predicate && orderings == Orderings && limit == Limit && offset == Offset
            ? this
            : new SoqlExpression(EntityType, projection, predicate, orderings, limit, offset);
    }

    public SoqlExpression Update(Expression? limit, Expression? offset)
        => Update(Projection, Predicate, Orderings, limit, offset);

    protected override Expression VisitChildren(ExpressionVisitor visitor) => this;

    public override string ToString() 
    {
        var result = $"SELECT ... FROM {EntityType.Name}";
        if (Limit != null) result += $" LIMIT {Limit}";
        if (Offset != null) result += $" OFFSET {Offset}";
        return result;
    }
}
