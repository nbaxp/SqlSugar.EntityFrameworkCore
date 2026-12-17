using System.Linq.Expressions;

using Microsoft.EntityFrameworkCore;

namespace SqlSugar.EntityFrameworkCore.Query.Internal;

/// <summary>
/// 把 <c>SelectMany(collectionSelector)</c> 链解析为 JOIN 计划。
/// 接受可安全下推的形状：集合导航本身、<c>Nav.Where(predicate)</c>、**多跳链**
/// （中间过**引用导航**（必需或可选），如 <c>ur.Role.RolePermissions</c>——对应 backend 权限链），
/// 以及**集合选择器内再投影**（<c>Nav.Where(pred).Select(proj)</c>）。
/// 其它形状（自引用/重复表、可选外键的中间引用导航、影子外键）返回 false，交由客户端求值兜底。
/// </summary>
internal static class SqlSugarJoinPlanBuilder
{
    /// <summary>解析 SelectMany 链（从最外层节点向内），成功时填充 <paramref name="joinPlan"/>。</summary>
    public static bool TryBuild(
        MethodCallExpression splitNode,
        DbContext context,
        Type rootType,
        SqlSugarJoinPlan joinPlan,
        List<SqlSugarQueryStep> joinedSteps)
    {
        var chain = new List<MethodCallExpression>();
        Expression current = splitNode;
        while (current is MethodCallExpression call && call.Method.Name == "SelectMany")
        {
            chain.Add(call);
            current = call.Arguments[0];
        }

        chain.Reverse();

        var elementType = rootType;
        foreach (var call in chain)
        {
            if (GetCollectionSelector(call) is not { } selector)
            {
                return false;
            }

            var capturedAliasIndex = joinPlan.Joins.Count;
            if (!TryResolveNavigationChain(context, rootType, elementType, selector, joinPlan, out var nextElementType, out var innerPredicate, out var projection))
            {
                return false;
            }

            elementType = nextElementType;

            if (innerPredicate is not null)
            {
                // 集合选择器内的过滤：绑定到本级别的别名
                joinedSteps.Add(new SqlSugarQueryStep("Where", innerPredicate, null)
                {
                    AliasIndex = joinPlan.Joins.Count
                });
            }

            if (projection is not null)
            {
                // 集合选择器内的投影（可同时引用内层元素与外层参数）：绑定到本级别别名 + 捕获的外层参数。
                var captured = new Dictionary<ParameterExpression, int>();
                var parameters = new ParameterCollector();
                parameters.Visit(projection.Body);
                foreach (var parameter in parameters.Found)
                {
                    if (parameter != projection.Parameters[0])
                    {
                        captured[parameter] = capturedAliasIndex;
                    }
                }

                joinedSteps.Add(new SqlSugarQueryStep("Select", projection, null)
                {
                    AliasIndex = joinPlan.Joins.Count,
                    CapturedAliases = captured.Count > 0 ? captured : null
                });
            }
        }

        return true;
    }

    /// <summary>
    /// 解析集合选择器里的导航链：可含中间**引用导航**（如 <c>x.Role.RolePermissions</c>），
    /// 末尾必须是**集合导航**；链上每个导航都对应一个 JOIN（中间引用导航要求外键必需，才能用 INNER JOIN）。
    /// 支持在末尾再套 <c>.Where(pred)</c> 与 <c>.Select(proj)</c>。
    /// </summary>
    private static bool TryResolveNavigationChain(
        DbContext context,
        Type rootType,
        Type elementType,
        LambdaExpression selector,
        SqlSugarJoinPlan joinPlan,
        out Type resultType,
        out LambdaExpression? innerPredicate,
        out LambdaExpression? projection)
    {
        resultType = null!;
        innerPredicate = null;
        projection = null;

        var body = selector.Body;

        // 先剥最外层 Select，再剥 Where（LINQ 顺序是 Nav.Where(...).Select(...)）。
        if (body is MethodCallExpression selectCall && selectCall.Method.Name == "Select")
        {
            projection = Unwrap(selectCall.Arguments[1]) as LambdaExpression;
            if (projection is null || selectCall.Arguments.Count < 2)
            {
                return false;
            }

            body = selectCall.Arguments[0];
        }

        if (body is MethodCallExpression whereCall && whereCall.Method.Name == "Where")
        {
            innerPredicate = Unwrap(whereCall.Arguments[1]) as LambdaExpression;
            if (innerPredicate is null || whereCall.Arguments.Count < 2)
            {
                return false;
            }

            body = whereCall.Arguments[0];
        }

        body = Unwrap(body);
        if (body is not MemberExpression)
        {
            return false;
        }

        var names = new List<string>();
        Expression? cursor = body;
        while (cursor is MemberExpression member)
        {
            names.Insert(0, member.Member.Name);
            cursor = member.Expression;
        }

        if (cursor is not ParameterExpression || names.Count == 0)
        {
            return false;
        }

        var entityType = context.Model.FindEntityType(elementType);
        if (entityType is null)
        {
            return false;
        }

        for (var index = 0; index < names.Count; index++)
        {
            var navigation = entityType.FindNavigation(names[index]);
            if (navigation is null)
            {
                return false;
            }

            var isLast = index == names.Count - 1;
            if (isLast)
            {
                if (!navigation.IsCollection)
                {
                    return false;
                }
            }
            else if (navigation.IsCollection)
            {
                // 中间只能是**引用导航**（集合导航不能做中转）。
                // 注：中间引用导航**可选**（可空外键）时用 INNER JOIN 也正确——
                // SelectMany 对“中间为空”本就不产出行（EF 实测同）。
                return false;
            }

            var joinType = navigation.TargetEntityType.ClrType;
            // 自引用 / 同一张表多次 JOIN：由 SqlSugar 生成不同表别名（自连接已验证可行）。
            // 同一类型最多出现 2 次（常见自引用链如 Parent.Children）；再重复则放弃（防无尽回环/别名爆炸）。
            if (joinPlan.Joins.Count(join => join.JoinType == joinType) >= 2)
            {
                return false;
            }

            var foreignKey = navigation.ForeignKey;
            if (foreignKey.Properties.Count != 1 || foreignKey.PrincipalKey.Properties.Count != 1)
            {
                return false;
            }

            var foreignKeyProperty = foreignKey.Properties[0].PropertyInfo;
            var principalKeyProperty = foreignKey.PrincipalKey.Properties[0].PropertyInfo;
            if (foreignKeyProperty is null || principalKeyProperty is null)
            {
                return false;
            }

            // 引用导航（IsOnDependent）：外键在当前表；集合导航：外键在目标表。
            var (parentKeyProperty, childKeyProperty) = navigation.IsOnDependent
                ? (foreignKeyProperty.Name, principalKeyProperty.Name)
                : (principalKeyProperty.Name, foreignKeyProperty.Name);

            joinPlan.Joins.Add(new SqlSugarJoinDefinition(joinType, parentKeyProperty, childKeyProperty));
            entityType = navigation.TargetEntityType;
        }

        resultType = projection is not null ? projection.ReturnType : entityType.ClrType;
        return true;
    }

    /// <summary>收集表达式里出现的参数。</summary>
    private sealed class ParameterCollector : ExpressionVisitor
    {
        public List<ParameterExpression> Found { get; } = [];

        protected override Expression VisitParameter(ParameterExpression node)
        {
            if (!Found.Contains(node))
            {
                Found.Add(node);
            }

            return base.VisitParameter(node);
        }
    }

    /// <summary>取集合选择器：<c>x =&gt; x.Nav</c> 或 <c>x =&gt; x.Nav.Where(...)</c>。</summary>
    private static LambdaExpression? GetCollectionSelector(MethodCallExpression call)
    {
        var argument = call.Arguments.Count > 1 ? call.Arguments[1] : null;
        if (argument is UnaryExpression { NodeType: ExpressionType.Quote } quote)
        {
            argument = quote.Operand;
        }

        return argument as LambdaExpression;
    }

    private static Expression Unwrap(Expression expression)
        => expression is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } unary
            ? Unwrap(unary.Operand)
            : expression;
}
