using System.Linq.Expressions;
using Salesforce.EntityFrameworkCore.Query.Expressions;

namespace Salesforce.EntityFrameworkCore.Query.Internal;

public class SalesforceQuerySqlGenerator
{
    public string Generate(SoqlExpression soqlExpression, IReadOnlyDictionary<string, object?>? parameterValues = null)
    {
        var tableName = soqlExpression.EntityType.ClrType.Name;
        
        string fields;
        if (soqlExpression.Projection != null && soqlExpression.Projection.Count > 0)
        {
            fields = string.Join(", ", soqlExpression.Projection.Select(GetFieldName));
        }
        else
        {
            fields = string.Join(", ", soqlExpression.EntityType.GetProperties().Select(p => p.Name));
            if (string.IsNullOrEmpty(fields))
            {
                fields = "Id"; // Fallback
            }
        }

        var soql = $"SELECT {fields} FROM {tableName}";

        if (soqlExpression.Predicate != null)
        {
            soql += $" WHERE {GenerateWhere(soqlExpression.Predicate, parameterValues)}";
        }

        if (soqlExpression.Orderings != null && soqlExpression.Orderings.Count > 0)
        {
            soql += $" ORDER BY {string.Join(", ", soqlExpression.Orderings.Select(o => $"{GenerateWhere(o.Expression, parameterValues)} {(o.IsAscending ? "ASC" : "DESC")}"))}";
        }

        if (soqlExpression.Limit != null)
        {
            soql += $" LIMIT {GetLiteral(soqlExpression.Limit, parameterValues)}";
        }

        if (soqlExpression.Offset != null)
        {
            soql += $" OFFSET {GetLiteral(soqlExpression.Offset, parameterValues)}";
        }

        return soql;
    }

    private static string GetFieldName(Expression expression)
    {
        if (expression is MemberExpression member)
        {
            return member.Member.Name;
        }

        throw new NotSupportedException($"Projection of {expression.GetType().Name} is not yet supported.");
    }

    private string GenerateWhere(Expression predicate, IReadOnlyDictionary<string, object?>? parameterValues)
    {
        if (predicate is BinaryExpression binary)
        {
            var left = GenerateWhere(binary.Left, parameterValues);
            var right = GenerateWhere(binary.Right, parameterValues);
            var op = binary.NodeType switch
            {
                ExpressionType.Equal => "=",
                ExpressionType.NotEqual => "!=",
                ExpressionType.AndAlso => "AND",
                ExpressionType.OrElse => "OR",
                ExpressionType.GreaterThan => ">",
                ExpressionType.GreaterThanOrEqual => ">=",
                ExpressionType.LessThan => "<",
                ExpressionType.LessThanOrEqual => "<=",
                _ => throw new NotSupportedException($"Binary operator {binary.NodeType} is not supported in SOQL.")
            };
            return $"({left} {op} {right})";
        }

        if (predicate is MemberExpression member)
        {
            return member.Member.Name;
        }

        if (predicate is UnaryExpression unary && unary.NodeType == ExpressionType.Convert)
        {
            return GenerateWhere(unary.Operand, parameterValues);
        }

        return GetLiteral(predicate, parameterValues);
    }

    private static string GetLiteral(Expression expression, IReadOnlyDictionary<string, object?>? parameterValues)
    {
        if (expression is ConstantExpression constant)
        {
            return FormatLiteral(constant.Value);
        }

        if (expression.GetType().Name == "QueryParameterExpression")
        {
            var nameProperty = expression.GetType().GetProperty("Name");
            if (nameProperty != null)
            {
                var name = (string)nameProperty.GetValue(expression)!;
                if (parameterValues != null && parameterValues.TryGetValue(name, out var value))
                {
                    return FormatLiteral(value);
                }
                return ":" + name;
            }
        }

        throw new NotSupportedException($"SOQL generation for {expression.GetType().Name} is not yet supported.");
    }

    private static string FormatLiteral(object? value)
    {
        if (value == null) return "null";
        if (value is string s) return $"'{s.Replace("'", "\\'")}'";
        if (value is bool b) return b ? "TRUE" : "FALSE";
        if (value is DateTime dt) return dt.ToString("yyyy-MM-ddTHH:mm:ssZ");
        return value.ToString()!;
    }
}
