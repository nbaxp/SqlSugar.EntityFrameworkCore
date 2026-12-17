using System.Linq.Expressions;

namespace SqlSugar.EntityFrameworkCore.Query.Internal;

/// <summary>
/// 把表达式中的参数替换为新的参数实例（用于重建 lambda）。
/// </summary>
internal sealed class ParameterRebinder(IReadOnlyList<ParameterExpression> from, IReadOnlyList<ParameterExpression> to) : ExpressionVisitor
{
    protected override Expression VisitParameter(ParameterExpression node)
    {
        for (var i = 0; i < from.Count; i++)
        {
            if (node == from[i])
            {
                return to[i];
            }
        }

        return base.VisitParameter(node);
    }
}
