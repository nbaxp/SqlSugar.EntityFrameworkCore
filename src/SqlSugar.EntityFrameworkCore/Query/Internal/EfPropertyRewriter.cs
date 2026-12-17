using System.Linq.Expressions;

namespace SqlSugar.EntityFrameworkCore.Query.Internal;

/// <summary>
/// 把 <c>EF.Property&lt;T&gt;(entity, "Name")</c> 改写为普通成员访问 <c>entity.Name</c>，
/// 使按名称动态访问属性的查询（backend 的 GenericAppService 用它做动态过滤）能交给 SqlSugar 翻译。
/// </summary>
internal sealed class EfPropertyRewriter : ExpressionVisitor
{
    public static Expression Rewrite(Expression expression) => new EfPropertyRewriter().Visit(expression)!;

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        if (node.Method.DeclaringType == typeof(EF) && node.Method.Name == nameof(EF.Property))
        {
            var entity = Unwrap(node.Arguments[0]);
            if (Unwrap(node.Arguments[1]) is ConstantExpression { Value: string propertyName })
            {
                var property = entity.Type.GetProperty(propertyName)
                               ?? throw new NotSupportedException(
                                   $"SqlSugar Provider 无法把 EF.Property 改写为成员访问：类型 {entity.Type.Name} 上不存在属性 '{propertyName}'（影子属性尚未支持）。");
                return Expression.Property(entity, property);
            }
        }

        return base.VisitMethodCall(node);
    }

    private static Expression Unwrap(Expression expression)
        => expression is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } unary
            ? Unwrap(unary.Operand)
            : expression;
}
