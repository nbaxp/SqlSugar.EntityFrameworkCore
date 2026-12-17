using System.Linq.Expressions;
using System.Reflection;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;

using SqlSugar;

namespace SqlSugar.EntityFrameworkCore.Query.Internal;

/// <summary>
/// 把谓词里的**子查询**重写为 SqlSugar 的子查询 API。
/// </summary>
/// <remarks>
/// 背景：SqlSugar 的表达式解析器只把 <c>Any(...)</c> 当作内存集合的 Any（<c>DefaultDbMethod.ListAny</c>），
/// 遇到 <c>context.Set&lt;T&gt;().Any(e =&gt; e.X == outer.Y)</c> 这种子查询会直接抛
/// <c>NullReferenceException</c>。EF 的语义是翻译为 <c>EXISTS</c> 子查询，于是在这里把
/// <c>inner.Any(pred)</c> 重写成 SqlSugar 的
/// <c>SqlFunc.Subqueryable&lt;TInner&gt;().Where(内层过滤…).Where(pred).Any()</c>（即 EXISTS）；
/// <c>inner.All(pred)</c> 依语义改写为 <c>Not(inner.Any(x =&gt; !pred(x)))</c>（即 NOT EXISTS）；
/// <c>inner.Select(x =&gt; x.Prop).Contains(item)</c> 改写为 <c>Subqueryable&lt;TInner&gt;().Where(sub =&gt; sub.Prop == item).Any()</c>（同样是 EXISTS）。
/// 仅处理“源是实体查询”的 Any/All/Contains；内存集合的保持原样交给 SqlSugar。
/// </remarks>
internal static class SqlSugarSubqueryRewriter
{
    private static readonly MethodInfo SubqueryableMethod = typeof(SqlFunc).GetMethods()
        .Single(method => method.Name == nameof(SqlFunc.Subqueryable)
                          && method.IsGenericMethodDefinition
                          && method.GetParameters().Length == 0);

    internal static MethodInfo WhereMethodOf(Type innerType)
        => typeof(Subqueryable<>).MakeGenericType(innerType).GetMethods()
            .Single(method => method.Name == "Where"
                              && method.GetParameters().Length == 1
                              && method.GetParameters()[0].ParameterType == typeof(Func<,>).MakeGenericType(innerType, typeof(bool)));

    internal static MethodInfo AnyMethodOf(Type innerType)
        => typeof(Subqueryable<>).MakeGenericType(innerType).GetMethod("Any", Type.EmptyTypes)!;

    internal static MethodInfo CountMethodOf(Type innerType)
        => typeof(Subqueryable<>).MakeGenericType(innerType).GetMethod("Count", Type.EmptyTypes)!;

    internal static MethodInfo AsMethodOf(Type innerType)
        => typeof(Subqueryable<>).MakeGenericType(innerType).GetMethods()
            .Single(method => method.Name == "AS"
                              && method.GetParameters().Length == 1
                              && method.GetParameters()[0].ParameterType == typeof(string));

    /// <summary>
    /// 创建初始的 <c>SqlFunc.Subqueryable&lt;T&gt;()</c> 表达式；<paramref name="tableName" /> 非空时
    /// 追加 <c>AS(tableName)</c> 显式指定表名（绕开 <c>EntityNameService</c> 按 CLR 类型的全局缓存，
    /// 使同一实体类型在不同 DbContext 下可映射到不同物理表）。
    /// 表名为 null（如 TPH 派生类无独立表）时不追加 AS，保持原行为。
    /// </summary>
    internal static Expression CreateSubqueryRoot(Type innerType, string? tableName)
    {
        var root = Expression.Call(SubqueryableMethod.MakeGenericMethod(innerType));
        return tableName is null
            ? root
            : Expression.Call(root, AsMethodOf(innerType), Expression.Constant(tableName));
    }

    internal static Expression CreateSubquery(Type innerType, LambdaExpression predicate, string? tableName = null)
        => Expression.Call(
            CreateSubqueryRoot(innerType, tableName),
            WhereMethodOf(innerType),
            predicate);

    /// <summary>重写 lambda 里的实体子查询（<c>Any</c> / <c>All</c> / <c>Contains</c>）。</summary>
    public static LambdaExpression Rewrite(LambdaExpression lambda, DbContext? context)
        => context is null ? lambda : (LambdaExpression)new SubqueryVisitor(context).Visit(lambda)!;

    /// <summary>
    /// 把**集合导航**上的 <c>Any</c>（如 <c>u.UserRoles.Any(r =&gt; r.RoleId == 2)</c>）重写为实体子查询
    /// <c>SqlFunc.Subqueryable&lt;TInner&gt;().Where(sub =&gt; sub.Fk == u.Pk &amp;&amp; pred).Any()</c>（EXISTS，带外键关联）。
    /// 不可安全重写者原样返回（仍由调用方回退客户端求值）。
    /// </summary>
    public static LambdaExpression RewriteNavigationCollections(LambdaExpression lambda, DbContext? context)
        => context is null ? lambda : (LambdaExpression)new CollectionNavigationVisitor(context).Visit(lambda)!;

    /// <summary>把“集合导航.Any(谓词)”重写为带外键关联的实体子查询（EXISTS）。</summary>
    private sealed class CollectionNavigationVisitor(DbContext context) : ExpressionVisitor
    {
        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            // 注意：必须先尝试重写、再下探子节点。
            // 若先下探，内层“集合导航.Any”会先被重写成 Subqueryable，导致外层“内层再套子查询→回退”
            // 的闸门失效，产出双重嵌套 EXISTS（SqlSugar 无法正确限定别名，会生成错 SQL）。
            var rewritten = TryRewrite(node);
            return rewritten ?? base.VisitMethodCall(node)!;
        }

        private Expression? TryRewrite(MethodCallExpression node)
        {
            // 只处理静态的 Enumerable/Queryable.Any(源, 谓词)
            if (node.Method.Name != "Any" || node.Object is not null || node.Arguments.Count == 0)
            {
                return null;
            }

            // 源必须是直接挂在外层参数上的集合导航（x.Nav）
            if (node.Arguments[0] is not MemberExpression member
                || member.Expression is not ParameterExpression outerParameter
                || context.Model.FindEntityType(outerParameter.Type) is not { } outerEntityType
                || outerEntityType.FindNavigation(member.Member.Name) is not { IsCollection: true, IsOnDependent: false } navigation)
            {
                return null;
            }

            var innerEntityType = navigation.TargetEntityType;
            var innerType = innerEntityType.ClrType;

            // 内层实体带全局过滤器时不下推（避免漏过滤器），交回客户端兜底路径。
            if (SqlSugarQueryEngine.GetQueryFilters(innerEntityType).Any())
            {
                return null;
            }

            var foreignKey = navigation.ForeignKey;
            if (foreignKey.Properties.Count == 0 || foreignKey.Properties.Count != foreignKey.PrincipalKey.Properties.Count)
            {
                return null;
            }

            var sub = Expression.Parameter(innerType, "sub");
            Expression? correlation = null;
            for (var i = 0; i < foreignKey.Properties.Count; i++)
            {
                var foreignKeyProperty = foreignKey.Properties[i].PropertyInfo;
                var principalKeyProperty = foreignKey.PrincipalKey.Properties[i].PropertyInfo;
                if (foreignKeyProperty is null || principalKeyProperty is null)
                {
                    return null;
                }

                var equals = Expression.Equal(
                    Expression.Property(sub, foreignKeyProperty),
                    Expression.Property(outerParameter, principalKeyProperty));
                correlation = correlation is null ? equals : Expression.AndAlso(correlation, equals);
            }

            if (correlation is null)
            {
                return null;
            }

            var predicate = node.Arguments.Count > 1 ? UnwrapLambda(node.Arguments[1]) : null;
            var body = correlation;
            if (predicate is not null)
            {
                var rebound = new ParameterRebinder([predicate.Parameters[0]], [sub]).Visit(predicate.Body)!;
                // 内层谓词里的引用导航（如 sub.Role.Number == v）转成嵌套 EXISTS；不可处理的形状整体回退。
                var navRewriter = new InnerReferenceNavigationRewriter(context, sub);
                rebound = navRewriter.Visit(rebound)!;
                if (navRewriter.Failed)
                {
                    return null;
                }

                body = Expression.AndAlso(body, rebound);
            }

            var subquery = Expression.Call(
                CreateSubqueryRoot(innerType, SqlSugarModelMapping.ResolveTableName(innerEntityType)),
                WhereMethodOf(innerType),
                Expression.Lambda(body, sub));
            return Expression.Call(subquery, AnyMethodOf(innerType));
        }
    }

    private static LambdaExpression? UnwrapLambda(Expression expression)
        => expression switch
        {
            LambdaExpression lambda => lambda,
            UnaryExpression { NodeType: ExpressionType.Quote } quote => UnwrapLambda(quote.Operand),
            _ => null,
        };

    /// <summary>
    /// 把子查询谓词里的**引用导航**访问转成嵌套 EXISTS
    /// （如 <c>sub.Role.Number == v</c> → <c>Subqueryable&lt;Role&gt;().Where(n =&gt; n.Id == sub.RoleId &amp;&amp; n.Number == v).Any()</c>）。
    /// 遇到集合导航 / 多导航 / 多列或可选外键等形状置 <see cref="Failed" />，由调用方整体回退。
    /// </summary>
    private sealed class InnerReferenceNavigationRewriter(DbContext context, ParameterExpression inner) : ExpressionVisitor
    {
        public bool Failed { get; private set; }

        public override Expression? Visit(Expression? node)
        {
            if (node is null || Failed)
            {
                return node;
            }

            if (node is BinaryExpression
                {
                    NodeType: ExpressionType.Equal or ExpressionType.NotEqual
                    or ExpressionType.GreaterThan or ExpressionType.GreaterThanOrEqual
                    or ExpressionType.LessThan or ExpressionType.LessThanOrEqual,
                }
                || node is MethodCallExpression)
            {
                var wrapped = TryWrap(node);
                if (wrapped is not null)
                {
                    return wrapped;
                }

                if (Failed)
                {
                    return node;
                }
            }

            return base.Visit(node);
        }

        private Expression? TryWrap(Expression node)
        {
            var navigations = new List<(string Member, Microsoft.EntityFrameworkCore.Metadata.INavigation Navigation)>();
            var collector = new InnerNavigationCollector(context, inner, navigations);
            collector.Visit(node);
            if (collector.Unsupported)
            {
                Failed = true;
                return null;
            }

            if (navigations.Count == 0)
            {
                return null;
            }

            var members = navigations.Select(item => item.Member).Distinct().ToList();
            var navigation = navigations[0].Navigation;
            var foreignKey = navigation.ForeignKey;
            if (members.Count != 1
                || navigation.IsCollection
                || foreignKey.Properties.Count != 1
                || foreignKey.PrincipalKey.Properties.Count != 1
                || !foreignKey.IsRequired)
            {
                Failed = true;
                return null;
            }

            var foreignKeyProperty = foreignKey.Properties[0].PropertyInfo;
            var principalKeyProperty = foreignKey.PrincipalKey.Properties[0].PropertyInfo;
            if (foreignKeyProperty is null || principalKeyProperty is null)
            {
                Failed = true;
                return null;
            }

            var navigationType = navigation.TargetEntityType.ClrType;
            var navigationParameter = Expression.Parameter(navigationType, "nav");
            var body = new ReferenceNavigationReplacer(inner, members[0], navigationParameter).Visit(node)!;

            // IsOnDependent：外键在当前实体（inner）上；否则在导航目标上。
            var nestedCorrelation = navigation.IsOnDependent
                ? Expression.Equal(
                    Expression.Property(navigationParameter, principalKeyProperty),
                    Expression.Property(inner, foreignKeyProperty))
                : Expression.Equal(
                    Expression.Property(navigationParameter, foreignKeyProperty),
                    Expression.Property(inner, principalKeyProperty));
            var nested = Expression.Call(
                CreateSubqueryRoot(navigationType, SqlSugarModelMapping.ResolveTableName(navigation.TargetEntityType)),
                WhereMethodOf(navigationType),
                Expression.Lambda(Expression.AndAlso(nestedCorrelation, body), navigationParameter));
            return Expression.Call(nested, AnyMethodOf(navigationType));
        }
    }

    /// <summary>收集表达式里直接挂在内层参数上的导航访问；遇到子查询调用置为不支持。</summary>
    private sealed class InnerNavigationCollector(
        DbContext context,
        ParameterExpression inner,
        List<(string Member, Microsoft.EntityFrameworkCore.Metadata.INavigation Navigation)> navigations) : ExpressionVisitor
    {
        public bool Unsupported { get; private set; }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            // 谓词内部的 Any/All/Contains 子查询（嵌套集合导航）暂不支持。
            if (!Unsupported && node.Object is null && node.Method.Name is "Any" or "All" or "Contains")
            {
                Unsupported = true;
            }

            return base.VisitMethodCall(node);
        }

        protected override Expression VisitMember(MemberExpression node)
        {
            if (!Unsupported && node.Expression == inner)
            {
                var entityType = context.Model.FindEntityType(inner.Type);
                if (entityType?.FindNavigation(node.Member.Name) is { } navigation)
                {
                    navigations.Add((node.Member.Name, navigation));
                }
            }

            return base.VisitMember(node);
        }
    }

    /// <summary>把 <c>inner.Nav</c> 形式的成员访问替换为导航别名参数。</summary>
    private sealed class ReferenceNavigationReplacer(
        ParameterExpression inner,
        string navigationName,
        ParameterExpression replacement) : ExpressionVisitor
    {
        protected override Expression VisitMember(MemberExpression node)
            => node.Expression == inner && node.Member.Name == navigationName
                ? replacement
                : base.VisitMember(node);
    }

    private sealed class SubqueryVisitor(DbContext context) : ExpressionVisitor
    {
        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            var visited = (MethodCallExpression)base.VisitMethodCall(node)!;
            return TryRewrite(visited) ?? visited;
        }

        private Expression? TryRewrite(MethodCallExpression node)
        {
            var isAny = node.Method.Name == "Any";
            var isAll = node.Method.Name == "All";
            // 只接管静态的 Queryable.Contains(源, 项)；集合实例的 List.Contains 保持原样（已支持为 IN）。
            var isContains = node.Method.Name == "Contains" && node.Method.IsStatic && node.Arguments.Count == 2;
            if ((!isAny && !isAll && !isContains) || node.Arguments.Count == 0)
            {
                return null;
            }

            Expression source;
            Type innerType;
            LambdaExpression? predicate;

            if (isContains)
            {
                // 源必须是“实体查询”。若源只是内存集合（如 List.Contains）→ 不处理，交给 SqlSugar 的列表 Contains/IN。
                if (!TryFindEntityRootType(NormalizeSource(node.Arguments[0]), context, out var containsEntityType))
                {
                    return null;
                }

                // 仅支持“投影单个成员”的形状：inner.Select(x => x.Prop).Contains(item)
                //   ≡ EXISTS(SELECT 1 FROM inner WHERE inner.Prop = item)
                // 源可能是内联链、**常量**或闭包成员（如\n                // Expression.Constant(subQuery) / 捕获的 IQueryable）→ 先归一化再判定。
                var containsSource = NormalizeSource(node.Arguments[0]);
                if (Unwrap(containsSource) is not MethodCallExpression { Method.Name: "Select" } selectCall
                    || selectCall.Arguments.Count < 2
                    || UnwrapLambda(selectCall.Arguments[1]) is not { } selector
                    || selector.Body is not MemberExpression member
                    || member.Expression != selector.Parameters[0]
                    || member.Type != node.Arguments[1].Type)
                {
                    // 不支持的形状之前会原样交给 SqlSugar（报内部 NRE）；现改为明确报错以便定位。
                    throw new NotSupportedException(
                        $"SqlSugar Provider 暂不支持该 Contains(实体查询) 形状（源实体 {containsEntityType.Name}）："
                        + "目前仅支持 inner.Select(x => x.单个成员).Contains(item)。"
                        + "可改写为等价的 Any，例如 inner.Any(x => x.该成员 == item)。");
                }

                innerType = selector.Parameters[0].Type;
                predicate = Expression.Lambda(Expression.Equal(member, node.Arguments[1]), selector.Parameters[0]);
                source = NormalizeSource(selectCall.Arguments[0]);
            }
            else
            {
                // ① 源归一化：DbSet 在表达式树里可能是常量/闭包成员访问，
                //    需取其自身的 IQueryable.Expression（即 EntityQueryRootExpression）才能识别为“实体查询”。
                source = NormalizeSource(node.Arguments[0]);
                var queryableType = source.Type.GetInterfaces().Append(source.Type)
                    .FirstOrDefault(type => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IQueryable<>));
                if (queryableType is null)
                {
                    return null;
                }

                innerType = queryableType.GetGenericArguments()[0];
                predicate = node.Arguments.Count >= 2 ? UnwrapLambda(node.Arguments[1]) : null;
                if (isAll && (predicate is null || predicate.Body.Type != typeof(bool)))
                {
                    // All 必须有 bool 谓词才能按“取反的 Any”改写；否则保持原样。
                    return null;
                }
            }

            if (context.Model.FindEntityType(innerType) is not { } innerEntityType)
            {
                return null;
            }

            var chain = CollectChain(source);
            if (chain.Root is null)
            {
                return null;
            }

            Expression subquery = CreateSubqueryRoot(innerType, SqlSugarModelMapping.ResolveTableName(innerEntityType));
            var whereMethod = WhereMethodOf(innerType);

            foreach (var filter in chain.Filters)
            {
                subquery = Expression.Call(subquery, whereMethod, RebindToInner(filter, filter.Parameters[0]));
            }

            // 内层未 IgnoreQueryFilters → 追加内层实体的全局过滤器（与 EF 语义一致）
            if (!chain.IgnoreQueryFilters)
            {
                foreach (var queryFilter in SqlSugarQueryEngine.GetQueryFilters(innerEntityType))
                {
                    if (queryFilter.Expression is not { } filterExpression)
                    {
                        continue;
                    }

                    var rebound = SqlSugarQueryEngine.RebindContext(filterExpression, context);
                    var body = SqlSugarExpressionEvaluator.Evaluate(rebound.Body, rebound.Parameters[0]);
                    subquery = Expression.Call(
                        subquery,
                        whereMethod,
                        RebindToInner(Expression.Lambda(body, rebound.Parameters[0]), rebound.Parameters[0]));
                }
            }

            if (predicate is not null)
            {
                // All(pred) ≡ !Any(x => !pred)；Any/Contains 保持原谓词。
                var effective = isAll
                    ? Expression.Lambda(Expression.Not(predicate.Body), predicate.Parameters)
                    : predicate;
                subquery = Expression.Call(subquery, whereMethod, RebindToInner(effective, effective.Parameters[0]));
            }

            var anyCall = Expression.Call(subquery, AnyMethodOf(innerType));
            return isAll ? Expression.Not(anyCall) : anyCall;
        }

        /// <summary>把 lambda 的参数换成子查询自己的参数（同一实体类型的另一个实例），避免与外层参数混淆。</summary>
        private static LambdaExpression RebindToInner(LambdaExpression lambda, ParameterExpression parameter)
        {
            var replacement = Expression.Parameter(parameter.Type, "sub");
            var body = new ParameterRebinder([parameter], [replacement]).Visit(lambda.Body)!;
            return Expression.Lambda(body, replacement);
        }

        private static LambdaExpression? UnwrapLambda(Expression expression)
            => expression switch
            {
                LambdaExpression lambda => lambda,
                UnaryExpression { NodeType: ExpressionType.Quote } quote => UnwrapLambda(quote.Operand),
                _ => null,
            };

        /// <summary>在（已归一化的）表达式中找实体查询根类型；不是实体查询时返回 null。</summary>
        private static bool TryFindEntityRootType(Expression expression, DbContext context, out Type entityType)
        {
            entityType = null!;
            Type? found = null;
            var current = expression;
            while (current is MethodCallExpression call && call.Arguments.Count > 0)
            {
                if (call.Arguments[0] is EntityQueryRootExpression candidate)
                {
                    found = candidate.EntityType.ClrType;
                    break;
                }

                current = call.Arguments[0];
            }

            if (found is null && current is EntityQueryRootExpression single)
            {
                found = single.EntityType.ClrType;
            }

            if (found is null || context.Model.FindEntityType(found) is null)
            {
                return false;
            }

            entityType = found;
            return true;
        }

        /// <summary>收集内层查询链：过滤 lambda（原序）与是否 IgnoreQueryFilters；同时给出查询根。</summary>
        private static (List<LambdaExpression> Filters, bool IgnoreQueryFilters, Expression? Root) CollectChain(Expression source)
        {
            var filters = new List<LambdaExpression>();
            var ignore = false;
            Expression? current = NormalizeSource(source);
            while (current is MethodCallExpression call)
            {
                switch (call.Method.Name)
                {
                    case "Where" when call.Arguments.Count >= 2 && UnwrapLambda(call.Arguments[1]) is { } where:
                        filters.Add(where);
                        break;
                    case "IgnoreQueryFilters":
                        ignore = true;
                        break;
                }

                if (call.Arguments.Count == 0)
                {
                    current = null;
                    break;
                }

                current = Unwrap(call.Arguments[0]);
                if (current is not MethodCallExpression)
                {
                    current = NormalizeSource(current);
                }
            }

            filters.Reverse();
            return (filters, ignore, current as EntityQueryRootExpression);
        }

        /// <summary>把 DbSet（常量或闭包成员访问）归一为其自身的查询表达式（EntityQueryRootExpression）。</summary>
        private static Expression NormalizeSource(Expression expression)
        {
            switch (Unwrap(expression))
            {
                case ConstantExpression { Value: IQueryable { Expression: { } constantExpression } }:
                    return constantExpression;
                case MemberExpression member when member.Type.IsAssignableTo(typeof(IQueryable)):
                    return EvaluateToQueryExpression(member) ?? expression;
                case MethodCallExpression methodCall:
                    // 任何“求值为 IQueryable”的方法调用（典型：context.Set<TEntity>() 或已拼上 IgnoreQueryFilters() 的链）
                    return EvaluateToQueryExpression(methodCall) ?? expression;
            }

            return expression;
        }

        /// <summary>把表达式求值为 IQueryable 后取其自身的查询表达式（即 EntityQueryRootExpression 或其上的标记链）。</summary>
        private static Expression? EvaluateToQueryExpression(Expression expression)
        {
            try
            {
                return Expression.Lambda(expression).Compile().DynamicInvoke() is IQueryable { Expression: { } queryExpression }
                    ? queryExpression
                    : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>去掉 Convert/Quote 包装（DbSet 在表达式中常被包成 IQueryable/object）。</summary>
        private static Expression Unwrap(Expression expression)
            => expression switch
            {
                UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked or ExpressionType.Quote } unary => Unwrap(unary.Operand),
                _ => expression,
            };
    }
}
