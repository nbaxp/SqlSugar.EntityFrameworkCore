using System.Collections;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;

using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.Internal;

using SqlSugar;

namespace SqlSugar.EntityFrameworkCore.Query.Internal;

/// <summary>
/// EF Core 查询表达式 → SqlSugar 查询的执行引擎。
/// 负责解析表达式树、构建 <see cref="ISugarQueryable{T}"/> 并执行终止运算符。
/// </summary>
public static class SqlSugarQueryEngine
{
    /// <summary>被忽略的 EF Core 标记方法（跟踪/过滤器/Include 等，第一阶段直接透传）。</summary>
    internal static readonly HashSet<string> IgnoredMethods =
    [
        "AsNoTracking", "AsTracking", "AsNoTrackingWithIdentityResolution",
        "IgnoreQueryFilters", "IgnoreAutoIncludes", "TagWith", "TagWithCallSite",
        "Include", "NotQuiteInclude", "ThenInclude", "AsQueryable",
        // AsSplitQuery 只影响 SQL 的拆分方式，**结果集不变**，故当作忽略标记（对齐 EF 行为）；
        // 采用单查询执行，不做拆分。
        "AsSplitQuery",
    ];

    /// <summary>已实现的查询运算符。</summary>
    private static readonly HashSet<string> SupportedOperators =
    [
        "Where", "OrderBy", "OrderByDescending", "ThenBy", "ThenByDescending",
        "Select", "Skip", "Take", "Distinct"
    ];

    /// <summary>已实现的终止运算符。</summary>
    internal static readonly HashSet<string> SupportedTerminals =
    [
        "First", "FirstOrDefault", "Single", "SingleOrDefault", "Count", "LongCount", "Any",
        "All", "ElementAt", "ElementAtOrDefault", "Sum", "Min", "Max", "Average", "Contains",
        "Last", "LastOrDefault"
    ];

    /// <summary>带谓词参数的终止运算符（聚合的 lambda 是选择器，不在此列）。</summary>
    private static readonly HashSet<string> PredicateTerminals =
    [
        "First", "FirstOrDefault", "Single", "SingleOrDefault", "Count", "LongCount", "Any",
        "Last", "LastOrDefault"
    ];

    /// <summary>同步执行查询。</summary>
    public static object? Execute(SqlSugarClient client, Expression query, DbContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(query);
        var plan = BuildPlan(query, context);
        if (plan.BulkOperation is not null)
        {
            return ExecuteBulk(client, plan);
        }

        if (context is not null && plan.ClientSideTail is not null)
        {
            return ExecuteClientSide(client, plan, context);
        }

        var state = BuildQueryable(client, plan);
        var rows = InvokeTerminal(state, plan.Terminal);
        ApplyReadConversion(context, rows);
        var result = TrackResult(rows, state.ElementType, context, plan);
        LoadIncludes(client, context, plan, state.ElementType, result);
        return result;
    }

    /// <summary>EF 值转换的读侧：把 SqlSugar 读出的 provider 值转回模型值。</summary>
    private static void ApplyReadConversion(DbContext? context, object? result)
    {
        if (context is null || result is null)
        {
            return;
        }

        if (result is IList list)
        {
            SqlSugarValueConversion.ApplyReadConversion(context, list);
            return;
        }

        SqlSugarValueConversion.ApplyReadConversion(context, new[] { result });
    }

    /// <summary>客户端求值：先取回可翻译部分的行，自动加载导航，再由 LINQ-to-Objects 求值剩余部分。</summary>
    private static object? ExecuteClientSide(SqlSugarClient client, SqlSugarQueryPlan plan, DbContext context)
    {
        // 客户端求值：整条链（含**所有**终止运算符与谓词）都由内存求值，源只取回行。
        //   —— 带谓词的终止符（AnyAsync(pred)）与无谓词的终止符（Count()/First()/Sum()…）同理：
        //      都不能再拼到 SQL（谓词里可能含导航/子查询），否则 SqlSugar 无法解析。
        IList list;
        Type elementType;
        if (plan.FromSql is { } fromSql)
        {
            // 源来自原始 SQL（FromSqlRaw/FromSqlInterpolated）：直接物化，后续步骤客户端求值。
            elementType = plan.ElementType;
            list = MaterializeFromSql(client, elementType, fromSql);
        }
        else
        {
            var state = BuildQueryable(client, plan);
            elementType = state.ElementType;
            if (InvokeTerminal(state, null) is not IList rows)
            {
                throw new NotSupportedException($"SqlSugar Provider 无法对 {elementType.Name} 做客户端求值（结果不是集合）。");
            }

            list = rows;
        }

        ApplyReadConversion(context, list);
        TrackResult(list, elementType, context, plan);

        if (plan.ImplicitIncludePaths.Count > 0 && context.Model.FindEntityType(elementType) is { } entityType)
        {
            SqlSugarIncludeLoader.Load(client, context, entityType, plan.ImplicitIncludePaths, list, plan);
        }

        var sources = new List<(Expression Source, Type ElementType, System.Collections.IEnumerable Rows)>
        {
            (plan.ClientSideSource!, elementType, list)
        };

        // 其它源（如 left join 内侧）：各自物化后一起替换（先取回再内存连接）；
        // 物化时用解包后的节点（原节点可能被 Quote/Convert 包着），标记（IgnoreQueryFilters）保留在其自身链上。
        foreach (var extra in plan.ExtraSources)
        {
            var extraRows = Execute(client, UnwrapSource(extra), context);
            if (extraRows is System.Collections.IEnumerable enumerable)
            {
                sources.Add((extra, UnwrapSource(extra).Type.GetGenericArguments()[0], enumerable));
            }
        }

        var result = SqlSugarClientSideEvaluator.Evaluate(plan.ClientSideTail!, sources);
        return result;
    }

    /// <summary>异步执行查询，返回已装箱的结果。</summary>
    public static async Task<object?> ExecuteAsync(SqlSugarClient client, Expression query, CancellationToken cancellationToken, DbContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(query);
        var plan = BuildPlan(query, context);
        if (plan.BulkOperation is not null)
        {
            await Task.CompletedTask.ConfigureAwait(false);
            return ExecuteBulk(client, plan);
        }

        if (context is not null && plan.ClientSideTail is not null)
        {
            var clientSide = ExecuteClientSide(client, plan, context);
            await Task.CompletedTask.ConfigureAwait(false);
            return clientSide;
        }

        var state = BuildQueryable(client, plan);
        var result = await InvokeTerminalAsync(state, plan.Terminal, cancellationToken).ConfigureAwait(false);
        ApplyReadConversion(context, result);
        result = TrackResult(result, state.ElementType, context, plan);
        LoadIncludes(client, context, plan, state.ElementType, result);
        return result;
    }

    /// <summary>
    /// 把查询结果暴露为异步流。
    /// 说明：当前实现先完成物化再逐条产出，等价于 <c>ToListAsync</c> 的语义。
    /// **不用 SqlSugar <c>GetAsyncEnumerable</c> 做真流式的原因（均实测，见 README 已知限制 #4）**：
    /// ① 它（auto-close 开时）结束时调 <c>Ado.Close()</c> → 丢弃事务引用 + 关连接 → 破坏进行中的事务（写入丢）；
    /// ② 枚举过程中再发起查询时，它仍占着连接/reader → 关闭连接时 <c>SqliteConnection.Close()</c> 抛 NullReferenceException。
    /// </summary>
    public static IAsyncEnumerable<TResult> AsAsyncEnumerable<TResult>(SqlSugarClient client, Expression query, DbContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(query);
        var plan = BuildPlan(query, context);
        if (plan.Terminal is not null)
        {
            throw new NotSupportedException($"异步流查询不支持终止运算符 '{plan.Terminal.Method}'。");
        }

        if (context is not null && plan.ClientSideTail is not null)
        {
            return ToAsyncEnumerable<TResult>((IEnumerable<TResult>)ExecuteClientSide(client, plan, context)!);
        }

        var state = BuildQueryable(client, plan);
        EnsureProjection(state);
        return Materialize<TResult>(client, state.Queryable, state.ElementType, context, plan);
    }

    private static async IAsyncEnumerable<T> ToAsyncEnumerable<T>(IEnumerable<T> source)
    {
        foreach (var item in source)
        {
            yield return item;
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    private static async IAsyncEnumerable<TResult> Materialize<TResult>(SqlSugarClient client, object queryable, Type elementType, DbContext? context, SqlSugarQueryPlan plan)
    {
        var queryableType = typeof(ISugarQueryable<>).MakeGenericType(elementType);
        var method = FindMethod(queryableType, "ToListAsync", typeof(CancellationToken));
        var task = (Task)method.Invoke(queryable, [CancellationToken.None])!;
        await task.ConfigureAwait(false);

        if (task.GetType().GetProperty("Result")!.GetValue(task) is not IEnumerable list)
        {
            yield break;
        }

        ApplyReadConversion(context, list);
        LoadIncludes(client, context, plan, elementType, list);
        var track = EnsureTrackable(elementType, context, plan);
        foreach (var item in list)
        {
            if (item is null)
            {
                yield return default!;
                continue;
            }

            // 调用方元素类型可能与 SQL 元素类型不同（如链上有冗余 Cast<T>），此处做上转型
            yield return (TResult)(track is null ? item : track(item));
        }
    }

    #region 变更跟踪

    /// <summary>按需加载 Include 导航。</summary>
    private static void LoadIncludes(SqlSugarClient client, DbContext? context, SqlSugarQueryPlan plan, Type elementType, object? result)
    {
        if (context is null || plan.IncludePaths.Count == 0 || result is null)
        {
            return;
        }

        if (result is IList list)
        {
            if (list.Count == 0 || context.Model.FindEntityType(elementType) is not { } entityType)
            {
                return;
            }

            SqlSugarIncludeLoader.Load(client, context, entityType, plan.IncludePaths, list, plan);
            return;
        }

        // 单实体终止符（First / Single）：仅当结果本身就是实体时加载
        if (context.Model.FindEntityType(result.GetType()) is not { } singleType)
        {
            return;
        }

        SqlSugarIncludeLoader.Load(client, context, singleType, plan.IncludePaths, new List<object> { result }, plan);
    }

    private static object? TrackResult(object? result, Type elementType, DbContext? context, SqlSugarQueryPlan plan)
    {
        if (result is null)
        {
            return null;
        }

        if (result is IList list)
        {
            var track = EnsureTrackable(elementType, context, plan);
            if (track is null)
            {
                return result;
            }

            for (var i = 0; i < list.Count; i++)
            {
                if (list[i] is { } item)
                {
                    list[i] = track(item);
                }
            }

            return result;
        }

        var singleTrack = EnsureTrackable(result.GetType(), context, plan);
        return singleTrack is null ? result : singleTrack(result);
    }

    /// <summary>查询结果（含 Include 子实体）是否应注册到 ChangeTracker：两者共用同一判定，避免漂移。</summary>
    internal static bool ShouldTrack(DbContext? context, SqlSugarQueryPlan plan)
    {
        if (context is null || plan.NoTracking)
        {
            return false;
        }

        var behavior = context.GetService<IDbContextOptions>()
            .FindExtension<CoreOptionsExtension>()?
            .QueryTrackingBehavior;
        return behavior is not (QueryTrackingBehavior.NoTracking or QueryTrackingBehavior.NoTrackingWithIdentityResolution);
    }

    private static Func<object, object>? EnsureTrackable(Type elementType, DbContext? context, SqlSugarQueryPlan plan)
    {
        if (!ShouldTrack(context, plan))
        {
            return null;
        }

        var entityType = context!.Model.FindEntityType(elementType);
        return entityType is null ? null : entity => SqlSugarEntityTracker.Track(context, entityType, entity);
    }

    #endregion

    #region 表达式解析

    private static SqlSugarQueryPlan BuildPlan(Expression expression, DbContext? context)
    {
        var plan = new SqlSugarQueryPlan { Context = context };

        // 集合运算（Union/Concat）：各操作数分别构建后合并为一条 SQL（UNION / UNION ALL）。
        if (TryUseSetOperationPushdown(expression, plan))
        {
            return plan;
        }

        // FromSql（原始 SQL 查询根）：从原始 SQL 物化源，后续步骤客户端求值。
        if (context is not null && TryBuildFromSqlPlan(expression, context, plan))
        {
            return plan;
        }

        // GroupJoin（分组只被聚合消费）：先改写为对**外层源**的 Select + 相关标量子查询，使后续管线能下推为单条 SQL。
        if (context is not null && SqlSugarGroupJoinRewriter.TryRewrite(expression, context, out var rewrittenWithoutGroupJoin))
        {
            expression = rewrittenWithoutGroupJoin;
        }

        // 投影后再过滤/排序：把过滤/排序**交换到投影之前**（语义等价，仅限可翻译子集），使后续管线能下推为单条 SQL。
        if (SqlSugarProjectionCommuter.TryCommute(expression, out var commuted))
        {
            expression = commuted;
        }

        var splitNode = context is null ? null : SqlSugarClientSideEvaluator.FindSplitNode(expression);

        // 投影之后再过滤/排序：SqlSugar 会生成坏 SQL（列引用丢失），但 EF 支持该形状 → 整链客户端求值（不能直接报错）。
        var projectionThenOp = context is not null && HasProjectionThenFilterOrSort(expression);

        // SelectMany：先尝试下推为 SQL JOIN；不成功则回退客户端求值
        var pushedDown = !projectionThenOp
                         && splitNode is { } selectMany
                         && context is not null
                         && selectMany.Method.Name == "SelectMany"
                         && TryUseJoinPushdown(expression, selectMany, context, plan);

        // GroupBy：聚合投影下推为 SQL GROUP BY（该路径自身会处理“投影 + 排序”，故不因 projectionThenOp 跳过）
        if (!pushedDown && splitNode is { } groupByNode && context is not null && groupByNode.Method.Name == "GroupBy")
        {
            pushedDown = TryUseGroupByPushdown(expression, groupByNode, context, plan);
        }

        // 左连接（join … into … DefaultIfEmpty()）：下推为 LEFT JOIN（元素仍是外层别名）。
        // 投影后再过滤/排序属另一种兜底场景，故受 projectionThenOp 约束。
        if (!pushedDown && !projectionThenOp && context is not null)
        {
            pushedDown = TryUseLeftJoinPushdown(expression, context, plan);
        }

        // 内连接（Queryable.Join）：下推为 INNER JOIN（结果选择器即投影）。
        if (!pushedDown && !projectionThenOp && context is not null)
        {
            pushedDown = TryUseInnerJoinPushdown(expression, context, plan);
        }

        var translateSource = expression;
        if (!pushedDown)
        {
            if (context is not null && ContainsJoinOperator(expression))
            {
                // Join / GroupJoin（含 left join ... into ... DefaultIfEmpty()）：SqlSugar 不支持这两种形态，
                // 整条链回退客户端求值：主源与其它源分别物化后替换。
                // 主源取 **join 的外侧源子树**（而非裸根），否则外侧自己的 IgnoreQueryFilters 标记会丢。
                plan.ClientSideSource = FindJoinOuterSource(expression) ?? FindEntityRoot(expression);
                if (plan.ClientSideSource is not null)
                {
                    plan.ClientSideTail = expression;
                    CollectExtraSources(expression, context, plan);
                    plan.ImplicitIncludePaths.AddRange(SqlSugarClientSideEvaluator.CollectImplicitIncludes(expression, context));
                    translateSource = plan.ClientSideSource;
                }
            }
            else if (context is not null && FindDefaultIfEmpty(expression) is { } defaultIfEmpty)
            {
                // 独立 DefaultIfEmpty（非 join … into … DefaultIfEmpty() 形态）：
                // SqlSugar 无法表达“空则补一行默认值”；EF 关系型翻译器支持该形状 → 整链客户端求值。
                plan.ClientSideSource = defaultIfEmpty.Arguments[0];
                plan.ClientSideTail = expression;
                plan.ImplicitIncludePaths.AddRange(SqlSugarClientSideEvaluator.CollectImplicitIncludes(expression, context));
                translateSource = plan.ClientSideSource;
            }
            else if (projectionThenOp)
            {
                // 投影之后再过滤/排序：SqlSugar 会生成坏 SQL；EF 支持 → 整链客户端求值。
                plan.ClientSideSource = FindEntityRoot(expression);
                plan.ClientSideTail = expression;
                plan.ImplicitIncludePaths.AddRange(SqlSugarClientSideEvaluator.CollectImplicitIncludes(expression, context!));
                translateSource = plan.ClientSideSource ?? expression;
            }
            else if (splitNode is not null && context is not null)
            {
                plan.ClientSideSource = GetSelectManySource(splitNode);
                plan.ClientSideTail = expression;
                plan.ImplicitIncludePaths.AddRange(SqlSugarClientSideEvaluator.CollectImplicitIncludes(expression, context));
                translateSource = plan.ClientSideSource;
            }
            else if (context is not null && TryFindNonConstructibleProjection(expression, out var projectionSource))
            {
                // 投影目标没有无参构造函数（如 record / DTO 的带参构造）：
                // SqlSugar 物化器只会 newobj 无参构造，必须回退客户端求值。
                plan.ClientSideSource = projectionSource;
                plan.ClientSideTail = expression;
                plan.ImplicitIncludePaths.AddRange(SqlSugarClientSideEvaluator.CollectImplicitIncludes(expression, context));
                translateSource = plan.ClientSideSource;
            }

            var steps = new List<SqlSugarQueryStep>();
            Walk(translateSource, plan, steps);
            steps.Reverse();
            plan.Steps.AddRange(steps);
        }

        new IncludePathCollector(plan.IncludePaths, plan.IncludeFilters).Visit(translateSource);

        // 集合导航上的 Any（如 x.Items.Any(i => i.Name == keyword)）重写为带外键关联的实体子查询（EXISTS），
        // 使部分“导航访问”不再需要回退客户端求值。
        if (context is not null && plan.ClientSideTail is null)
        {
            RewriteCollectionNavigations(plan, context);
        }

        // 查询步骤里直接引用了导航属性（如 SqlSugar 报错的 t1.Role.Number）：SqlSugar 不能把导航翻成列。
        // 先尝试把**引用导航**下推为额外 JOIN（纯形状）；不满足则整条链回退客户端求值（结果正确，代价是取回裸实体后内存计算）。
        if (context is not null
            && (plan.ClientSideTail is null)
            && ContainsNavigationAccess(plan, context)
            && FindEntityRoot(expression) is { } entityRoot
            && !TryPushDownReferenceNavigations(context, plan))
        {
            plan.Join = null;
            plan.GroupBy = null;
            plan.JoinedSteps.Clear();
            plan.GroupedSteps.Clear();
            plan.Steps.Clear();
            plan.ClientSideSource = entityRoot;
            plan.ClientSideTail = expression;
            plan.ImplicitIncludePaths.Clear();
            plan.ImplicitIncludePaths.AddRange(SqlSugarClientSideEvaluator.CollectImplicitIncludes(expression, context));
        }

        // 全局查询过滤器等价于隐式 Where，位于用户条件之前（可被 IgnoreQueryFilters 关闭）
        {
            var filters = plan.Filters
                .Where(plan.ShouldApplyQueryFilter)
                .Select(filter => new SqlSugarQueryStep(
                    "Where",
                    context is null ? filter.Expression! : RebindContext(filter.Expression!, context),
                    null))
                .ToList();
            plan.Steps.InsertRange(0, filters);
        }

        return plan;
    }

    /// <summary>
    /// 尝试把 <c>SelectMany</c> 链下推为 JOIN：根步骤留在 <see cref="SqlSugarQueryPlan.Steps" />，
    /// 展开后的步骤进入 <see cref="SqlSugarQueryPlan.JoinedSteps" />（绑定到最后一个别名）。
    /// 不支持的形状返回 false，调用方回退到客户端求值。
    /// </summary>
    private static bool TryUseJoinPushdown(Expression expression, MethodCallExpression splitNode, DbContext context, SqlSugarQueryPlan plan)
    {
        var root = FindEntityRoot(splitNode.Arguments[0]);
        if (root is null)
        {
            return false;
        }

        var joinPlan = new SqlSugarJoinPlan();
        var joinedSteps = new List<SqlSugarQueryStep>();
        if (!SqlSugarJoinPlanBuilder.TryBuild(splitNode, context, root.ElementType, joinPlan, joinedSteps))
        {
            return false;
        }

        // 普通 SelectMany 展开：元素就是最后一个 JOIN 后的表；在追加任何“导航 JOIN”之前先定下元素别名。
        joinPlan.ElementAliasIndex = joinPlan.Joins.Count;

        var innermostSource = GetSelectManySource(splitNode);

        var rootSteps = new List<SqlSugarQueryStep>();
        Walk(innermostSource, plan, rootSteps);
        rootSteps.Reverse();

        var aboveSteps = new List<SqlSugarQueryStep>();
        Walk(expression, plan, aboveSteps, splitNode);
        aboveSteps.Reverse();

        plan.Join = joinPlan;
        plan.Steps.AddRange(rootSteps);
        joinedSteps.AddRange(aboveSteps.Select(step => step with { AliasIndex = joinPlan.ElementAliasIndex }));
        plan.JoinedSteps.AddRange(joinedSteps);
        return true;
    }

    /// <summary>
    /// 尝试把 <c>GroupBy(key).Select(g =&gt; 聚合投影)</c> 下推为 SQL GROUP BY。
    /// 只接受单个 Select 投影（其余如返回分组本身、后续再过滤）→ 返回 false 回退内存分组。
    /// </summary>
    private static bool TryUseGroupByPushdown(Expression expression, MethodCallExpression splitNode, DbContext context, SqlSugarQueryPlan plan)
    {
        if (FindEntityRoot(splitNode.Arguments[0]) is null || splitNode.Arguments.Count < 2)
        {
            return false;
        }

        var keySelector = GetLambda(splitNode, 1);

        var aboveSteps = new List<SqlSugarQueryStep>();
        Walk(expression, plan, aboveSteps, splitNode);
        aboveSteps.Reverse();

        if (!SqlSugarGroupByPlanBuilder.TryBuild(context, keySelector, aboveSteps, out var groupByPlan))
        {
            return false;
        }

        var rootSteps = new List<SqlSugarQueryStep>();
        Walk(splitNode.Arguments[0], plan, rootSteps);
        rootSteps.Reverse();

        plan.GroupBy = groupByPlan;
        plan.Steps.AddRange(rootSteps);
        plan.GroupedSteps.AddRange(groupByPlan.TailSteps);
        return true;
    }

    private static EntityQueryRootExpression? FindEntityRoot(Expression expression)
        => expression switch
        {
            EntityQueryRootExpression root => root,
            MethodCallExpression call when call.Arguments.Count > 0 => FindEntityRoot(call.Arguments[0]),
            _ => null
        };

    /// <summary>取 SelectMany 链最内层的源表达式（即真正可翻译的那部分）。</summary>
    private static Expression GetSelectManySource(MethodCallExpression splitNode)
    {
        var source = splitNode.Arguments[0];
        while (source is MethodCallExpression { Method.Name: "SelectMany" } inner)
        {
            source = inner.Arguments[0];
        }

        return source;
    }

    /// <summary>实体类型上声明的全局查询过滤器（含命名过滤器，按声明顺序）。</summary>
    internal static IEnumerable<IQueryFilter> GetQueryFilters(IEntityType entityType)
        => entityType.GetDeclaredQueryFilters().Where(filter => filter.Expression is not null);

    /// <summary>
    /// 读取 <c>IgnoreQueryFilters(names)</c> 的过滤器名。
    /// EF 的具名重载把集合作为常量传入，但用户手写表达式树时也可能是数组初始化。
    /// </summary>
    internal static IEnumerable<string> ReadFilterKeys(Expression expression)
    {
        if (expression is NewArrayExpression { NodeType: ExpressionType.NewArrayInit } array)
        {
            foreach (var element in array.Expressions)
            {
                if (element is ConstantExpression { Value: string key })
                {
                    yield return key;
                }
            }

            yield break;
        }

        object? value;
        try
        {
            value = expression is ConstantExpression constant
                ? constant.Value
                : Expression.Lambda(expression).Compile().DynamicInvoke();
        }
        catch (Exception)
        {
            // 无法求值时按“未指定”处理（保持过滤器生效，不放宽) 语义更安全。
            yield break;
        }

        if (value is IEnumerable<string> keys)
        {
            foreach (var key in keys)
            {
                yield return key;
            }
        }
    }

    /// <summary>
    /// 过滤器（如租户）常闭包捕获 DbContext 实例；EF 模型是按类型缓存的，
    /// 因此闭包会指向**首次**建模型的那个实例。这里把捕获的 DbContext 重绑到当前实例，
    /// 使官方文档推荐的“过滤器引用上下文属性”能随当前上下文生效。
    /// </summary>
    internal static LambdaExpression RebindContext(LambdaExpression filter, DbContext context)
        => (LambdaExpression)new ContextRebindingVisitor(context).Visit(filter)!;

    /// <summary>收集 Include / ThenInclude 的导航路径与过滤谓词（支持表达式与字符串两种重载）。</summary>
    private sealed class IncludePathCollector(List<string> paths, Dictionary<string, LambdaExpression> filters) : ExpressionVisitor
    {
        private readonly Dictionary<Expression, string> _paths = [];

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            base.VisitMethodCall(node);

            if (node.Method.Name is not ("Include" or "ThenInclude" or "NotQuiteInclude"))
            {
                return node;
            }

            var target = GetIncludeTarget(node.Arguments[1]);
            if (target is null)
            {
                // 不能静默丢弃：丢掉 Include 会返回未过滤的导航，结果为错误数据。
                throw new NotSupportedException(
                    $"SqlSugar Provider 暂不支持该 Include 形状：{node.Arguments[1]}。"
                    + "仅支持普通导航属性与 `导航.Where(谓词)`（谓词只允许直接使用被 Include 实体的标量属性）。");
            }

            var (member, predicate) = target.Value;
            var path = node.Method.Name == "ThenInclude" && _paths.TryGetValue(node.Arguments[0], out var parent)
                ? $"{parent}.{member}"
                : member;

            _paths[node] = path;

            // 字符串重载可含多级路径（如 "Posts.Comments"），只产生一条路径；
            // loader 按前缀顺序查字典，需把各级前缀一并补齐（已有路径由 Contains 去重）。
            var segments = path.Split('.');
            for (var i = 1; i <= segments.Length; i++)
            {
                var prefix = string.Join('.', segments[..i]);
                if (!paths.Contains(prefix))
                {
                    paths.Add(prefix);
                }
            }

            if (predicate is not null)
            {
                filters[path] = predicate;
            }

            return node;
        }

        private static (string Path, LambdaExpression? Predicate)? GetIncludeTarget(Expression selector)
        {
            selector = StripQuote(selector);

            if (selector is ConstantExpression { Value: string name })
            {
                return (name, null);
            }

            if (selector is not LambdaExpression lambda)
            {
                return null;
            }

            if (Unwrap(lambda.Body) is MemberExpression member)
            {
                return (member.Member.Name, null);
            }

            if (lambda.Body is MethodCallExpression { Method.Name: "Where", Arguments.Count: 2 } call
                && Unwrap(call.Arguments[0]) is MemberExpression navigation
                && StripQuote(call.Arguments[1]) is LambdaExpression predicate
                && predicate.Parameters.Count == 1)
            {
                return (navigation.Member.Name, predicate);
            }

            return null;
        }

        private static Expression StripQuote(Expression expression)
            => expression is UnaryExpression { NodeType: ExpressionType.Quote } quote
                ? quote.Operand
                : expression;

        private static MemberExpression? Unwrap(Expression expression)
            => expression is UnaryExpression { NodeType: ExpressionType.Convert } convert
                ? Unwrap(convert.Operand)
                : expression as MemberExpression;
    }

    private sealed class ContextRebindingVisitor(DbContext context) : ExpressionVisitor
    {
        protected override Expression VisitConstant(ConstantExpression node)
            => node.Value is DbContext captured && !ReferenceEquals(captured, context)
                ? Expression.Constant(context, node.Type)
                : base.VisitConstant(node);
    }

    private static void Walk(Expression expression, SqlSugarQueryPlan plan, List<SqlSugarQueryStep> steps, MethodCallExpression? stopAt = null)
    {
        switch (expression)
        {
            case QueryRootExpression root:
                plan.ElementType = root.ElementType;
                if (root is EntityQueryRootExpression entityRoot)
                {
                    plan.Filters.AddRange(GetQueryFilters(entityRoot.EntityType));
                }

                return;

            case MethodCallExpression call when call == stopAt:
                return;

            case MethodCallExpression call:
                var name = call.Method.Name;

                if (name is "AsNoTracking" or "AsNoTrackingWithIdentityResolution")
                {
                    plan.NoTracking = true;
                    Walk(call.Arguments[0], plan, steps, stopAt);
                    return;
                }

                if (name == "IgnoreQueryFilters")
                {
                    if (call.Arguments.Count == 1)
                    {
                        // 无参重载：关闭全部过滤器
                        plan.IgnoreAllQueryFilters = true;
                    }
                    else
                    {
                        // 具名重载：只关闭同名的具名过滤器（匿名过滤器不受影响，与 EF 一致）
                        foreach (var key in ReadFilterKeys(call.Arguments[1]))
                        {
                            plan.IgnoredQueryFilterKeys.Add(key);
                        }
                    }

                    Walk(call.Arguments[0], plan, steps, stopAt);
                    return;
                }

                if (name is "ExecuteDelete" or "ExecuteUpdate")
                {
                    plan.BulkOperation = name;
                    if (name == "ExecuteUpdate" && call.Arguments.Count > 1)
                    {
                        plan.BulkSetters = call.Arguments[1];
                    }

                    Walk(call.Arguments[0], plan, steps, stopAt);
                    return;
                }

                if (IgnoredMethods.Contains(name))
                {
                    Walk(call.Arguments[0], plan, steps, stopAt);
                    return;
                }

                if (SupportedTerminals.Contains(name) && (name != "Contains" || call.Arguments.Count == 2))
                {
                    plan.Terminal = BuildTerminal(name, call);
                    Walk(call.Arguments[0], plan, steps, stopAt);
                    return;
                }

                if (name == "Cast" && call.Method.IsGenericMethod && call.Arguments.Count == 1)
                {
                    var castType = call.Type.GetGenericArguments()[0];
                    var sourceType = call.Arguments[0].Type.IsGenericType
                        ? call.Arguments[0].Type.GetGenericArguments()[0]
                        : typeof(object);
                    var rootType = FindEntityRoot(call)?.ElementType;

                    // 对齐 EF（NavigationExpandingExpressionVisitor.ProcessCastOfType）：
                    // ① 向上转型（含 Cast<object>）是冗余的；
                    // ② 目标就是查询根实体类型（如 backend 的“上转→用基类过滤→再下转回 TEntity”）同样是冗余的，
                    //    SQL 元素类型本来就是根类型。
                    // 两种情况都直接当无操作丢弃；其余（真下钻到派生类型）尚未实现。
                    if (castType != typeof(object)
                        && !castType.IsAssignableFrom(sourceType)
                        && (rootType is null || !castType.IsAssignableFrom(rootType)))
                    {
                        throw new NotSupportedException(
                            $"SqlSugar Provider 暂不支持 Cast<{castType.Name}>（源元素类型 {sourceType.Name}、查询根 {rootType?.Name ?? "?"}，实体继承体系下钻尚未实现）。");
                    }

                    Walk(call.Arguments[0], plan, steps, stopAt);
                    return;
                }

                if (name == "OfType" && call.Method.IsGenericMethod && call.Arguments.Count == 1)
                {
                    var ofTypeTarget = call.Type.GetGenericArguments()[0];
                    var ofTypeRoot = FindEntityRoot(call)?.ElementType;

                    // OfType<根类型>（模型无派生类型时）是恒等：直接丢弃。
                    if (ofTypeTarget == ofTypeRoot)
                    {
                        Walk(call.Arguments[0], plan, steps, stopAt);
                        return;
                    }

                    throw new NotSupportedException(
                        $"SqlSugar Provider 暂不支持 OfType<{ofTypeTarget.Name}>（实体继承下钻尚未实现；仅 OfType<根类型> 为恒等）。");
                }

                if (name == "Reverse" && call.Arguments.Count == 1)
                {
                    // EF 语义：Reverse 反转已有排序（翻转 OrderBy/ThenBy 方向）。
                    var beforeReverse = steps.Count;
                    Walk(call.Arguments[0], plan, steps, stopAt);

                    var flipped = 0;
                    for (var index = beforeReverse; index < steps.Count; index++)
                    {
                        if (FlipOrdering(steps[index].Method) is { } flippedMethod)
                        {
                            steps[index] = steps[index] with { Method = flippedMethod };
                            flipped++;
                        }
                    }

                    if (flipped == 0)
                    {
                        throw new NotSupportedException(
                            "SqlSugar Provider 的 Reverse 需要先有 OrderBy（与 EF 一致：无排序时 EF 亦报 MissingOrderingInSelectExpression）。");
                    }

                    return;
                }

                if (SupportedOperators.Contains(name))
                {
                    steps.Add(BuildStep(name, call));
                    Walk(call.Arguments[0], plan, steps, stopAt);
                    return;
                }

                throw new NotSupportedException(
                    $"SqlSugar Provider 暂不支持查询运算符 '{name}'（来源：{call.Method.DeclaringType?.Name}）。");

            default:
                throw new NotSupportedException(
                    $"SqlSugar Provider 无法识别的查询表达式节点：{expression.NodeType}（{expression.Type.Name}）。");
        }
    }

    /// <summary>
    /// 找出“投影到无无参构造类型”的 <c>Select</c>，并返回它的源子树（该子树仍可下推给 SqlSugar）。
    /// 匿名类型不算：SqlSugar 能自行物化。
    /// </summary>
    private static bool TryFindNonConstructibleProjection(Expression expression, out Expression source)
    {
        source = expression;
        var current = expression;
        while (current is MethodCallExpression call)
        {
            if (call.Method.Name == "Select"
                && call.Type.IsGenericType
                && call.Type.GetGenericArguments() is [var projected]
                && IsNonConstructibleResult(projected))
            {
                source = call.Arguments[0];
                return true;
            }

            if (call.Arguments.Count == 0)
            {
                break;
            }

            current = call.Arguments[0];
        }

        return false;
    }

    /// <summary>该结果类型是否无法由 SqlSugar 物化（既无 public 也无 non-public 的无参构造）。</summary>
    private static bool IsNonConstructibleResult(Type type)
    {
        if (type.IsAbstract || type.IsInterface || type.IsArray)
        {
            return false;
        }

        // 匿名类型：SqlSugar 能按结果列名物化
        if (type.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), false)
            && type.Name.Contains("AnonymousType", StringComparison.Ordinal))
        {
            return false;
        }

        // 标量/框架类型：由 SqlSugar 按列值直接物化，不涉及构造函数
        // （如 Select(x => x.Name) 投影到 string；这类形状仍按原有策略处理）
        if (type.IsValueType
            || (type.Namespace?.StartsWith("System", StringComparison.Ordinal) ?? true))
        {
            return false;
        }

        return type.GetConstructor(
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            types: Type.EmptyTypes,
            modifiers: null) is null;
    }

    /// <summary>步骤与终止符谓词的 lambda 里是否引用了导航属性（SqlSugar 无法翻译为列）。</summary>
    private static bool ContainsNavigationAccess(SqlSugarQueryPlan plan, DbContext context)
    {
        var finder = new NavigationAccessFinder(context);
        foreach (var step in plan.Steps.Concat(plan.JoinedSteps).Concat(plan.GroupedSteps))
        {
            if (CheckLambda(finder, step.Lambda))
            {
                return true;
            }
        }

        // 终止运算符的谓词（如 AnyAsync(rp => rp.Permission.Number == ...)）同样需要扫描：
        // 它是在执行期才转成 Where 步骤的。
        return CheckLambda(finder, plan.Terminal?.Lambda);
    }

    private static bool CheckLambda(NavigationAccessFinder finder, LambdaExpression? lambda)
    {
        if (lambda is null)
        {
            return false;
        }

        finder.Found = false;
        finder.Visit(lambda.Body);
        return finder.Found;
    }

    /// <summary>把步骤/终止符谓词里的“集合导航 .Any(...)”重写为实体子查询（EXISTS）。</summary>
    private static void RewriteCollectionNavigations(SqlSugarQueryPlan plan, DbContext context)
    {
        for (var i = 0; i < plan.Steps.Count; i++)
        {
            plan.Steps[i] = RewriteStepCollectionNavigations(plan.Steps[i], context);
        }

        for (var i = 0; i < plan.JoinedSteps.Count; i++)
        {
            plan.JoinedSteps[i] = RewriteStepCollectionNavigations(plan.JoinedSteps[i], context);
        }

        for (var i = 0; i < plan.GroupedSteps.Count; i++)
        {
            plan.GroupedSteps[i] = RewriteStepCollectionNavigations(plan.GroupedSteps[i], context);
        }

        if (plan.Terminal is { Lambda: { } terminalLambda } terminal)
        {
            var rewritten = SqlSugarSubqueryRewriter.RewriteNavigationCollections(terminalLambda, context);
            if (!ReferenceEquals(rewritten, terminalLambda))
            {
                plan.Terminal = terminal with { Lambda = rewritten };
            }
        }
    }

    private static SqlSugarQueryStep RewriteStepCollectionNavigations(SqlSugarQueryStep step, DbContext context)
    {
        if (step.Lambda is null)
        {
            return step;
        }

        var rewritten = SqlSugarSubqueryRewriter.RewriteNavigationCollections(step.Lambda, context);
        return ReferenceEquals(rewritten, step.Lambda) ? step : step with { Lambda = rewritten };
    }

    /// <summary>
    /// 尝试把步骤里访问的**引用导航**下推为额外 JOIN
    /// （例：<c>SelectMany(u =&gt; u.UserRoles).Select(ur =&gt; ur.Role.Number)</c>）。
    /// 只处理纯形状：已有 JOIN 计划、导航挂在“当前元素别名”上、单层、外键必需且单列、目标表未重复；
    /// 任一不满足返回 false，由调用方回退客户端求值（保持既有行为）。
    /// </summary>
    private static bool TryPushDownReferenceNavigations(DbContext context, SqlSugarQueryPlan plan)
    {
        if (plan.Join is not { } join)
        {
            // 无 SelectMany 下推计划时不做：结果元素类型会变成被 JOIN 的表，语义不符。
            return false;
        }

        var joins = join.Joins;
        var elementAliasIndex = joins.Count;
        var finder = new NavigationAccessFinder(context);

        // 分组步骤与终止符谓词的别名/时序不确定，带导航访问时不处理。
        if (CheckLambda(finder, plan.Terminal?.Lambda)
            || plan.GroupedSteps.Exists(step => CheckLambda(finder, step.Lambda)))
        {
            return false;
        }

        // 下推后必须仍是 SqlSugar 能执行的形状：Select 投影之后不能再有 Where/OrderBy 等
        // （该限制与是否含导航无关）；否则保持客户端兜底。
        var projected = false;
        foreach (var step in plan.Steps.Concat(plan.JoinedSteps))
        {
            if (step.Method == "Select")
            {
                projected = true;
            }
            else if (projected && step.Method is "Where" or "OrderBy" or "OrderByDescending" or "ThenBy" or "ThenByDescending")
            {
                return false;
            }
        }

        if (!TryMapSteps(context, plan.Steps, joins, elementAliasIndex, finder, out var rootSteps)
            || !TryMapSteps(context, plan.JoinedSteps, joins, elementAliasIndex, finder, out var joinedSteps))
        {
            return false;
        }

        plan.Steps.Clear();
        plan.Steps.AddRange(rootSteps);
        plan.JoinedSteps.Clear();
        plan.JoinedSteps.AddRange(joinedSteps);
        return true;
    }

    private static bool TryMapSteps(
        DbContext context,
        List<SqlSugarQueryStep> steps,
        List<SqlSugarJoinDefinition> joins,
        int elementAliasIndex,
        NavigationAccessFinder finder,
        out List<SqlSugarQueryStep> mapped)
    {
        mapped = [];
        foreach (var step in steps)
        {
            if (step.Lambda is null || !CheckLambda(finder, step.Lambda))
            {
                mapped.Add(step);
                continue;
            }

            if (step.AliasIndex != elementAliasIndex
                || !TryCollectReferenceNavigations(context, step.Lambda, joins, out var collected)
                || collected.Count == 0)
            {
                // 非当前元素别名上的导航、或集合/嵌套导航、可选外键等形状：不支持。
                return false;
            }

            var mapping = new Dictionary<string, int>();
            foreach (var navigation in collected)
            {
                joins.Add(new SqlSugarJoinDefinition(navigation.TargetType, navigation.ParentKey, navigation.ChildKey));
                mapping[navigation.Member] = joins.Count;
            }

            mapped.Add(step with { ReferenceAliases = mapping });
        }

        return true;
    }

    /// <summary>收集 lambda 里挂在该步骤别名上的单层引用导航；遇到不支持的形状返回 false。</summary>
    private static bool TryCollectReferenceNavigations(
        DbContext context,
        LambdaExpression lambda,
        IReadOnlyList<SqlSugarJoinDefinition> joins,
        out List<(string Member, Type TargetType, string ParentKey, string ChildKey)> collected)
    {
        collected = [];
        var seenTargets = new HashSet<Type>(joins.Select(join => join.JoinType));
        var collector = new ReferenceNavigationCollector(context, lambda.Parameters[0], seenTargets, collected);
        collector.Visit(lambda.Body);
        return !collector.Unsupported;
    }

    /// <summary>识别并校验“引用导航访问”；不支持的形状置 <see cref="Unsupported" />。</summary>
    private sealed class ReferenceNavigationCollector(
        DbContext context,
        ParameterExpression parameter,
        HashSet<Type> seenTargets,
        List<(string Member, Type TargetType, string ParentKey, string ChildKey)> collected) : ExpressionVisitor
    {
        public bool Unsupported { get; private set; }

        protected override Expression VisitMember(MemberExpression node)
        {
            if (!Unsupported && ResolveNavigation(node) is { } navigation)
            {
                if (node.Expression != parameter || navigation.IsCollection)
                {
                    // 集合导航（无法直接 JOIN）或嵌套导航（其宿主不是本步骤的参数）：不支持。
                    Unsupported = true;
                }
                else if (collected.Exists(item => item.Member == node.Member.Name))
                {
                    // 同一导航在本 lambda 内重复出现 → 复用同一 JOIN 别名。
                }
                else if (!TryDescribe(navigation, out var description) || !seenTargets.Add(description.TargetType))
                {
                    // 可选外键 / 复合键 / 目标表重复（自引用、回环）：不支持。
                    Unsupported = true;
                }
                else
                {
                    collected.Add((node.Member.Name, description.TargetType, description.ParentKey, description.ChildKey));
                }
            }

            return base.VisitMember(node);
        }

        private Microsoft.EntityFrameworkCore.Metadata.INavigation? ResolveNavigation(MemberExpression node)
            => node.Member.DeclaringType is { } declaring
                ? context.Model.FindEntityType(declaring)?.FindNavigation(node.Member.Name)
                : null;

        private static bool TryDescribe(
            Microsoft.EntityFrameworkCore.Metadata.INavigation navigation,
            out (Type TargetType, string ParentKey, string ChildKey) description)
        {
            description = default;
            var foreignKey = navigation.ForeignKey;
            if (foreignKey.Properties.Count != 1
                || foreignKey.PrincipalKey.Properties.Count != 1
                || !foreignKey.IsRequired)
            {
                return false;
            }

            var foreignKeyProperty = foreignKey.Properties[0].PropertyInfo;
            var principalKeyProperty = foreignKey.PrincipalKey.Properties[0].PropertyInfo;
            if (foreignKeyProperty is null || principalKeyProperty is null)
            {
                return false;
            }

            // parent = 当前别名（IsOnDependent 为真时它持有外键），child = 被 JOIN 的表。
            description = navigation.IsOnDependent
                ? (navigation.TargetEntityType.ClrType, foreignKeyProperty.Name, principalKeyProperty.Name)
                : (navigation.TargetEntityType.ClrType, principalKeyProperty.Name, foreignKeyProperty.Name);
            return true;
        }
    }

    /// <summary>
    /// 链上是否存在“投影（<c>Select</c>）之后再过滤/排序”——SqlSugar 对非实体（投影结果）无法解析列表达式，
    /// 会生成列引用丢失的坏 SQL；EF 支持该形状，故此类链须整链客户端求值。
    /// </summary>
    internal static bool HasProjectionThenFilterOrSort(Expression expression)
    {
        var order = new List<string>();
        var current = expression;
        while (current is MethodCallExpression call)
        {
            order.Add(call.Method.Name);
            current = call.Arguments.Count > 0 ? call.Arguments[0] : null;
        }

        order.Reverse();
        var selectIndex = order.IndexOf("Select");
        if (selectIndex < 0)
        {
            return false;
        }

        for (var index = selectIndex + 1; index < order.Count; index++)
        {
            if (order[index] is "Where" or "OrderBy" or "OrderByDescending" or "ThenBy" or "ThenByDescending")
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 尝试把 <c>Queryable.Join(inner, outerKey, innerKey, resultSelector)</c>（INNER JOIN）下推为 SQL JOIN。
    /// 支持形状：<c>Join</c> 为链尾（其上方只有透传标记/终止符，结果选择器即投影）、两侧键均为单列成员访问、
    /// 两侧源各自只含可下推步骤（Where / 全局过滤器）、无嵌套 Join。其余形状返回 false 回退客户端求值。
    /// </summary>
    private static bool TryUseInnerJoinPushdown(Expression expression, DbContext context, SqlSugarQueryPlan plan)
    {
        var join = FindTailJoin(expression);
        if (join is null || join.Arguments.Count < 5)
        {
            return false;
        }

        // --- 纯结构检查（不改动 plan） ---
        // 收集 Join 链（最内 → 最外）：支持 from a join b join c 的链式 Join。
        var chain = new List<MethodCallExpression>();
        var baseSource = UnwrapSource(join.Arguments[0]);
        while (baseSource is MethodCallExpression { Method.Name: "Join" } innerJoin && innerJoin.Arguments.Count >= 5)
        {
            chain.Insert(0, innerJoin);
            baseSource = UnwrapSource(innerJoin.Arguments[0]);
        }

        chain.Add(join);

        if (ContainsJoinOperator(baseSource) || ContainsJoinOperator(join.Arguments[1]))
        {
            return false;
        }

        if (GetLambda(chain[0], 2) is not { } firstOuterKey)
        {
            return false;
        }

        // 别名：base 元素 = 0，各 Join 内侧元素依次 1..n（同类型自连接需表别名，暂不支持）。
        var aliases = new Dictionary<Type, int> { [firstOuterKey.Parameters[0].Type] = 0 };
        var innerTypes = new List<Type>();
        var innerSources = new List<Expression>();
        var outerKeys = new List<LambdaExpression>();
        var innerKeys = new List<LambdaExpression>();
        foreach (var node in chain)
        {
            var nodeInnerKey = GetLambda(node, 3);
            var nodeInnerType = nodeInnerKey.Parameters[0].Type;
            if (context.Model.FindEntityType(nodeInnerType) is null)
            {
                return false;
            }

            if (aliases.ContainsKey(nodeInnerType))
            {
                // 同类型（自连接）：别名表按类型无法区分 → 仅**单连接**时允许（键/投影靠参数位置区分）。
                if (chain.Count > 1)
                {
                    return false;
                }
            }
            else
            {
                aliases[nodeInnerType] = innerTypes.Count + 1;
            }

            innerTypes.Add(nodeInnerType);
            innerSources.Add(node.Arguments[1]);
            outerKeys.Add(GetLambda(node, 2));
            innerKeys.Add(nodeInnerKey);
        }

        if (context.Model.FindEntityType(firstOuterKey.Parameters[0].Type) is null
            || FindEntityRoot(baseSource) is null
            || innerSources.Any(source => FindEntityRoot(source) is null))
        {
            return false;
        }

        // 键对（含复合键）：子侧实体 = 本 Join 内侧元素；父侧实体须在别名表内。
        var keyPairsPerJoin = new List<List<SqlSugarJoinKeyPair>>();
        for (var index = 0; index < chain.Count; index++)
        {
            if (!TryReadKeyPairs(outerKeys[index], innerKeys[index], out var pairs))
            {
                return false;
            }

            foreach (var pair in pairs)
            {
                if (pair.ChildEntity != innerTypes[index] || !aliases.ContainsKey(pair.ParentEntity))
                {
                    return false;
                }
            }

            keyPairsPerJoin.Add(pairs);
        }

        var resultSelector = GetLambda(join, 4);
        if (resultSelector.Parameters.Count != 2)
        {
            return false;
        }

        // 链式 Join 的投影/键里不允许出现导航访问（按类型映射别名会歧义）。
        if (chain.Count > 1 && UsesNavigationAccess(resultSelector.Body, context))
        {
            return false;
        }

        // 投影直接引用透明标识符本身（而非其成员）时无法绑定别名。
        if (chain.Count > 1 && ReferencesParameterDirectly(resultSelector.Body, resultSelector.Parameters[0]))
        {
            return false;
        }

        // --- 以下可能改动 plan：任一失败都回滚 ElementType 与 Filters ---
        var elementTypeAtEntry = plan.ElementType;
        var filterCountAtEntry = plan.Filters.Count;

        var aboveSteps = new List<SqlSugarQueryStep>();
        Walk(expression, plan, aboveSteps, join);
        aboveSteps.Reverse();
        if (aboveSteps.Any(step => step.Method is not ("Where" or "OrderBy" or "OrderByDescending" or "ThenBy" or "ThenByDescending") || step.Lambda is null))
        {
            return false; // Join 上方只允许 Where/OrderBy（投影被融合在结果选择器里）
        }

        // 反融合：投影被编译器融合进结果选择器 → 把后置算子内联投影体 + 匿名成员折叠后作用到结果选择器的参数上。
        var unfusedAboveSteps = new List<SqlSugarQueryStep>();
        foreach (var step in aboveSteps)
        {
            var body = SqlSugarExpressionRewriters.Substitute(step.Lambda!.Body, step.Lambda.Parameters[0], resultSelector.Body);
            body = SqlSugarExpressionRewriters.FoldAnonymousMembers(body);
            // 结果选择器第一个参数是**透明标识符（非实体）**时，其非实体成员（如 ti.grouped）无法按类型映射。
            var transparent = context.Model.FindEntityType(resultSelector.Parameters[0].Type) is null;
            if (UsesNavigationAccess(body, context)
                || ContainsNullConstant(body)
                || (transparent
                    && (ReferencesParameterDirectly(body, resultSelector.Parameters[0])
                        || UsesNonEntityTransparentMember(body, resultSelector.Parameters[0], context))))
            {
                return false;
            }

            unfusedAboveSteps.Add(step with { Lambda = Expression.Lambda(body, resultSelector.Parameters.ToArray()) });
        }

        var outerSteps = new List<SqlSugarQueryStep>();
        Walk(baseSource, plan, outerSteps);
        outerSteps.Reverse();
        if (outerSteps.Any(step => step.Method != "Where"))
        {
            return Fail();
        }

        var rootElementType = plan.ElementType;
        var rootFilterCount = plan.Filters.Count;

        var joinPlan = new SqlSugarJoinPlan { ElementAliasIndex = 0 };
        for (var index = 0; index < chain.Count; index++)
        {
            // 内侧源步骤（并入 ON）；Walk 会覆盖 ElementType 并追加内侧过滤器 → save/restore。
            var innerSteps = new List<SqlSugarQueryStep>();
            Walk(innerSources[index], plan, innerSteps);
            plan.ElementType = rootElementType;
            if (plan.Filters.Count > rootFilterCount)
            {
                plan.Filters.RemoveRange(rootFilterCount, plan.Filters.Count - rootFilterCount);
            }

            innerSteps.Reverse();
            if (innerSteps.Any(step => step.Method != "Where" || step.Lambda is null))
            {
                return Fail();
            }

            var innerPredicates = innerSteps.Select(step => step.Lambda!).ToList();
            if (!HasIgnoreQueryFilters(innerSources[index])
                && context.Model.FindEntityType(innerTypes[index]) is { } innerEntity)
            {
                foreach (var filter in GetQueryFilters(innerEntity))
                {
                    if (filter.Expression is { } filterExpression && plan.ShouldApplyQueryFilter(filter))
                    {
                        innerPredicates.Add(RebindContext(filterExpression, context));
                    }
                }
            }

            joinPlan.Joins.Add(new SqlSugarJoinDefinition(
                innerTypes[index],
                keyPairsPerJoin[index][0].ParentProperty,
                keyPairsPerJoin[index][0].ChildProperty)
            {
                InnerPredicates = innerPredicates,
                KeyPairs = keyPairsPerJoin[index],
                ParentAliasIndex = aliases[keyPairsPerJoin[index][0].ParentEntity]
            });
        }

        // 反融合后的后置算子（Where/OrderBy）：与结尾投影用同一套别名绑定。
        foreach (var step in unfusedAboveSteps)
        {
            plan.JoinedSteps.Add(step with
            {
                AliasIndex = joinPlan.ElementAliasIndex,
                EntityAliases = aliases,
                CapturedAliases = new Dictionary<ParameterExpression, int>
                {
                    [resultSelector.Parameters[1]] = chain.Count
                }
            });
        }

        if (resultSelector.Body is ParameterExpression directParameter)
        {
            // 结果选择器直接返回某一侧实体：不追加投影，元素别名指向该侧。
            joinPlan.ElementAliasIndex = ReferenceEquals(directParameter, resultSelector.Parameters[1]) ? chain.Count : 0;
        }
        else
        {
            // 结果选择器即投影：透明标识符按**类型**映射（EntityAliases），最后一个内层参数用 CapturedAliases。
            plan.JoinedSteps.Add(new SqlSugarQueryStep("Select", resultSelector, null)
            {
                AliasIndex = joinPlan.ElementAliasIndex,
                EntityAliases = aliases,
                CapturedAliases = new Dictionary<ParameterExpression, int>
                {
                    [resultSelector.Parameters[1]] = chain.Count
                }
            });
        }

        plan.Steps.AddRange(outerSteps);
        plan.Join = joinPlan;
        return true;

        bool Fail()
        {
            plan.ElementType = elementTypeAtEntry;
            if (plan.Filters.Count > filterCountAtEntry)
            {
                plan.Filters.RemoveRange(filterCountAtEntry, plan.Filters.Count - filterCountAtEntry);
            }

            return false;
        }
    }

    /// <summary>沿源方向找到链尾的 <c>Join</c> 节点；其上方只允许透传标记/终止符/Where/OrderBy，否则返回 null。</summary>
    private static MethodCallExpression? FindTailJoin(Expression expression)
    {
        var current = UnwrapSource(expression);
        while (current is MethodCallExpression call)
        {
            if (call.Method.Name == "Join")
            {
                return call;
            }

            if (!IgnoredMethods.Contains(call.Method.Name)
                && !SupportedTerminals.Contains(call.Method.Name)
                && call.Method.Name is not ("Where" or "OrderBy" or "OrderByDescending" or "ThenBy" or "ThenByDescending"))
            {
                return null;
            }

            if (call.Arguments.Count == 0)
            {
                return null;
            }

            current = UnwrapSource(call.Arguments[0]);
        }

        return null;
    }

    /// <summary>
    /// 尝试把 <c>join … into … DefaultIfEmpty()</c>（左连接）下推为 SQL <c>LEFT JOIN</c>。
    /// 规范形状：<c>SelectMany(GroupJoin(...), x =&gt; x.X.DefaultIfEmpty(), (t, i) =&gt; ...)</c>，两个键均为简单成员访问。
    /// **元素别名 = 外层别名**；内侧源的 Where / 全局过滤器并入 ON；投影之后的步骤不下推。
    /// </summary>
    private static bool TryUseLeftJoinPushdown(Expression expression, DbContext context, SqlSugarQueryPlan plan)
    {
        if (FindGroupJoinSelectMany(expression) is not { } selectMany
            || selectMany.Arguments[0] is not MethodCallExpression { Method.Name: "GroupJoin" } groupJoin
            || groupJoin.Arguments.Count < 5)
        {
            return false;
        }

        if (GetLambda(selectMany, 1) is not { } collectionSelector || UnwrapDefaultIfEmpty(collectionSelector.Body) is null)
        {
            return false;
        }

        if (!TryReadKeyPairs(GetLambda(groupJoin, 2)!, GetLambda(groupJoin, 3)!, out var keyPairs))
        {
            return false;
        }

        var outerType = GetLambda(groupJoin, 2)!.Parameters[0].Type;
        var innerType = GetLambda(groupJoin, 3)!.Parameters[0].Type;
        if (context.Model.FindEntityType(outerType) is null || context.Model.FindEntityType(innerType) is null)
        {
            return false;
        }

        if (FindEntityRoot(groupJoin.Arguments[0]) is not { } outerRoot)
        {
            return false;
        }

        // 先收集并校验 SelectMany 之上的步骤（全部通过后再改 plan，避免半成品）：
        // 投影之后还有任何步骤（含再次投影）都不下推——其行参数是投影结果，不能绑到实体别名。
        var aboveSteps = new List<SqlSugarQueryStep>();
        Walk(expression, plan, aboveSteps, selectMany);
        aboveSteps.Reverse();
        var aboveStepsCollected = aboveSteps.Count > 0;
        if (aboveStepsCollected)
        {
            // 支持的形状：若干个 Where/OrderBy（作用在**透明标识符**上，按类型映射到 JOIN 别名）
            // 后接**唯一一个** Select（投影），且 Select 必须在最后；投影之后再有任何步骤（含再次投影）不下推。
            for (var index = 0; index < aboveSteps.Count; index++)
            {
                var step = aboveSteps[index];
                if (step.Method == "Select")
                {
                    if (index != aboveSteps.Count - 1)
                    {
                        return false;
                    }

                    continue;
                }

                if (step.Method is not ("Where" or "OrderBy" or "OrderByDescending" or "ThenBy" or "ThenByDescending"))
                {
                    return false;
                }
            }

            // 透明标识符按**类型**映射到别名：外层/内层为同一实体类型时无法区分 → 不下推。
            if (outerType == innerType)
            {
                return false;
            }
        }

        // 投影来源：① 有结尾 Select（透明标识符形状）直接用；② 末尾不是 Select（投影被编译器**融合**进
        // 3 参 SelectMany 的结果选择器）→ **反融合**：把后置算子内联投影体 + 匿名成员折叠后作用到结果选择器的参数上，
        // 再补回结尾投影。无后置算子时同样把结果选择器当投影。
        var fusedProjection = aboveStepsCollected && aboveSteps[^1].Method != "Select";
        if (!aboveStepsCollected || fusedProjection)
        {
            if (GetLambda(selectMany, 2) is not { } resultSelector || resultSelector.Parameters.Count != 2)
            {
                return false;
            }

            if (fusedProjection)
            {
                for (var index = 0; index < aboveSteps.Count; index++)
                {
                    var step = aboveSteps[index];
                    if (step.Lambda is null)
                    {
                        return false;
                    }

                    var body = SqlSugarExpressionRewriters.Substitute(step.Lambda.Body, step.Lambda.Parameters[0], resultSelector.Body);
                    body = SqlSugarExpressionRewriters.FoldAnonymousMembers(body);
                    // SqlSugar 无法安全处理“计算表达式（CASE）与 null 的比较”（会把 null 绑成 'NULL' 字符串）→ 回退。
                    if (ReferencesParameterDirectly(body, resultSelector.Parameters[0])
                        || UsesNonEntityTransparentMember(body, resultSelector.Parameters[0], context)
                        || ContainsNullConstant(body))
                    {
                        return false;
                    }

                    aboveSteps[index] = step with { Lambda = Expression.Lambda(body, resultSelector.Parameters.ToArray()) };
                }
            }

            aboveSteps.Add(new SqlSugarQueryStep("Select", resultSelector, null));
        }

        // 外层源自身的步骤 → 根步骤（同时会设置 plan.ElementType 与根过滤器）
        var outerSteps = new List<SqlSugarQueryStep>();
        Walk(outerRoot, plan, outerSteps);
        outerSteps.Reverse();
        plan.Steps.AddRange(outerSteps);
        var rootElementType = plan.ElementType;
        var rootFilterCount = plan.Filters.Count;

        // 内侧源的步骤：Walk 会覆盖 plan.ElementType 并追加内侧过滤器 → save/restore
        var innerSteps = new List<SqlSugarQueryStep>();
        Walk(groupJoin.Arguments[1], plan, innerSteps);
        plan.ElementType = rootElementType;
        if (plan.Filters.Count > rootFilterCount)
        {
            plan.Filters.RemoveRange(rootFilterCount, plan.Filters.Count - rootFilterCount);
        }

        innerSteps.Reverse();
        var innerPredicates = new List<LambdaExpression>();
        foreach (var step in innerSteps)
        {
            if (step.Method != "Where" || step.Lambda is null)
            {
                return false;
            }

            innerPredicates.Add(step.Lambda);
        }

        if (!HasIgnoreQueryFilters(groupJoin.Arguments[1])
            && context.Model.FindEntityType(innerType) is { } innerEntityType)
        {
            foreach (var filter in SqlSugarQueryEngine.GetQueryFilters(innerEntityType))
            {
                if (filter.Expression is { } filterExpression && plan.ShouldApplyQueryFilter(filter))
                {
                    innerPredicates.Add(SqlSugarQueryEngine.RebindContext(filterExpression, context));
                }
            }
        }

        var joinPlan = new SqlSugarJoinPlan { ElementAliasIndex = 0 };
        joinPlan.Joins.Add(new SqlSugarJoinDefinition(innerType, keyPairs[0].ParentProperty, keyPairs[0].ChildProperty, SqlSugarJoinKind.Left)
        {
            InnerPredicates = innerPredicates,
            KeyPairs = keyPairs
        });

        // SelectMany 之上的步骤用**嵌套透明标识符**引用外层/内层实体 → 按类型→别名绑定
        var innerAliasIndex = joinPlan.Joins.Count;
        var aliases = new Dictionary<Type, int> { [outerType] = 0 };
        if (innerType != outerType)
        {
            aliases[innerType] = innerAliasIndex;
        }

        // 步骤绑定：① 反融合 / 无后置算子 → 结果选择器两参数按“(外层=0, 内层=innerAlias)”捕获；
        //          ② 有结尾 Select（透明标识符形状）→ 仅按**类型**映射（EntityAliases）。
        plan.JoinedSteps.AddRange(aboveSteps.Select(step =>
        {
            var parameters = step.Lambda?.Parameters;
            IReadOnlyDictionary<ParameterExpression, int>? captured = null;
            if (parameters is { Count: 2 } && (!aboveStepsCollected || fusedProjection))
            {
                captured = fusedProjection
                    ? new Dictionary<ParameterExpression, int> { [parameters[1]] = innerAliasIndex }
                    : new Dictionary<ParameterExpression, int>
                    {
                        [parameters[0]] = 0,
                        [parameters[1]] = innerAliasIndex
                    };
            }

            return step with
            {
                AliasIndex = joinPlan.ElementAliasIndex,
                EntityAliases = aliases,
                CapturedAliases = captured
            };
        }));

        plan.Join = joinPlan;
        return true;
    }

    /// <summary>链上是否出现 <c>IgnoreQueryFilters</c>（含具名重载）。</summary>
    private static bool HasIgnoreQueryFilters(Expression expression)
    {
        var current = expression;
        while (current is MethodCallExpression call)
        {
            if (call.Method.Name == "IgnoreQueryFilters")
            {
                return true;
            }

            current = call.Arguments.Count > 0 ? call.Arguments[0] : null;
        }

        return false;
    }

    /// <summary>链上第一个 3 参 <c>SelectMany</c>（左连接的编译形态）。</summary>
    private static MethodCallExpression? FindGroupJoinSelectMany(Expression expression)
    {
        var current = expression;
        while (current is MethodCallExpression call)
        {
            if (call.Method.Name == "SelectMany" && call.Arguments.Count == 3)
            {
                return call;
            }

            current = call.Arguments.Count > 0 ? call.Arguments[0] : null;
        }

        return null;
    }

    /// <summary>取出 <c>p.Nav.DefaultIfEmpty()</c> 里的导航成员；不是该形状则返回 null。</summary>
    private static MemberExpression? UnwrapDefaultIfEmpty(Expression body)
    {
        var current = body;
        if (current is UnaryExpression { NodeType: ExpressionType.Quote } quote)
        {
            current = quote.Operand;
        }

        return current is MethodCallExpression { Method.Name: "DefaultIfEmpty" } call
               && call.Arguments.Count > 0
               && call.Arguments[0] is MemberExpression member
            ? member
            : null;
    }

    /// <summary>表达式里是否出现导航访问（成员声明类型是实体且该成员是导航）。</summary>
    private static bool UsesNavigationAccess(Expression body, DbContext context)
    {
        var finder = new NavigationAccessFinder(context);
        finder.Visit(body);
        return finder.Found;
    }

    /// <summary>表达式是否**直接引用**某个参数（作为成员访问的对象时不算，如 <c>x.p</c> 中的 <c>x</c>）。</summary>
    private static bool ReferencesParameterDirectly(Expression body, ParameterExpression parameter)
    {
        var finder = new DirectParameterFinder(parameter);
        finder.Visit(body);
        return finder.Found;
    }

    private sealed class DirectParameterFinder(ParameterExpression parameter) : ExpressionVisitor
    {
        public bool Found { get; private set; }

        protected override Expression VisitMember(MemberExpression node)
            => ReferenceEquals(node.Expression, parameter) ? node : base.VisitMember(node);

        protected override Expression VisitParameter(ParameterExpression node)
        {
            if (ReferenceEquals(node, parameter))
            {
                Found = true;
            }

            return base.VisitParameter(node);
        }
    }

    /// <summary>透明标识符的**非实体**成员（如 <c>ti.grouped</c>）无法按类型映射到别名 → 用于拒绝。</summary>
    private static bool UsesNonEntityTransparentMember(Expression body, ParameterExpression transparent, DbContext context)
    {
        var finder = new NonEntityTransparentMemberFinder(context, transparent);
        finder.Visit(body);
        return finder.Found;
    }

    private sealed class NonEntityTransparentMemberFinder(DbContext context, ParameterExpression transparent) : ExpressionVisitor
    {
        public bool Found { get; private set; }

        protected override Expression VisitMember(MemberExpression node)
        {
            if (!Found
                && ReferenceEquals(node.Expression, transparent)
                && context.Model.FindEntityType(node.Type) is null)
            {
                Found = true;
            }

            return base.VisitMember(node);
        }
    }

    /// <summary>表达式里是否出现 <c>null</c> 常量（SqlSugar 对“计算表达式与 null 比较”会错算 → 用于拒绝）。</summary>
    private static bool ContainsNullConstant(Expression body)
    {
        var finder = new NullConstantFinder();
        finder.Visit(body);
        return finder.Found;
    }

    private sealed class NullConstantFinder : ExpressionVisitor
    {
        public bool Found { get; private set; }

        protected override Expression VisitConstant(ConstantExpression node)
        {
            if (node.Value is null)
            {
                Found = true;
            }

            return base.VisitConstant(node);
        }
    }

    /// <summary>在表达式中查找“导航属性访问”。</summary>
    private sealed class NavigationAccessFinder(DbContext context) : ExpressionVisitor
    {
        public bool Found { get; set; }

        protected override Expression VisitMember(MemberExpression node)
        {
            if (!Found && node.Member.DeclaringType is { } declaring)
            {
                var entityType = context.Model.FindEntityType(declaring);
                if (entityType?.FindNavigation(node.Member.Name) is not null)
                {
                    Found = true;
                }
            }

            return base.VisitMember(node);
        }
    }

    /// <summary>链上（沿源方向）是否出现 <c>Join</c> / <c>GroupJoin</c>。</summary>
    /// <summary>找出链上的独立 <c>DefaultIfEmpty</c>（非 <c>join … into … DefaultIfEmpty()</c> 的左连接形态）。</summary>
    private static MethodCallExpression? FindDefaultIfEmpty(Expression expression)
    {
        var current = expression;
        while (current is MethodCallExpression call)
        {
            if (call.Method.DeclaringType == typeof(Queryable) && call.Method.Name == "DefaultIfEmpty")
            {
                return call;
            }

            if (call.Arguments.Count == 0)
            {
                break;
            }

            current = call.Arguments[0];
        }

        return null;
    }

    private static bool ContainsJoinOperator(Expression expression)
    {
        var current = expression;
        while (current is MethodCallExpression call)
        {
            if (call.Method.Name is "Join" or "GroupJoin")
            {
                return true;
            }

            current = call.Arguments.Count > 0 ? call.Arguments[0] : null;
        }

        return false;
    }

    /// <summary>收集链上除主源外的其它实体查询根（如 left join 的内侧），供客户端求值前物化。</summary>
    private static void CollectExtraSources(Expression expression, DbContext context, SqlSugarQueryPlan plan)
    {
        var sources = new List<Expression>();
        new JoinSourceCollector(sources).Visit(expression);

        foreach (var source in sources)
        {
            // 必须以**原节点**（可能被 Quote/Convert 包着）入表，替换才能按引用命中；
            // 实体类型校验用解包后的节点。
            var unwrapped = UnwrapSource(source);
            if (ReferenceEquals(source, plan.ClientSideSource)
                || ReferenceEquals(unwrapped, plan.ClientSideSource)
                || plan.ExtraSources.Contains(source)
                || FindEntityRoot(unwrapped) is not { } root
                || context.Model.FindEntityType(root.ElementType) is null)
            {
                continue;
            }

            plan.ExtraSources.Add(source);
        }
    }

    /// <summary>取 join/group join 的外侧源子树（含其自身的 IgnoreQueryFilters 等标记）。</summary>
    private static Expression? FindJoinOuterSource(Expression expression)
    {
        var current = UnwrapSource(expression);
        while (current is MethodCallExpression call)
        {
            if (call.Arguments.Count == 0)
            {
                return null;
            }

            var outer = UnwrapSource(call.Arguments[0]);
            if (!ContainsJoinOperator(outer))
            {
                // 只返回**不再含 Join** 的外层源（嵌套 Join 时需一直下钻到最外层源），否则 Walk 会抛“不支持 Join”。
                return outer;
            }

            current = outer;
        }

        return null;
    }

    /// <summary>解包 Quote/Convert（查询源在表达式树里常被包一层）。</summary>
    private static Expression UnwrapSource(Expression expression)
        => expression switch
        {
            UnaryExpression { NodeType: ExpressionType.Quote or ExpressionType.Convert or ExpressionType.ConvertChecked } unary => UnwrapSource(unary.Operand),
            _ => expression,
        };

    /// <summary>
    /// 读取 JOIN 的键对：单个成员访问（1 列）或匿名类型（复合键，两侧按位置配对）。
    /// 父/子侧实体类型由键表达式**根的实体类型**得出（如 <c>x.i1.Id</c> → (I1, Id)）；其余形状返回 false。
    /// </summary>
    private static bool TryReadKeyPairs(
        LambdaExpression outerKey,
        LambdaExpression innerKey,
        out List<SqlSugarJoinKeyPair> pairs)
    {
        pairs = [];
        var outerMembers = ReadKeyMembers(outerKey.Body);
        var innerMembers = ReadKeyMembers(innerKey.Body);
        if (outerMembers is null || innerMembers is null || outerMembers.Count == 0 || outerMembers.Count != innerMembers.Count)
        {
            return false;
        }

        for (var index = 0; index < outerMembers.Count; index++)
        {
            pairs.Add(new SqlSugarJoinKeyPair(
                outerMembers[index].EntityType,
                outerMembers[index].Property,
                innerMembers[index].EntityType,
                innerMembers[index].Property));
        }

        return true;
    }

    private static List<(Type EntityType, string Property)>? ReadKeyMembers(Expression body)
    {
        switch (UnwrapSource(body))
        {
            case MemberExpression { Expression: { } owner } member:
                return [(owner.Type, member.Member.Name)];
            case NewExpression { Arguments.Count: > 0 } anonymous:
                var names = new List<(Type EntityType, string Property)>();
                foreach (var argument in anonymous.Arguments)
                {
                    if (UnwrapSource(argument) is not MemberExpression { Expression: { } elementOwner } element)
                    {
                        return null;
                    }

                    names.Add((elementOwner.Type, element.Member.Name));
                }

                return names;
            default:
                return null;
        }
    }

    /// <summary>
    /// 收集“另一个查询源”子树：<c>Join</c>/<c>GroupJoin</c> 的内侧、<c>SelectMany</c> 的查询源（非导航成员访问）。
    /// 保留原节点（不换成裸根），这样内侧源自己的 <c>IgnoreQueryFilters()</c> 等标记不会丢。
    /// </summary>
    private sealed class JoinSourceCollector(List<Expression> sources) : ExpressionVisitor
    {
        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            switch (node.Method.Name)
            {
                case "Join" or "GroupJoin" when node.Arguments.Count >= 2:
                    Add(node.Arguments[1]);
                    break;
                case "SelectMany" when node.Arguments.Count >= 2 && ContainsQueryRoot(node.Arguments[1]):
                    Add(node.Arguments[1]);
                    break;
            }

            return base.VisitMethodCall(node);
        }

        private void Add(Expression expression)
        {
            if (!sources.Contains(expression))
            {
                sources.Add(expression);
            }
        }

        private static bool ContainsQueryRoot(Expression expression)
        {
            var finder = new QueryRootFinder();
            finder.Visit(expression);
            return finder.Found;
        }
    }

    private sealed class QueryRootFinder : ExpressionVisitor
    {
        public bool Found { get; private set; }

        protected override Expression VisitExtension(Expression node)
        {
            if (node is EntityQueryRootExpression)
            {
                Found = true;
            }

            return base.VisitExtension(node);
        }
    }

    private sealed class EntityRootCollector(List<Expression> roots) : ExpressionVisitor
    {
        protected override Expression VisitExtension(Expression node)
        {
            if (node is EntityQueryRootExpression)
            {
                roots.Add(node);
            }

            return base.VisitExtension(node);
        }
    }

    /// <summary>链上（沿源方向）是否出现 <c>Join</c> / <c>GroupJoin</c>。</summary>
    /// <summary>链上（沿源方向）找出 <c>Cast&lt;T&gt;</c> 调用。</summary>
    private static MethodCallExpression? FindCastCall(Expression expression)
    {
        var current = expression;
        while (current is MethodCallExpression call)
        {
            if (call.Method.Name == "Cast")
            {
                return call;
            }

            current = call.Arguments.Count > 0 ? call.Arguments[0] : null;
        }

        return null;
    }

    private static SqlSugarQueryStep BuildStep(string name, MethodCallExpression call)
        => name switch
        {
            "Where" or "Select" or "OrderBy" or "OrderByDescending" or "ThenBy" or "ThenByDescending"
                => new SqlSugarQueryStep(name, GetLambda(call, 1), null),
            "Skip" or "Take"
                => new SqlSugarQueryStep(name, null, Evaluate(call.Arguments[1])),
            "Distinct"
                => new SqlSugarQueryStep(name, null, null),
            _ => throw new NotSupportedException($"SqlSugar Provider 暂不支持查询运算符 '{name}'。")
        };

    private static SqlSugarQueryTerminal BuildTerminal(string name, MethodCallExpression call)
        => name switch
        {
            "ElementAt" or "ElementAtOrDefault"
                => new SqlSugarQueryTerminal(name, null, Evaluate(call.Arguments[1])),
            "Contains"
                => new SqlSugarQueryTerminal(name, null, Evaluate(call.Arguments[1])),
            _ => call.Arguments.Count > 1 && call.Arguments[1] is LambdaExpression or UnaryExpression
                ? new SqlSugarQueryTerminal(name, GetLambda(call, 1))
                : new SqlSugarQueryTerminal(name, null)
        };

    private static LambdaExpression GetLambda(MethodCallExpression call, int index)
    {
        var argument = call.Arguments[index];
        if (argument is UnaryExpression { NodeType: ExpressionType.Quote } quote)
        {
            argument = quote.Operand;
        }

        return argument as LambdaExpression
               ?? throw new NotSupportedException($"SqlSugar Provider 期望 lambda 参数，实际为 {argument.NodeType}。");
    }

    private static object? Evaluate(Expression expression)
        => Expression.Lambda(expression).Compile().DynamicInvoke();

    #endregion

    #region 查询构建

    private static SqlSugarQueryState BuildQueryable(SqlSugarClient client, SqlSugarQueryPlan plan)
    {
        var elementType = plan.ElementType
                          ?? throw new NotSupportedException("SqlSugar Provider 未找到查询根（QueryRootExpression）。");

        // 集合运算（Union/Concat）：每个操作数独立构建后再合并。
        if (plan.SetOperation is { } setOperation)
        {
            var operands = new List<object>();
            foreach (var operand in setOperation.Operands)
            {
                var operandPlan = BuildPlan(operand, plan.Context);
                operands.Add(BuildQueryable(client, operandPlan).Queryable);
            }

            var setState = new SqlSugarQueryState
            {
                Queryable = CombineSetOperation(client, setOperation.Method, operands, elementType),
                ElementType = elementType,
                Aliases = [Expression.Parameter(elementType, "t0")],
                Context = plan.Context
            };

            // 集合运算**上方**的步骤（如 .Where/.OrderBy/.Select）：SqlSugar 包成 SELECT * FROM (...) unionTable。
            foreach (var step in plan.Steps)
            {
                ApplyStep(setState, step);
            }

            return setState;
        }

        var state = new SqlSugarQueryState
        {
            Queryable = CreateRoot(client, elementType),
            ElementType = elementType,
            Aliases = [Expression.Parameter(elementType, "t0")],
            Context = plan.Context
        };

        foreach (var step in plan.Steps)
        {
            ApplyStep(state, step);
        }

        if (plan.GroupBy is { } groupBy)
        {
            ApplyGroupBy(state, groupBy.KeySelector);
            foreach (var having in groupBy.Havings)
            {
                ApplyHaving(state, having);
            }

            foreach (var step in groupBy.Sorts)
            {
                ApplyStep(state, step);
            }

            ApplyStep(state, new SqlSugarQueryStep("Select", groupBy.Projection, null));
            foreach (var step in plan.GroupedSteps)
            {
                ApplyStep(state, step);
            }

            return state;
        }

        if (plan.Join is { } join)
        {
            foreach (var definition in join.Joins)
            {
                ApplyJoin(state, definition);
            }

            var elementIndex = Math.Min(join.ElementAliasIndex, state.Aliases.Count - 1);
            state.ResultAliasIndex = elementIndex;
            state.ElementType = state.Aliases[elementIndex].Type;

            foreach (var step in plan.JoinedSteps)
            {
                ApplyStep(state, step);
            }
        }

        return state;
    }

    /// <summary>
    /// 执行查询级批量操作：把累积的 Where 谓词（含全局过滤器）交给 SqlSugar 的 <c>Deleteable</c> / <c>Updateable</c>。
    /// 支持 <c>ExecuteDelete</c> 与 <c>ExecuteUpdate</c>；JOIN/GROUP BY 与其它运算符（Select/Skip/Take 等）暂不支持。
    /// </summary>
    private static object? ExecuteBulk(SqlSugarClient client, SqlSugarQueryPlan plan)
    {
        var elementType = plan.ElementType
                          ?? throw new NotSupportedException("批量操作未找到查询根（QueryRootExpression）。");

        if (plan.Join is not null || plan.GroupBy is not null)
        {
            throw new NotSupportedException($"{plan.BulkOperation} 暂不支持 JOIN / GROUP BY 查询。");
        }

        var predicates = new List<LambdaExpression>();
        foreach (var step in plan.Steps)
        {
            if (step.Method != "Where" || step.Lambda is null || step.AliasIndex != 0)
            {
                throw new NotSupportedException($"{plan.BulkOperation} 目前只支持 Where 过滤，不支持 {step.Method}。");
            }

            predicates.Add(SqlSugarSubqueryRewriter.Rewrite(step.Lambda, plan.Context));
        }

        return plan.BulkOperation switch
        {
            "ExecuteDelete" => BulkDeleteMethod
                .MakeGenericMethod(elementType)
                .Invoke(null, [client, predicates]),
            "ExecuteUpdate" => BulkUpdateMethod
                .MakeGenericMethod(elementType)
                .Invoke(null, [client, predicates, plan.BulkSetters ?? throw new NotSupportedException("ExecuteUpdate 未找到赋值表达式。")]),
            _ => throw new NotSupportedException($"{plan.BulkOperation} 尚未实现。"),
        };
    }

    private static readonly MethodInfo BulkDeleteMethod = typeof(SqlSugarQueryEngine)
        .GetMethod(nameof(BulkDeleteCore), BindingFlags.NonPublic | BindingFlags.Static)!;

    private static readonly MethodInfo BulkUpdateMethod = typeof(SqlSugarQueryEngine)
        .GetMethod(nameof(BulkUpdateCore), BindingFlags.NonPublic | BindingFlags.Static)!;

    private static int BulkDeleteCore<T>(SqlSugarClient client, IReadOnlyList<LambdaExpression> predicates)
        where T : class, new()
    {
        var deleteable = client.Deleteable<T>();
        foreach (var predicate in predicates)
        {
            deleteable = deleteable.Where(ToTypedPredicate<T>(predicate));
        }

        return deleteable.ExecuteCommand();
    }

    /// <summary>把 <c>ExecuteUpdate</c> 的 <c>SetProperty</c> 项翻译为 SqlSugar 的 <c>SetColumns</c> 赋值。</summary>
    private static int BulkUpdateCore<T>(SqlSugarClient client, IReadOnlyList<LambdaExpression> predicates, Expression setters)
        where T : class, new()
    {
        var updateable = client.Updateable<T>();
        foreach (var predicate in predicates)
        {
            updateable = updateable.Where(ToTypedPredicate<T>(predicate));
        }

        var parameter = Expression.Parameter(typeof(T), "it");
        var assignments = ParseSetters(setters, parameter);
        if (assignments.Count == 0)
        {
            throw new NotSupportedException("ExecuteUpdate 未包含任何 SetProperty 赋值。");
        }

        foreach (var (property, value) in assignments)
        {
            updateable = updateable.SetColumns(BuildSetterLambda<T>(property, value, parameter));
        }

        return updateable.ExecuteCommand();
    }

    /// <summary>
    /// 展开 EF 的赋值数组：<c>ExecuteUpdate</c> 的第二个参数是 <c>ITuple[]</c>，
    /// 每项为 <c>Tuple&lt;Delegate, object&gt;(属性选择器, 值)</c>；值可能是 lambda（含列引用）或已求值的常量。
    /// </summary>
    private static List<(Expression Property, Expression Value)> ParseSetters(Expression setters, ParameterExpression parameter)
    {
        if (setters is not NewArrayExpression { NodeType: ExpressionType.NewArrayInit } array)
        {
            throw new NotSupportedException("ExecuteUpdate 的赋值表达式格式无法识别。");
        }

        var assignments = new List<(Expression Property, Expression Value)>(array.Expressions.Count);
        foreach (var element in array.Expressions)
        {
            if (element is not NewExpression { Arguments.Count: 2 } tuple
                || UnwrapLambda(tuple.Arguments[0]) is not { } propertyLambda)
            {
                throw new NotSupportedException("ExecuteUpdate 的赋值项格式无法识别。");
            }

            var valueArgument = tuple.Arguments[1];
            var valueBody = UnwrapLambda(valueArgument) is { } valueLambda
                ? Rebind(valueLambda.Body, valueLambda.Parameters[0], parameter)
                : UnwrapBoxing(valueArgument);

            assignments.Add((Rebind(propertyLambda.Body, propertyLambda.Parameters[0], parameter), valueBody));
        }

        return assignments;
    }

    /// <summary>拆掉 <c>Convert(value, object)</c> 装箱包装，还原值表达式本身。</summary>
    private static Expression UnwrapBoxing(Expression expression)
        => expression is UnaryExpression { NodeType: ExpressionType.Convert } convert && convert.Type == typeof(object)
            ? convert.Operand
            : expression;

    /// <summary>构造 <c>it =&gt; it.Prop == value</c>：SqlSugar 的 <c>SetColumns(Expression&lt;Func&lt;T,bool&gt;&gt;)</c> 把 <c>==</c> 视为赋值。</summary>
    private static Expression<Func<T, bool>> BuildSetterLambda<T>(Expression property, Expression value, ParameterExpression parameter)
    {
        var propertyBody = SqlSugarExpressionEvaluator.Evaluate(EfPropertyRewriter.Rewrite(property), parameter);
        var valueBody = SqlSugarExpressionEvaluator.Evaluate(EfPropertyRewriter.Rewrite(value), parameter);
        return Expression.Lambda<Func<T, bool>>(Expression.Equal(propertyBody, valueBody), parameter);
    }

    private static Expression Rebind(Expression body, ParameterExpression from, ParameterExpression to)
        => new ParameterRebinder([from], [to]).Visit(body)!;

    /// <summary>去掉 <c>Quote</c> 包装并取出 lambda。</summary>
    private static LambdaExpression? UnwrapLambda(Expression expression)
        => expression switch
        {
            LambdaExpression lambda => lambda,
            UnaryExpression { NodeType: ExpressionType.Quote } quote => UnwrapLambda(quote.Operand),
            UnaryExpression { NodeType: ExpressionType.Convert } convert => UnwrapLambda(convert.Operand),
            _ => null,
        };

    private static Expression<Func<T, bool>> ToTypedPredicate<T>(LambdaExpression predicate)
    {
        var parameter = Expression.Parameter(typeof(T), "it");
        var body = new ParameterRebinder([predicate.Parameters[0]], [parameter]).Visit(predicate.Body)!;
        body = EfPropertyRewriter.Rewrite(body);
        body = SqlSugarExpressionEvaluator.Evaluate(body, parameter);
        return Expression.Lambda<Func<T, bool>>(body, parameter);
    }

    /// <summary>应用 GROUP BY（键选择器绑定到源元素，即别名 0）。</summary>
    private static void ApplyGroupBy(SqlSugarQueryState state, LambdaExpression keySelector)
    {
        var typed = TypedLambda(keySelector, state.Aliases, 0, typeof(object), convertBody: true);
        var method = state.Queryable.GetType()
                         .GetMethods()
                         .FirstOrDefault(m => m.Name == "GroupBy"
                                              && !m.IsGenericMethodDefinition
                                              && m.GetParameters().Length == 1
                                              && m.GetParameters()[0].ParameterType == LambdaParameterType(typed))
                     ?? throw new NotSupportedException($"在 {state.Queryable.GetType().Name} 上未找到 GroupBy 重载。");

        state.Queryable = method.Invoke(state.Queryable, [typed])!;
    }

    /// <summary>追加 HAVING（GROUP BY 之后的过滤，谓词已由聚合改写器改写为实体表达式）。</summary>
    private static void ApplyHaving(SqlSugarQueryState state, LambdaExpression predicate)
    {
        var typed = TypedLambda(predicate, state.Aliases, 0, typeof(bool), convertBody: true);
        var method = state.Queryable.GetType()
                         .GetMethods()
                         .FirstOrDefault(m => m.Name == "Having"
                                              && !m.IsGenericMethodDefinition
                                              && m.GetParameters().Length == 1
                                              && m.GetParameters()[0].ParameterType == LambdaParameterType(typed))
                     ?? throw new NotSupportedException($"在 {state.Queryable.GetType().Name} 上未找到 Having 重载。");

        state.Queryable = method.Invoke(state.Queryable, [typed])!;
    }

    /// <summary>追加一个 JOIN（SelectMany 展开 / Queryable.Join）：ON 条件由别名参数构建。</summary>
    private static void ApplyJoin(SqlSugarQueryState state, SqlSugarJoinDefinition definition)
    {
        var parentIndex = definition.ParentAliasIndex >= 0 ? definition.ParentAliasIndex : state.Aliases.Count - 1;
        var parent = state.Aliases[parentIndex];
        var child = Expression.Parameter(definition.JoinType, $"t{state.Aliases.Count}");
        var parameters = state.Aliases.Append(child).ToArray();

        // 多列（复合）键：逐个键对拼 AND；否则退回单列键。
        var keyPairs = definition.KeyPairs is { Count: > 0 } pairs
            ? pairs.Select(pair => (Parent: pair.ParentProperty, Child: pair.ChildProperty)).ToList()
            : [(Parent: definition.ParentKeyProperty, Child: definition.ChildKeyProperty)];
        Expression? condition = null;
        foreach (var (parentKeyProperty, childKeyProperty) in keyPairs)
        {
            // 可空外键（如 int? 外键 = int 主键）需把两侧提升到同一可空类型，否则 Expression.Equal 会拒绝。
            Expression parentKey = Expression.Property(parent, parentKeyProperty);
            Expression childKey = Expression.Property(child, childKeyProperty);
            if (parentKey.Type != childKey.Type)
            {
                var underlying = Nullable.GetUnderlyingType(parentKey.Type) ?? Nullable.GetUnderlyingType(childKey.Type) ?? parentKey.Type;
                var target = typeof(Nullable<>).MakeGenericType(underlying);
                parentKey = Expression.Convert(parentKey, target);
                childKey = Expression.Convert(childKey, target);
            }

            var equality = Expression.Equal(parentKey, childKey);
            condition = condition is null ? equality : Expression.AndAlso(condition, equality);
        }

        // 内侧谓词必须并入 ON：放 WHERE 会把 LEFT JOIN 退化成 INNER JOIN。
        foreach (var innerPredicate in definition.InnerPredicates)
        {
            var rebound = new ParameterRebinder([innerPredicate.Parameters[0]], [child]).Visit(innerPredicate.Body)!;
            rebound = EfPropertyRewriter.Rewrite(rebound);
            rebound = SqlSugarExpressionEvaluator.Evaluate(rebound, child);
            // ON 谓词同样要做“布尔谓词改写”：子表全局过滤器（软删 `!IsDeleted`）否则生成 `NOT <bit列>`，SQL Server 非法。
            rebound = SqlSugarBooleanNotRewriter.Rewrite(rebound);
            condition = Expression.AndAlso(condition!, rebound);
        }

        condition = Expression.Lambda(condition!, parameters);

        var methodName = definition.Kind == SqlSugarJoinKind.Left ? "LeftJoin" : "InnerJoin";
        var method = state.Queryable.GetType()
                         .GetMethods()
                         .FirstOrDefault(m => m.Name == methodName
                                              && m.IsGenericMethodDefinition
                                              && m.GetGenericArguments().Length == 1
                                              && m.GetParameters().Length == 1
                                              && GetLambdaArity(m.GetParameters()[0].ParameterType) == parameters.Length + 1)
                     ?? throw new NotSupportedException($"在 {state.Queryable.GetType().Name} 上未找到参数个数为 {parameters.Length} 的 {methodName}<T> 重载。");

        state.Queryable = method.MakeGenericMethod(definition.JoinType).Invoke(state.Queryable, [condition])!;
        state.Aliases.Add(child);
        state.ElementType = definition.JoinType;
    }

    /// <summary>JOIN 链未应用用户投影时，投影最后一个别名，使结果元素类型正确。</summary>
    private static void EnsureProjection(SqlSugarQueryState state)
    {
        if (state.Projected || state.Aliases.Count == 1)
        {
            return;
        }

        var parameters = state.Aliases.Select(alias => Expression.Parameter(alias.Type, alias.Name)).ToArray();
        var resultAlias = parameters[Math.Min(state.ResultAliasIndex, parameters.Length - 1)];
        var lambda = Expression.Lambda(
            Expression.GetDelegateType([.. parameters.Select(parameter => parameter.Type), state.ElementType]),
            resultAlias,
            parameters);

        var method = FindTypedLambdaMethod(state.Queryable.GetType(), "Select", parameters.Length)
            .MakeGenericMethod(state.ElementType);

        state.Queryable = method.Invoke(state.Queryable, [lambda])!;
        state.CollapseAliases(state.ElementType, projected: true);
    }

    /// <summary>取 <c>Expression&lt;Func&lt;...,TResult&gt;&gt;</c> 的 lambda 参数个数（委托参数数）。</summary>
    private static int GetLambdaArity(Type parameterType)
    {
        var delegateType = parameterType.IsGenericType
                           && parameterType.GetGenericTypeDefinition() == typeof(Expression<>)
            ? parameterType.GetGenericArguments()[0]
            : null;

        return delegateType is not null && delegateType.IsGenericType
            ? delegateType.GetGenericArguments().Length
            : 0;
    }

    private static object CreateRoot(SqlSugarClient client, Type elementType)
    {
        var method = typeof(SqlSugarClient)
            .GetMethods()
            .FirstOrDefault(m => m.Name == nameof(SqlSugarClient.Queryable)
                                 && m.IsGenericMethodDefinition
                                 && m.GetGenericArguments().Length == 1
                                 && m.GetParameters().Length == 0)
            ?? throw new NotSupportedException("SqlSugarClient 上未找到 Queryable<T>() 方法。");

        return method.MakeGenericMethod(elementType).Invoke(client, null)!;
    }

    /// <summary>是否为集合运算（<c>Union</c>/<c>Concat</c>）。</summary>
    private static bool IsSetOperation(Expression expression)
        => expression is MethodCallExpression call
           && call.Method.DeclaringType == typeof(Queryable)
           && call.Method.Name is "Union" or "Concat";

    /// <summary>
    /// 顶层为 <c>Union</c>/<c>Concat</c> 时，记录各操作数（分别构建后合并）。
    /// 暂不支持链式（左侧仍是集合运算）与“集合运算后再套步骤”；不支持时返回 false，由调用方走普通管线。
    /// </summary>
    private static bool TryUseSetOperationPushdown(Expression expression, SqlSugarQueryPlan plan)
    {
        // 沿查询链（arg0）找到最外层的集合运算节点；其**上方**可能还有步骤（如 .Where/.OrderBy）。
        var node = expression;
        while (node is MethodCallExpression chainCall && chainCall.Arguments.Count > 0)
        {
            if (IsSetOperation(chainCall))
            {
                break;
            }

            node = chainCall.Arguments[0];
        }

        if (node is not MethodCallExpression setOp || !IsSetOperation(setOp))
        {
            return false;
        }

        plan.ElementType = setOp.Method.GetGenericArguments()[0];
        var setOperation = new SqlSugarSetOperationPlan { Method = setOp.Method.Name };

        // 展平链式集合运算（Union(Union(a,b),c) → [a,b,c]）；混用 Union/Concat 暂不支持。
        if (!FlattenSetOperands(setOp.Arguments[0], setOp.Method.Name, setOperation.Operands)
            || !FlattenSetOperands(setOp.Arguments[1], setOp.Method.Name, setOperation.Operands))
        {
            return false;
        }

        plan.SetOperation = setOperation;

        // 集合运算**上方**的步骤：Walk 到集合运算节点为止（SqlSugar 会包成 SELECT * FROM (...) unionTable）。
        if (!ReferenceEquals(setOp, expression))
        {
            var steps = new List<SqlSugarQueryStep>();
            Walk(expression, plan, steps, setOp);
            steps.Reverse();
            plan.Steps.AddRange(steps);
        }

        return true;
    }

    /// <summary>翻转排序方向（供 <c>Reverse</c> 使用）；非排序方法返回 null。</summary>
    private static string? FlipOrdering(string method) => method switch
    {
        "OrderBy" => "OrderByDescending",
        "OrderByDescending" => "OrderBy",
        "ThenBy" => "ThenByDescending",
        "ThenByDescending" => "ThenBy",
        _ => null,
    };

    /// <summary>展平链式集合运算的操作数（同一运算符）；混用 <c>Union</c>/<c>Concat</c> 返回 false。</summary>
    private static bool FlattenSetOperands(Expression operand, string method, List<Expression> operands)
    {
        if (operand is MethodCallExpression call && IsSetOperation(call))
        {
            return call.Method.Name == method
                   && FlattenSetOperands(call.Arguments[0], method, operands)
                   && FlattenSetOperands(call.Arguments[1], method, operands);
        }

        operands.Add(operand);
        return true;
    }

    /// <summary>把各操作数合并为一条集合运算查询（<c>Union</c> → 去重；<c>Concat</c> → <c>UnionAll</c>）。</summary>
    private static object CombineSetOperation(SqlSugarClient client, string method, List<object> operands, Type elementType)
    {
        var sugarMethod = typeof(SqlSugarClient)
            .GetMethods()
            .FirstOrDefault(m => m.Name == (method == "Concat" ? "UnionAll" : "Union")
                                 && m.IsGenericMethodDefinition
                                 && m.GetGenericArguments().Length == 1
                                 && m.GetParameters().Length == 1
                                 && m.GetParameters()[0].ParameterType.IsArray)
            ?? throw new NotSupportedException($"SqlSugarClient 上未找到集合运算方法（{method}）。");

        sugarMethod = sugarMethod.MakeGenericMethod(elementType);
        var arrayType = sugarMethod.GetParameters()[0].ParameterType;
        var array = Array.CreateInstance(arrayType.GetElementType()!, operands.Count);
        for (var i = 0; i < operands.Count; i++)
        {
            array.SetValue(operands[i], i);
        }

        return sugarMethod.Invoke(client, [array])!;
    }

    /// <summary>
    /// 顶层查询根为 <c>FromSql</c>（<see cref="FromSqlQueryRootExpression" />）时，记录原始 SQL 与参数，
    /// 并整链客户端求值（源从原始 SQL 物化）。
    /// </summary>
    private static bool TryBuildFromSqlPlan(Expression expression, DbContext context, SqlSugarQueryPlan plan)
    {
        if (FindEntityRoot(expression) is not FromSqlQueryRootExpression fromSql)
        {
            return false;
        }

        plan.ElementType = fromSql.EntityType.ClrType;
        plan.FromSql = new SqlSugarFromSqlPlan { Sql = fromSql.Sql, Argument = fromSql.Argument };
        plan.ClientSideSource = fromSql;
        plan.ClientSideTail = expression;
        plan.ImplicitIncludePaths.AddRange(SqlSugarClientSideEvaluator.CollectImplicitIncludes(expression, context));
        return true;
    }

    /// <summary>从原始 SQL（FromSql）物化源行。</summary>
    private static IList MaterializeFromSql(SqlSugarClient client, Type elementType, SqlSugarFromSqlPlan fromSql)
    {
        var values = fromSql.EvaluateArguments();
        var sql = fromSql.Sql;
        var parameters = new SugarParameter[values.Length];
        for (var index = 0; index < values.Length; index++)
        {
            sql = sql.Replace("{" + index + "}", $"@p{index}");
            parameters[index] = new SugarParameter($"@p{index}", values[index] ?? DBNull.Value);
        }

        var method = typeof(IAdo)
            .GetMethods()
            .FirstOrDefault(m => m.Name == nameof(IAdo.SqlQuery)
                                 && m.IsGenericMethodDefinition
                                 && m.GetGenericArguments().Length == 1
                                 && m.GetParameters().Length == 2
                                 && m.GetParameters()[1].ParameterType == typeof(SugarParameter[]))
            ?? throw new NotSupportedException("SqlSugar IAdo 上未找到 SqlQuery<T>(string, SugarParameter[]) 方法。");

        return (IList)method.MakeGenericMethod(elementType).Invoke(client.Ado, [sql, parameters])!;
    }

    private static void ApplyStep(SqlSugarQueryState state, SqlSugarQueryStep step)
    {
        // 谓词里的实体子查询（Any）重写为 SqlSugar 的 SqlFunc.Subqueryable<T>()（EXISTS）。
        if (step.Lambda is not null && state.Context is not null)
        {
            step = step with { Lambda = SqlSugarSubqueryRewriter.Rewrite(step.Lambda, state.Context) };
        }

        // SqlSugar 无法在非实体（投影结果）上解析列表达式，会生成坏 SQL，因此直接报错。
        if (state.Projected && step.Method is "Where" or "OrderBy" or "OrderByDescending" or "ThenBy" or "ThenByDescending")
        {
            throw new NotSupportedException(
                $"SqlSugar Provider 暂不支持在 Select 投影之后再做 {step.Method}（SqlSugar 无法解析非实体查询的列表达式）。");
        }

        var queryableType = state.Queryable.GetType();
        var aliasIndex = Math.Min(step.AliasIndex, state.Aliases.Count - 1);

        switch (step.Method)
        {
            case "Where":
                {
                    var typed = TypedLambda(step.Lambda!, state.Aliases, aliasIndex, typeof(bool), convertBody: true, step.ReferenceAliases, step.CapturedAliases, step.EntityAliases, state.Context?.Model);
                    var method = FindWhereMethod(queryableType, LambdaParameterType(typed));
                    state.Queryable = method.Invoke(state.Queryable, [typed])!;
                    return;
                }

            case "OrderBy":
            case "ThenBy":
                {
                    var typed = TypedLambda(step.Lambda!, state.Aliases, aliasIndex, typeof(object), convertBody: true, step.ReferenceAliases, step.CapturedAliases, step.EntityAliases, state.Context?.Model);
                    var method = queryableType.GetMethods().First(m => m.Name == "OrderBy"
                                                                       && !m.IsGenericMethodDefinition
                                                                       && m.GetParameters().Length == 2
                                                                       && m.GetParameters()[1].ParameterType == typeof(OrderByType)
                                                                       && m.GetParameters()[0].ParameterType == LambdaParameterType(typed));
                    state.Queryable = method.Invoke(state.Queryable, [typed, OrderByType.Asc])!;
                    return;
                }

            case "OrderByDescending":
            case "ThenByDescending":
                {
                    var typed = TypedLambda(step.Lambda!, state.Aliases, aliasIndex, typeof(object), convertBody: true, step.ReferenceAliases, step.CapturedAliases, step.EntityAliases, state.Context?.Model);
                    var method = queryableType.GetMethods().First(m => m.Name == "OrderByDescending"
                                                                       && m.GetParameters().Length == 1
                                                                       && m.GetParameters()[0].ParameterType == LambdaParameterType(typed));
                    state.Queryable = method.Invoke(state.Queryable, [typed])!;
                    return;
                }

            case "Select":
                {
                    var resultType = step.Lambda!.ReturnType;
                    var typed = TypedLambda(step.Lambda, state.Aliases, aliasIndex, resultType, convertBody: false, step.ReferenceAliases, step.CapturedAliases, step.EntityAliases, state.Context?.Model);
                    var method = FindTypedLambdaMethod(queryableType, "Select", state.Aliases.Count).MakeGenericMethod(resultType);
                    state.Queryable = method.Invoke(state.Queryable, [typed])!;
                    state.CollapseAliases(resultType, projected: true);
                    return;
                }

            case "Skip":
                {
                    state.Queryable = FindMethod(queryableType, "Skip", typeof(int)).Invoke(state.Queryable, [Convert.ToInt32(step.Value)])!;
                    return;
                }

            case "Take":
                {
                    state.Queryable = FindMethod(queryableType, "Take", typeof(int)).Invoke(state.Queryable, [Convert.ToInt32(step.Value)])!;
                    return;
                }

            case "Distinct":
                {
                    state.Queryable = FindMethod(queryableType, "Distinct").Invoke(state.Queryable, null)!;
                    return;
                }

            default:
                throw new NotSupportedException($"SqlSugar Provider 暂不支持查询运算符 '{step.Method}'。");
        }
    }

    /// <summary>按 lambda 参数类型定位 Where 重载（JOIN 链下参数个数会增长）。</summary>
    private static MethodInfo FindWhereMethod(Type queryableType, Type predicateType)
        => queryableType.GetMethods().FirstOrDefault(m => m.Name == "Where"
                                                          && !m.IsGenericMethodDefinition
                                                          && m.GetParameters().Length == 1
                                                          && m.GetParameters()[0].ParameterType == predicateType)
           ?? throw new NotSupportedException($"在 {queryableType.Name} 上未找到 Where({predicateType.Name}) 重载。");

    private static LambdaExpression TypedLambda(LambdaExpression source, IReadOnlyList<ParameterExpression> aliases, int aliasIndex, Type returnType, bool convertBody, IReadOnlyDictionary<string, int>? referenceAliases = null, IReadOnlyDictionary<ParameterExpression, int>? capturedAliases = null, IReadOnlyDictionary<Type, int>? entityAliases = null, IModel? model = null)
    {
        var parameters = aliases.Select(alias => Expression.Parameter(alias.Type, alias.Name)).ToArray();
        var target = parameters[Math.Min(aliasIndex, parameters.Length - 1)];
        var body = source.Body;
        if (entityAliases is { Count: > 0 })
        {
            body = new EntityTypeAliasRewriter(parameters, entityAliases).Visit(body)!;
        }

        body = new ParameterRebinder([source.Parameters[0]], [target]).Visit(body)!;
        if (capturedAliases is { Count: > 0 })
        {
            // 投影“捕获”的外层参数（如 SelectMany(x => x.Nav.Select(r => new { r.A, x.B })) 的 x）映射到对应别名。
            body = new CapturedParameterRewriter(parameters, capturedAliases).Visit(body)!;
        }

        if (referenceAliases is { Count: > 0 })
        {
            // 把参数.Role 形式的引用导航访问替换为其 JOIN 别名参数（下推为 JOIN）。
            body = new ReferenceNavigationRewriter(target, parameters, referenceAliases).Visit(body)!;
        }

        if (model is not null)
        {
            // 实体与 null 的比较（如 `b != null`）改写为主键判空（`b.Key IS (NOT) NULL`）——SqlSugar 会把前者折叠成常量。
            body = new EntityNullComparisonRewriter(parameters, model).Visit(body)!;
        }

        body = EfPropertyRewriter.Rewrite(body);
        body = SqlSugarFunctionRewriter.Rewrite(body);
        body = SqlSugarExpressionEvaluator.Evaluate(body, parameters);

        if (model is not null && returnType == typeof(bool))
        {
            // !布尔成员 → 布尔成员 = false：SQL Server 没有布尔类型，NOT <bit列> 非法（软删过滤器 !o.IsDeleted 正好命中）。
            body = SqlSugarBooleanNotRewriter.Rewrite(body);

            // 谓词里与“带值转换器的属性”比较的常量要先转成 provider 值（枚举→字符串、DateTime→UTC），
            // 否则 SqlSugar 会按值的运行时类型定型参数，PostgreSQL 报 42883。须在常量折叠之后执行。
            body = SqlSugarValueConversionRewriter.Rewrite(body, parameters, model);
        }

        var delegateType = Expression.GetDelegateType([.. parameters.Select(parameter => parameter.Type), returnType]);
        var typedBody = convertBody && body.Type != returnType
            ? Expression.Convert(body, returnType)
            : body;

        return Expression.Lambda(delegateType, typedBody, parameters);
    }

    /// <summary>把被投影捕获的外层参数替换为对应别名参数。</summary>
    private sealed class CapturedParameterRewriter(
        IReadOnlyList<ParameterExpression> parameters,
        IReadOnlyDictionary<ParameterExpression, int> capturedAliases) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node)
            => capturedAliases.TryGetValue(node, out var index) && index >= 0 && index < parameters.Count
                ? parameters[index]
                : base.VisitParameter(node);
    }

    /// <summary>把“类型命中”的成员链替换为对应别名参数（LEFT JOIN 透明标识符）。</summary>
    /// <summary>
    /// 把 <c>实体别名 ==/!= null</c> 改写为主键判空（<c>b.Key IS (NOT) NULL</c>）。
    /// 须在别名替换（透明标识符/参数重绑）**之后**执行，此时实体参已是指定别名。
    /// 原因：SqlSugar 会把实体与 null 的比较折叠成常量（实测 `WHERE (@Const0)`，导致静默丢行）。
    /// </summary>
    private sealed class EntityNullComparisonRewriter(
        IReadOnlyList<ParameterExpression> parameters,
        IModel model) : ExpressionVisitor
    {
        protected override Expression VisitBinary(BinaryExpression node)
        {
            if (node.NodeType is ExpressionType.Equal or ExpressionType.NotEqual)
            {
                Expression? operand = IsNullConstant(node.Right) ? node.Left : IsNullConstant(node.Left) ? node.Right : null;
                operand = operand is UnaryExpression { NodeType: ExpressionType.Convert } unary ? unary.Operand : operand;
                if (operand is ParameterExpression parameter
                    && parameters.Contains(parameter)
                    && model.FindEntityType(parameter.Type)?.FindPrimaryKey()?.Properties is { Count: 1 } keyProperties
                    && keyProperties[0].PropertyInfo is { } keyProperty)
                {
                    var keyAccess = Expression.MakeMemberAccess(parameter, keyProperty);
                    var comparisonType = keyAccess.Type.IsValueType
                        ? typeof(Nullable<>).MakeGenericType(keyAccess.Type)
                        : keyAccess.Type;
                    Expression keyOperand = keyAccess.Type == comparisonType
                        ? keyAccess
                        : Expression.Convert(keyAccess, comparisonType);
                    return Expression.MakeBinary(node.NodeType, keyOperand, Expression.Constant(null, comparisonType));
                }
            }

            return base.VisitBinary(node);
        }

        private static bool IsNullConstant(Expression expression)
            => expression is ConstantExpression { Value: null };
    }

    private sealed class EntityTypeAliasRewriter(
        IReadOnlyList<ParameterExpression> parameters,
        IReadOnlyDictionary<Type, int> entityAliases) : ExpressionVisitor
    {
        protected override Expression VisitMember(MemberExpression node)
            => entityAliases.TryGetValue(node.Type, out var index) && index >= 0 && index < parameters.Count
                ? parameters[index]
                : base.VisitMember(node);
    }

    /// <summary>把 <c>别名参数.导航属性</c> 替换为对应 JOIN 别名参数。</summary>
    private sealed class ReferenceNavigationRewriter(
        ParameterExpression target,
        IReadOnlyList<ParameterExpression> parameters,
        IReadOnlyDictionary<string, int> referenceAliases) : ExpressionVisitor
    {
        protected override Expression VisitMember(MemberExpression node)
        {
            if (node.Expression == target
                && referenceAliases.TryGetValue(node.Member.Name, out var aliasIndex)
                && aliasIndex >= 0
                && aliasIndex < parameters.Count)
            {
                return parameters[aliasIndex];
            }

            return base.VisitMember(node);
        }
    }

    private static Type LambdaParameterType(LambdaExpression lambda) => typeof(Expression<>).MakeGenericType(lambda.Type);

    /// <summary>定位 SqlSugar 上形如 <c>Name&lt;TResult&gt;(Expression&lt;Func&lt;...&gt;&gt;)</c> 的泛型方法（按 lambda 参数个数匹配，兼容 JOIN 链）。</summary>
    private static MethodInfo FindTypedLambdaMethod(Type queryableType, string name, int aliasCount)
    {
        var method = queryableType
            .GetMethods()
            .Where(m => m.Name == name && m.IsGenericMethodDefinition && m.GetGenericArguments().Length == 1 && m.GetParameters().Length == 1)
            .FirstOrDefault(m => GetLambdaArity(m.GetParameters()[0].ParameterType) == aliasCount + 1);

        return method ?? throw new NotSupportedException($"在 {queryableType} 上未找到 {name}<TResult>() 重载（lambda 参数个数 {aliasCount + 1}）。");
    }

    private static MethodInfo FindMethod(Type queryableType, string name, params Type[] parameterTypes)
    {
        var method = queryableType
            .GetMethods()
            .FirstOrDefault(m => m.Name == name
                                 && m.GetParameters().Length == parameterTypes.Length
                                 && m.GetParameters().Select(p => p.ParameterType).SequenceEqual(parameterTypes));

        if (method is null)
        {
            var available = string.Join("; ", queryableType
                .GetMethods()
                .Where(m => m.Name == name)
                .Select(m => $"{m.Name}({string.Join(", ", m.GetParameters().Select(p => p.ParameterType.ToString()))})"));

            throw new NotSupportedException(
                $"在 {queryableType} 上未找到 {name}({string.Join(", ", parameterTypes.Select(t => t.ToString()))})。可用重载：{available}");
        }

        return method;
    }

    #endregion

    #region 终止运算符

    private static object? InvokeTerminal(SqlSugarQueryState state, SqlSugarQueryTerminal? terminal)
    {
        var queryableType = typeof(ISugarQueryable<>).MakeGenericType(state.ElementType);

        if (terminal is not null && terminal.Lambda is not null && PredicateTerminals.Contains(terminal.Method))
        {
            ApplyStep(state, new SqlSugarQueryStep("Where", terminal.Lambda, null) { AliasIndex = state.Aliases.Count - 1 });
        }

        switch (terminal?.Method)
        {
            case null:
                EnsureProjection(state);
                return Invoke(queryableType, state.Queryable, "ToList");
            case "First" or "FirstOrDefault":
                EnsureProjection(state);
                return First(Invoke(queryableType, state.Queryable, "First"), terminal.Method);
            case "Single" or "SingleOrDefault":
                EnsureProjection(state);
                return First(Invoke(queryableType, state.Queryable, "Single"), terminal.Method);
            case "Count":
                EnsureProjection(state);
                return Invoke(queryableType, state.Queryable, "Count");
            case "LongCount":
                EnsureProjection(state);
                return Convert.ToInt64(Invoke(queryableType, state.Queryable, "Count"));
            case "Any":
                EnsureProjection(state);
                return Invoke(queryableType, state.Queryable, "Any");
            case "All":
                ApplyStep(state, new SqlSugarQueryStep("Where", NegateLambda(terminal.Lambda!), null) { AliasIndex = state.Aliases.Count - 1 });
                EnsureProjection(state);
                return !(bool)Invoke(queryableType, state.Queryable, "Any")!;
            case "ElementAt" or "ElementAtOrDefault":
                EnsureProjection(state);
                return ElementAt(state, queryableType, terminal);
            case "Contains":
                if (TryPushDownContains(state, terminal.Value, queryableType) is { } pushedContains)
                {
                    return pushedContains;
                }

                EnsureProjection(state);
                return ContainsItem(state, (IEnumerable)Invoke(queryableType, state.Queryable, "ToList")!, terminal.Value);
            case "Last" or "LastOrDefault":
                EnsureProjection(state);
                return LastItem((IEnumerable)Invoke(queryableType, state.Queryable, "ToList")!, terminal.Method);
            case "Sum" or "Min" or "Max" or "Average":
                EnsureProjection(state);
                return InvokeAggregate(state, queryableType, terminal);
            default:
                throw new NotSupportedException($"SqlSugar Provider 暂不支持终止运算符 '{terminal.Method}'。");
        }
    }

    private static async Task<object?> InvokeTerminalAsync(SqlSugarQueryState state, SqlSugarQueryTerminal? terminal, CancellationToken cancellationToken)
    {
        var queryableType = typeof(ISugarQueryable<>).MakeGenericType(state.ElementType);

        if (terminal is not null && terminal.Lambda is not null && PredicateTerminals.Contains(terminal.Method))
        {
            ApplyStep(state, new SqlSugarQueryStep("Where", terminal.Lambda, null) { AliasIndex = state.Aliases.Count - 1 });
        }

        switch (terminal?.Method)
        {
            case null:
                EnsureProjection(state);
                return await InvokeAsync(queryableType, state.Queryable, "ToListAsync", hasToken: true, cancellationToken).ConfigureAwait(false);
            case "First" or "FirstOrDefault":
                EnsureProjection(state);
                return First(await InvokeAsync(queryableType, state.Queryable, "FirstAsync", hasToken: true, cancellationToken).ConfigureAwait(false), terminal.Method);
            case "Single" or "SingleOrDefault":
                EnsureProjection(state);
                return First(await InvokeAsync(queryableType, state.Queryable, "SingleAsync", hasToken: false, cancellationToken).ConfigureAwait(false), terminal.Method);
            case "Count":
                EnsureProjection(state);
                return await InvokeAsync(queryableType, state.Queryable, "CountAsync", hasToken: true, cancellationToken).ConfigureAwait(false);
            case "LongCount":
                EnsureProjection(state);
                return Convert.ToInt64(await InvokeAsync(queryableType, state.Queryable, "CountAsync", hasToken: true, cancellationToken).ConfigureAwait(false));
            case "Any":
                EnsureProjection(state);
                return await InvokeAsync(queryableType, state.Queryable, "AnyAsync", hasToken: true, cancellationToken).ConfigureAwait(false);
            case "All":
                ApplyStep(state, new SqlSugarQueryStep("Where", NegateLambda(terminal.Lambda!), null) { AliasIndex = state.Aliases.Count - 1 });
                EnsureProjection(state);
                return !(bool)(await InvokeAsync(queryableType, state.Queryable, "AnyAsync", hasToken: true, cancellationToken).ConfigureAwait(false))!;
            case "ElementAt" or "ElementAtOrDefault":
                {
                    ElementAtPage(state, Convert.ToInt32(terminal.Value));
                    var value = await InvokeAsync(queryableType, state.Queryable, "FirstAsync", hasToken: false, cancellationToken).ConfigureAwait(false);
                    return terminal.Method == "ElementAt" ? First(value, "First") : value;
                }

            case "Contains":
                {
                    if (await TryPushDownContainsAsync(state, terminal.Value, queryableType, cancellationToken).ConfigureAwait(false) is { } pushedContains)
                    {
                        return pushedContains;
                    }

                    EnsureProjection(state);
                    var rows = (IEnumerable)(await InvokeAsync(queryableType, state.Queryable, "ToListAsync", hasToken: true, cancellationToken).ConfigureAwait(false))!;
                    return ContainsItem(state, rows, terminal.Value);
                }

            case "Last" or "LastOrDefault":
                EnsureProjection(state);
                {
                    var rows = (IEnumerable)(await InvokeAsync(queryableType, state.Queryable, "ToListAsync", hasToken: true, cancellationToken).ConfigureAwait(false))!;
                    return LastItem(rows, terminal.Method);
                }

            case "Sum" or "Min" or "Max" or "Average":
                EnsureProjection(state);
                return await InvokeAggregateAsync(state, queryableType, terminal).ConfigureAwait(false);
            default:
                throw new NotSupportedException($"SqlSugar Provider 暂不支持终止运算符 '{terminal.Method}'。");
        }
    }

    #region 终止符辅助

    /// <summary>
    /// 尝试构造 <c>Contains(实体)</c> 的主键谓词（<c>x =&gt; x.K1 == v1 &amp;&amp; ...</c>）。
    /// 不可下推（标量投影 / 无主键 / 投影之后）时返回 false，由调用方回退客户端求值。
    /// </summary>
    private static bool TryBuildContainsPredicate(SqlSugarQueryState state, object? item, out LambdaExpression? predicate)
    {
        predicate = null;
        if (item is null || state.Projected || state.Context is null || !state.ElementType.IsInstanceOfType(item))
        {
            return false;
        }

        var key = state.Context.Model.FindEntityType(state.ElementType)?.FindPrimaryKey();
        if (key is null || key.Properties.Count == 0)
        {
            return false;
        }

        var parameter = Expression.Parameter(state.ElementType, "x");
        Expression? body = null;
        foreach (var property in key.Properties)
        {
            if (property.PropertyInfo is null)
            {
                return false;
            }

            var member = Expression.Property(parameter, property.PropertyInfo);
            var value = Expression.Constant(property.PropertyInfo.GetValue(item), member.Type);
            var equality = Expression.Equal(member, value);
            body = body is null ? equality : Expression.AndAlso(body, equality);
        }

        if (body is null)
        {
            return false;
        }

        predicate = Expression.Lambda(body, parameter);
        return true;
    }

    /// <summary>尝试把 <c>Contains(实体)</c> 下推为 SQL（按主键 <c>WHERE</c> + <c>Any</c>）；不可下推时返回 null。</summary>
    private static bool? TryPushDownContains(SqlSugarQueryState state, object? item, Type queryableType)
    {
        if (!TryBuildContainsPredicate(state, item, out var predicate))
        {
            return null;
        }

        ApplyStep(state, new SqlSugarQueryStep("Where", predicate, null) { AliasIndex = state.Aliases.Count - 1 });
        EnsureProjection(state);
        return (bool)Invoke(queryableType, state.Queryable, "Any")!;
    }

    /// <summary>异步版：尝试把 <c>Contains(实体)</c> 下推为 SQL；不可下推时返回 null。</summary>
    private static async Task<bool?> TryPushDownContainsAsync(SqlSugarQueryState state, object? item, Type queryableType, CancellationToken cancellationToken)
    {
        if (!TryBuildContainsPredicate(state, item, out var predicate))
        {
            return null;
        }

        ApplyStep(state, new SqlSugarQueryStep("Where", predicate, null) { AliasIndex = state.Aliases.Count - 1 });
        EnsureProjection(state);
        return (bool)(await InvokeAsync(queryableType, state.Queryable, "AnyAsync", hasToken: true, cancellationToken).ConfigureAwait(false))!;
    }

    /// <summary>
    /// 终结算子 <c>Contains(item)</c>：取回行后判断是否包含该项。
    /// 对齐 EF：元素是**实体**时按**主键**比较（而非引用相等）；标量/字符串那类用默认相等性。
    /// </summary>
    /// <summary>
    /// 终结算子 <c>Last/LastOrDefault</c>：取回行后取最后一条（保留 SQL 的 ORDER BY 顺序）。
    /// <c>Last</c> 在空序列上抛（与 EF 一致）；<c>LastOrDefault</c> 返回 null。
    /// </summary>
    private static object? LastItem(IEnumerable rows, string methodName)
    {
        var items = rows.Cast<object?>().ToList();
        if (items.Count > 0)
        {
            return items[^1];
        }

        if (methodName == "Last")
        {
            throw new InvalidOperationException("Sequence contains no elements.");
        }

        return null;
    }

    private static bool ContainsItem(SqlSugarQueryState state, IEnumerable rows, object? item)
    {
        if (item is null)
        {
            return rows.Cast<object?>().Any(row => row is null);
        }

        var key = state.Context?.Model.FindEntityType(item.GetType())?.FindPrimaryKey();
        var keyProperties = key?.Properties.Select(property => property.PropertyInfo).ToArray();
        if (keyProperties is null || keyProperties.Length == 0 || keyProperties.Any(property => property is null))
        {
            return rows.Cast<object>().Contains(item);
        }

        foreach (var row in rows)
        {
            if (row is null)
            {
                continue;
            }

            var match = true;
            foreach (var property in keyProperties)
            {
                if (!Equals(property!.GetValue(row), property.GetValue(item)))
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>跳过若干行、取 1 行（ElementAt 用）。</summary>
    private static void ElementAtPage(SqlSugarQueryState state, int index)
    {
        ApplyStep(state, new SqlSugarQueryStep("Skip", null, index));
        ApplyStep(state, new SqlSugarQueryStep("Take", null, 1));
    }

    private static object? ElementAt(SqlSugarQueryState state, Type queryableType, SqlSugarQueryTerminal terminal)
    {
        ElementAtPage(state, Convert.ToInt32(terminal.Value));
        var value = Invoke(queryableType, state.Queryable, "First");
        return terminal.Method == "ElementAt" ? First(value, "First") : value;
    }

    /// <summary>聚合：SqlSugar 的 Average 名为 <c>Avg</c>；无选择器时使用恒等选择器。</summary>
    private static object? InvokeAggregate(SqlSugarQueryState state, Type queryableType, SqlSugarQueryTerminal terminal)
    {
        var valueType = terminal.Lambda?.ReturnType ?? state.ElementType;
        var lambda = terminal.Lambda is null
            ? IdentityLambda(state.ElementType)
            : TypedLambda(terminal.Lambda, state.Aliases, state.Aliases.Count - 1, valueType, convertBody: false, model: state.Context?.Model);

        var method = FindTypedLambdaMethod(state.Queryable.GetType(), terminal.Method == "Average" ? "Avg" : terminal.Method, state.Aliases.Count);
        var value = method.MakeGenericMethod(valueType).Invoke(state.Queryable, [lambda]);
        return WidenAverage(terminal.Method, valueType, value);
    }

    private static async Task<object?> InvokeAggregateAsync(SqlSugarQueryState state, Type queryableType, SqlSugarQueryTerminal terminal)
    {
        var valueType = terminal.Lambda?.ReturnType ?? state.ElementType;
        var lambda = terminal.Lambda is null
            ? IdentityLambda(state.ElementType)
            : TypedLambda(terminal.Lambda, state.Aliases, state.Aliases.Count - 1, valueType, convertBody: false, model: state.Context?.Model);

        var sugarName = terminal.Method == "Average" ? "Avg" : terminal.Method;
        var method = FindTypedLambdaMethod(state.Queryable.GetType(), sugarName + "Async", state.Aliases.Count);
        var task = (Task)method.MakeGenericMethod(valueType).Invoke(state.Queryable, [lambda])!;
        await task.ConfigureAwait(false);

        var taskType = task.GetType();
        var value = taskType.IsGenericType ? taskType.GetProperty("Result")!.GetValue(task) : null;
        return WidenAverage(terminal.Method, valueType, value);
    }

    /// <summary>对齐 EF 语义：整型求平均返回 double。</summary>
    private static object? WidenAverage(string method, Type valueType, object? value)
        => method == "Average" && value is not null && IntegralTypes.Contains(valueType)
            ? Convert.ToDouble(value, CultureInfo.InvariantCulture)
            : value;

    private static readonly HashSet<Type> IntegralTypes =
    [
        typeof(int), typeof(long), typeof(short), typeof(byte),
        typeof(sbyte), typeof(uint), typeof(ulong), typeof(ushort)
    ];

    private static LambdaExpression NegateLambda(LambdaExpression predicate)
        => Expression.Lambda(predicate.Type, Expression.Not(predicate.Body), predicate.Parameters);

    private static LambdaExpression IdentityLambda(Type elementType)
    {
        var parameter = Expression.Parameter(elementType, "it");
        return Expression.Lambda(typeof(Func<,>).MakeGenericType(elementType, elementType), parameter, parameter);
    }

    #endregion

    private static object? First(object? value, string method)
        => value is null && method is "First" or "Single"
            ? throw new InvalidOperationException("序列不包含任何元素。")
            : value;

    private static object? Invoke(Type queryableType, object queryable, string name)
    {
        var method = FindMethod(queryableType, name);
        return method.Invoke(queryable, null);
    }

    private static async Task<object?> InvokeAsync(Type queryableType, object queryable, string name, bool hasToken, CancellationToken cancellationToken)
    {
        var method = hasToken
            ? FindMethod(queryableType, name, typeof(CancellationToken))
            : FindMethod(queryableType, name);

        var task = (Task)(hasToken ? method.Invoke(queryable, [cancellationToken])! : method.Invoke(queryable, null)!);
        await task.ConfigureAwait(false);
        var taskType = task.GetType();
        return taskType.IsGenericType ? taskType.GetProperty("Result")!.GetValue(task) : null;
    }

    #endregion
}
