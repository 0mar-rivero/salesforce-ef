using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Salesforce.EntityFrameworkCore.Query.Expressions;

public enum SoqlBulkOperationKind
{
    Delete,
    Update
}

/// <summary>A field set by <c>ExecuteUpdate</c>, to a constant or a query parameter.</summary>
public sealed record SoqlBulkSetter(SoqlField Field, IProperty Property, Expression Value);

/// <summary>
/// <c>ExecuteDelete</c>/<c>ExecuteUpdate</c>: query the Ids of matching records with <see cref="IdQuery"/>, then
/// delete or update them through sObject Collections. Evaluates to the number of records affected.
/// </summary>
public sealed class SoqlBulkOperationExpression(
    SoqlBulkOperationKind kind,
    SoqlExpression idQuery,
    IReadOnlyList<SoqlBulkSetter> setters,
    bool useBulkApi = false) : Expression
{
    public SoqlBulkOperationKind Kind { get; } = kind;

    /// <summary>Marked with <c>WithBulkApi()</c>: run as a Bulk API job whatever the number of records.</summary>
    public bool UseBulkApi { get; } = useBulkApi;
    public SoqlExpression IdQuery { get; } = idQuery;
    public IReadOnlyList<SoqlBulkSetter> Setters { get; } = setters;

    public override ExpressionType NodeType => ExpressionType.Extension;
    public override Type Type => typeof(int);

    protected override Expression VisitChildren(ExpressionVisitor visitor) => this;
}
