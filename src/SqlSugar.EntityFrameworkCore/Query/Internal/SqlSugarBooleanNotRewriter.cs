using System.Linq.Expressions;

namespace SqlSugar.EntityFrameworkCore.Query.Internal;

/// <summary>
/// 布尔谓词的 SQL Server 兼容改写：**裸布尔成员** → <c>成员 = true</c>，<c>!成员</c> → <c>成员 = false</c>。
/// </summary>
/// <remarks>
/// 背景：SqlSugar 会把裸布尔成员渲染成 <c>[BoolProp]</c>、把取反渲染成 <c>NOT [BoolProp]</c>，
/// 而 **SQL Server 没有布尔类型**，这两种写法都非法：
/// <c>An expression of non-boolean type specified in a context where a condition is expected</c>（near 'AND' 或 ')'）。
/// （软删除过滤器 <c>!o.IsDeleted</c>、<c>Where(t =&gt; t.Enabled)</c> 都命中；SQLite/MySQL/PostgreSQL 允许，故此前未暴露。）
/// 改写成 <c>[BoolProp] = @p</c> 后各库都合法，语义等价（对可空 bool 亦成立：NULL 两边都不满足）。
/// 只处理**布尔成员**；比较/复合谓词保持原样（<c>a = b</c>、<c>NOT (a = b)</c> 本就合法）。
/// </remarks>
internal sealed class SqlSugarBooleanNotRewriter : ExpressionVisitor
{
    public static Expression Rewrite(Expression expression)
    {
        var visited = new SqlSugarBooleanNotRewriter().Visit(expression)!;
        return ToPredicate(visited);
    }

    protected override Expression VisitBinary(BinaryExpression node)
    {
        if (node.NodeType is ExpressionType.AndAlso or ExpressionType.OrElse)
        {
            // && / || 的操作数是布尔位置：裸成员要写成 = true
            return node.Update(ToPredicate(node.Left), node.Conversion, ToPredicate(node.Right));
        }

        return base.VisitBinary(node);
    }

    protected override Expression VisitUnary(UnaryExpression node)
    {
        if (node.NodeType == ExpressionType.Not)
        {
            if (IsBooleanColumn(node.Operand))
            {
                return Expression.Equal(Unwrap(node.Operand), Expression.Constant(false, typeof(bool)));
            }

            return Expression.Not(ToPredicate(node.Operand));
        }

        return base.VisitUnary(node);
    }

    /// <summary>把布尔位置上的表达式规整成谓词：裸布尔成员 → <c>成员 = true</c>，其余递归访问。</summary>
    private static Expression ToPredicate(Expression expression)
    {
        var visited = new SqlSugarBooleanNotRewriter().Visit(expression)!;
        return IsBooleanColumn(visited)
            ? Expression.Equal(Unwrap(visited), Expression.Constant(true, typeof(bool)))
            : visited;
    }

    /// <summary>
    /// 是否是“普通布尔列成员”（可以/需要写成 <c>= true</c>）。
    /// <c>Nullable&lt;T&gt;.HasValue</c> 排除：SqlSugar 会把它翻成 <c>IS (NOT) NULL</c>，包成 <c>= true</c> 反而不支持。
    /// </summary>
    private static bool IsBooleanColumn(Expression expression)
        => Unwrap(expression) is MemberExpression { Type: var type } member
           && type == typeof(bool)
           && member.Member.Name != nameof(Nullable<int>.HasValue);

    private static Expression Unwrap(Expression expression)
        => expression is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } unary
            ? Unwrap(unary.Operand)
            : expression;
}
