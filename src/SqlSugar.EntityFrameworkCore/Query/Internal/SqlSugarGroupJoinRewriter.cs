using System.Linq.Expressions;
using System.Reflection;

using Microsoft.EntityFrameworkCore;

using SqlSugar;

namespace SqlSugar.EntityFrameworkCore.Query.Internal;

/// <summary>
/// 把 <c>Queryable.GroupJoin(outer, inner, outerKey, innerKey, (o, g) =&gt; ...)</c>
/// 在**结果选择器只通过聚合使用分组**（<c>g.Count()</c> / <c>g.Any()</c>，可带谓词）时，
/// 改写为对**外层源**的 <c>Select</c> + **相关标量子查询**
/// （<c>SqlFunc.Subqueryable&lt;TInner&gt;().Where(sub =&gt; sub.外键 == outer.主键 [&amp;&amp; pred]).Count() / .Any()</c>），
/// 从而下推为单条 SQL（否则整条链回退客户端求值）。
/// </summary>
/// <remarks>
/// 只处理“分组被聚合消费”的形状；把分组当集合使用（<c>g</c> 直接被引用 / <c>g.Select</c> 等）一律不改写，交由回退。
/// 内层实体带全局过滤器时也不改写（子查询不自动带过滤器，避免语义偏差）。
/// </remarks>
internal static class SqlSugarGroupJoinRewriter
{
    private static readonly MethodInfo SelectMethod = typeof(Queryable).GetMethods()
        .Single(method => method.Name == nameof(Queryable.Select)
                          && method.IsGenericMethodDefinition
                          && method.GetGenericArguments().Length == 2
                          && method.GetParameters().Length == 2
                          && method.GetParameters()[1].ParameterType.IsGenericType
                          && method.GetParameters()[1].ParameterType.GetGenericTypeDefinition() == typeof(Expression<>)
                          && method.GetParameters()[1].ParameterType.GetGenericArguments()[0].GetGenericArguments().Length == 2);

    /// <summary>尝试改写：成功时 <paramref name="rewritten"/> 为等价但无 <c>GroupJoin</c> 的表达式。</summary>
    public static bool TryRewrite(Expression expression, DbContext context, out Expression rewritten)
    {
        rewritten = expression;

        if (FindGroupJoin(expression) is not { } join
            || !TryBuildReplacement(join, context, out var replacement))
        {
            return false;
        }

        rewritten = new GroupJoinReplacementVisitor(join, replacement).Visit(expression)!;
        return true;
    }

    /// <summary>沿源方向找链尾的 <c>GroupJoin</c>（上方只允许透传标记/终止符）。</summary>
    private static MethodCallExpression? FindGroupJoin(Expression expression)
    {
        var current = Unwrap(expression);
        while (current is MethodCallExpression call)
        {
            if (call.Method.Name == "GroupJoin")
            {
                return call;
            }

            if (!SqlSugarQueryEngine.IgnoredMethods.Contains(call.Method.Name)
                && !SqlSugarQueryEngine.SupportedTerminals.Contains(call.Method.Name))
            {
                return null;
            }

            if (call.Arguments.Count == 0)
            {
                return null;
            }

            current = Unwrap(call.Arguments[0]);
        }

        return null;
    }

    /// <summary>把 GroupJoin 构造成 <c>outer.Select(o =&gt; ...)</c>；不支持的形状返回 false。</summary>
    private static bool TryBuildReplacement(MethodCallExpression join, DbContext context, out Expression replacement)
    {
        replacement = join;

        if (join.Arguments.Count != 5
            || UnwrapLambda(join.Arguments[2]) is not { Body: MemberExpression outerKey } outerKeySelector
            || UnwrapLambda(join.Arguments[3]) is not { Body: MemberExpression innerKey } innerKeySelector
            || UnwrapLambda(join.Arguments[4]) is not { Parameters.Count: 2 } resultSelector)
        {
            return false;
        }

        var outerType = outerKeySelector.Parameters[0].Type;
        var innerType = innerKeySelector.Parameters[0].Type;
        if (context.Model.FindEntityType(outerType) is null
            || context.Model.FindEntityType(innerType) is not { } innerEntity)
        {
            return false;
        }

        // 内侧源：允许 裸实体根 + 若干 Where（并入子查询）+ IgnoreQueryFilters 标记；其余（Select/OrderBy/…）不改写。
        if (!TryCollectInnerPredicates(join.Arguments[1], context, out var innerPredicates, out var ignoreAllFilters, out var ignoredFilterNames))
        {
            return false;
        }

        // 内层实体的**全局过滤器**并入子查询（子查询不自动携带；尊重 IgnoreQueryFilters 语义）。
        foreach (var filter in SqlSugarQueryEngine.GetQueryFilters(innerEntity))
        {
            if (filter.Expression is not { } filterExpression
                || ignoreAllFilters
                || (!filter.IsAnonymous && ignoredFilterNames.Contains(filter.Key!)))
            {
                continue;
            }

            var reboundFilter = SqlSugarQueryEngine.RebindContext(filterExpression, context);
            if (HasNavigationAccess(reboundFilter, context))
            {
                return false;
            }

            innerPredicates.Add(reboundFilter);
        }

        var group = resultSelector.Parameters[1];
        var outer = Expression.Parameter(outerType, "gj");

        // 先把结果选择器的外层参数重绑到新的 Select 参数，再替换分组聚合。
        var body = new ParameterRebinder([resultSelector.Parameters[0]], [outer]).Visit(resultSelector.Body)!;
        var groupRewriter = new GroupAggregateRewriter(
            group,
            innerType,
            outer,
            innerKey.Member.Name,
            outerKey.Member.Name,
            SqlSugarModelMapping.ResolveTableName(innerEntity),
            innerPredicates);
        body = groupRewriter.Visit(body)!;
        if (groupRewriter.Failed)
        {
            return false;
        }

        var lambda = Expression.Lambda(body, outer);
        replacement = Expression.Call(
            SelectMethod.MakeGenericMethod(outerType, resultSelector.ReturnType),
            join.Arguments[0],
            Expression.Quote(lambda));
        return true;
    }

    /// <summary>把 <c>g.Count()</c> / <c>g.Any()</c>（可带谓词）替换为相关标量子查询；其它分组用法置 <see cref="Failed" />。</summary>
    private sealed class GroupAggregateRewriter(
        ParameterExpression group,
        Type innerType,
        ParameterExpression outer,
        string innerKey,
        string outerKey,
        string? innerTableName,
        IReadOnlyList<LambdaExpression> innerPredicates) : ExpressionVisitor
    {
        public bool Failed { get; private set; }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            var source = node.Arguments.Count > 0 ? Unwrap(node.Arguments[0]) : null;
            if (ReferenceEquals(source, group))
            {
                if (node.Method.Name is not ("Count" or "Any"))
                {
                    Failed = true;
                    return node;
                }

                var sub = Expression.Parameter(innerType, "sub");
                Expression condition = Expression.Equal(
                    Expression.Property(sub, innerKey),
                    Expression.Property(outer, outerKey));

                // 内侧源自带的 Where 并入子查询（否则计数/存在性会漏掉这些过滤）。
                foreach (var innerPredicate in innerPredicates)
                {
                    condition = Expression.AndAlso(
                        condition,
                        new ParameterRebinder([innerPredicate.Parameters[0]], [sub]).Visit(innerPredicate.Body)!);
                }

                if (node.Arguments.Count == 2)
                {
                    if (UnwrapLambda(node.Arguments[1]) is not { } predicate)
                    {
                        Failed = true;
                        return node;
                    }

                    condition = Expression.AndAlso(
                        condition,
                        new ParameterRebinder([predicate.Parameters[0]], [sub]).Visit(predicate.Body)!);
                }

                var subquery = SqlSugarSubqueryRewriter.CreateSubquery(
                    innerType,
                    Expression.Lambda(condition, sub),
                    innerTableName);
                var terminal = node.Method.Name == "Count"
                    ? SqlSugarSubqueryRewriter.CountMethodOf(innerType)
                    : SqlSugarSubqueryRewriter.AnyMethodOf(innerType);
                return Expression.Call(subquery, terminal);
            }

            return base.VisitMethodCall(node);
        }

        protected override Expression VisitParameter(ParameterExpression node)
        {
            if (node == group)
            {
                // 分组被直接引用（不是聚合）→ 无法下推。
                Failed = true;
            }

            return base.VisitParameter(node);
        }
    }

    /// <summary>把原表达式里的 GroupJoin 节点替换为改写结果。</summary>
    private sealed class GroupJoinReplacementVisitor(MethodCallExpression target, Expression replacement) : ExpressionVisitor
    {
        public override Expression? Visit(Expression? node)
            => ReferenceEquals(node, target) ? replacement : base.Visit(node);
    }

    private static LambdaExpression? UnwrapLambda(Expression expression)
        => Unwrap(expression) as LambdaExpression;

    /// <summary>
    /// 收集内侧源链上的 Where 谓词（并入子查询），并记录 <c>IgnoreQueryFilters</c> 标记；
    /// 链上只允许透传标记，其余步骤一律拒绝。
    /// </summary>
    private static bool TryCollectInnerPredicates(
        Expression source,
        DbContext context,
        out List<LambdaExpression> predicates,
        out bool ignoreAllFilters,
        out HashSet<string> ignoredFilterNames)
    {
        predicates = [];
        ignoreAllFilters = false;
        ignoredFilterNames = new HashSet<string>(StringComparer.Ordinal);
        var current = Unwrap(source);
        while (current is MethodCallExpression call)
        {
            if (call.Method.Name == "Where" && call.Arguments.Count == 2 && UnwrapLambda(call.Arguments[1]) is { } predicate)
            {
                // 谓词里出现导航访问时子查询无法翻译 → 不改写。
                if (HasNavigationAccess(predicate, context))
                {
                    return false;
                }

                predicates.Add(predicate);
            }
            else if (call.Method.Name == "IgnoreQueryFilters")
            {
                if (call.Arguments.Count == 1)
                {
                    ignoreAllFilters = true;
                }
                else
                {
                    ignoredFilterNames.UnionWith(SqlSugarQueryEngine.ReadFilterKeys(call.Arguments[1]));
                }
            }
            else if (!SqlSugarQueryEngine.IgnoredMethods.Contains(call.Method.Name) || call.Arguments.Count == 0)
            {
                return false;
            }

            current = Unwrap(call.Arguments[0]);
        }

        if (current is not Microsoft.EntityFrameworkCore.Query.EntityQueryRootExpression)
        {
            return false;
        }

        predicates.Reverse();
        return true;
    }

    /// <summary>谓词里是否引用了导航属性（成员声明类型是模型实体）。</summary>
    private static bool HasNavigationAccess(LambdaExpression predicate, DbContext context)
    {
        var finder = new NavigationAccessFinder(context);
        finder.Visit(predicate.Body);
        return finder.Found;
    }

    private sealed class NavigationAccessFinder(DbContext context) : ExpressionVisitor
    {
        public bool Found { get; private set; }

        protected override Expression VisitMember(MemberExpression node)
        {
            if (!Found
                && node.Member.DeclaringType is { } declaring
                && context.Model.FindEntityType(declaring)?.FindNavigation(node.Member.Name) is not null)
            {
                Found = true;
            }

            return base.VisitMember(node);
        }
    }

    private static Expression Unwrap(Expression expression)
        => expression switch
        {
            UnaryExpression { NodeType: ExpressionType.Quote } quote => Unwrap(quote.Operand),
            UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert => Unwrap(convert.Operand),
            _ => expression,
        };
}
