using System.Linq.Expressions;

namespace SqlSugar.EntityFrameworkCore.Query.Internal;

/// <summary>
/// 把 lambda 中与查询参数无关的子树（闭包变量、常量运算）折叠为常量，
/// 使 SqlSugar 的表达式解析器只面对参数表达式与常量。
/// </summary>
internal static class SqlSugarExpressionEvaluator
{
    /// <summary>可以安全折叠为常量的节点类型（不含 New/MemberInit 等结构性节点）。</summary>
    private static readonly HashSet<ExpressionType> FoldableNodeTypes =
    [
        ExpressionType.MemberAccess,
        ExpressionType.Call,
        ExpressionType.Convert,
        ExpressionType.ConvertChecked,
        ExpressionType.Not,
        ExpressionType.Negate,
        ExpressionType.NegateChecked,
        ExpressionType.Conditional,
        ExpressionType.Coalesce,
        ExpressionType.ArrayIndex,
        ExpressionType.ArrayLength,
        ExpressionType.Add, ExpressionType.AddChecked, ExpressionType.Subtract, ExpressionType.SubtractChecked,
        ExpressionType.Multiply, ExpressionType.MultiplyChecked, ExpressionType.Divide, ExpressionType.Modulo,
        ExpressionType.And, ExpressionType.Or, ExpressionType.AndAlso, ExpressionType.OrElse,
        ExpressionType.Equal, ExpressionType.NotEqual,
        ExpressionType.LessThan, ExpressionType.LessThanOrEqual,
        ExpressionType.GreaterThan, ExpressionType.GreaterThanOrEqual,
        ExpressionType.ExclusiveOr
    ];

    /// <summary>折叠 <paramref name="expression"/> 中不依赖 <paramref name="parameter"/> 的子树。</summary>
    public static Expression Evaluate(Expression expression, ParameterExpression parameter)
        => Evaluate(expression, [parameter]);

    /// <summary>
    /// 折叠 <paramref name="expression"/> 中不依赖**任一**查询参数的子树。
    /// JOIN 链（含多别名 JOIN）下必须传入全部别名参数，否则引用非 target 别名的子树会被误折叠为常量。
    /// </summary>
    public static Expression Evaluate(Expression expression, IReadOnlyList<ParameterExpression> parameters)
        => new ConstantFoldingVisitor(parameters).Visit(expression)!;

    private sealed class ConstantFoldingVisitor(IReadOnlyList<ParameterExpression> parameters) : ExpressionVisitor
    {
        public override Expression Visit(Expression? node)
        {
            if (node is null)
            {
                return null!;
            }

            var visited = base.Visit(node);

            // 条件为常量时直接选出分支：cond ? a : b → a / b。
            // 否则 SqlSugar 会生成 IF/CASE，而**分支为布尔表达式时 SQL Server 非法**（“无布尔类型”），
            // 且 SqlSugar 的 IIF 也不接受布尔分支（实测 “argument do not support”）。
            // （TenantService.Resolve 里 `配置常量 ? (a==x || b==y) : c==z` 正是这种形状。）
            if (visited is ConditionalExpression conditional
                && UnwrapCondition(conditional.Test) is ConstantExpression { Value: bool conditionValue })
            {
                return conditionValue ? conditional.IfTrue : conditional.IfFalse;
            }

            if (visited is null
                || !FoldableNodeTypes.Contains(visited.NodeType)
                || visited.Type == typeof(void)
                || DependsOnParameter(visited))
            {
                return visited!;
            }

            try
            {
                var value = Expression.Lambda(visited).Compile().DynamicInvoke();
                return Expression.Constant(value, visited.Type);
            }
            catch (Exception)
            {
                // 无法求值时保持原样，交由 SqlSugar 处理（会得到更明确的错误）。
                return visited;
            }
        }

        private bool DependsOnParameter(Expression expression)
        {
            var finder = new ParameterFinder(parameters);
            finder.Visit(expression);
            return finder.Found;
        }

        private static Expression UnwrapCondition(Expression expression)
            => expression is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } unary
                ? UnwrapCondition(unary.Operand)
                : expression;
    }

    private sealed class ParameterFinder(IReadOnlyList<ParameterExpression> parameters) : ExpressionVisitor
    {
        public bool Found { get; private set; }

        protected override Expression VisitParameter(ParameterExpression node)
        {
            if (parameters.Contains(node))
            {
                Found = true;
            }

            return base.VisitParameter(node);
        }
    }
}
