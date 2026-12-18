using System.Collections;
using System.Linq.Expressions;
using System.Reflection;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

using SqlSugar;

namespace SqlSugar.EntityFrameworkCore.Query.Internal;

/// <summary>
/// <c>Include</c> / <c>ThenInclude</c> 的加载：按 include 路径逐层用 IN 批查子实体，
/// 再按外键分组挂载到父实体的导航属性。
/// 采用“批查 + 分组挂载”而非 SqlSugar 的一对多 Expression 重载
/// （参见 sandbox/OrmCompatibility 的 SugarNavigationMapper：自引用树下该重载会按属性名配错关联字段）。
/// </summary>
internal static class SqlSugarIncludeLoader
{
    private static readonly MethodInfo QueryableMethod = typeof(SqlSugarClient)
        .GetMethods()
        .First(m => m.Name == nameof(SqlSugarClient.Queryable)
                    && m.IsGenericMethodDefinition
                    && m.GetGenericArguments().Length == 1
                    && m.GetParameters().Length == 0);

    /// <summary>按路径顺序（前缀在前）加载并挂载导航属性。</summary>
    public static void Load(
        SqlSugarClient client,
        DbContext context,
        IEntityType rootEntityType,
        IReadOnlyList<string> paths,
        IList roots,
        SqlSugarQueryPlan plan)
    {
        if (paths.Count == 0 || roots.Count == 0)
        {
            return;
        }

        var entitiesByPath = new Dictionary<string, List<object>>(StringComparer.Ordinal);
        var entityTypeByPath = new Dictionary<string, IEntityType>(StringComparer.Ordinal);

        foreach (var path in paths)
        {
            var segments = path.Split('.');
            var parentPath = string.Join('.', segments[..^1]);
            var parentEntityType = parentPath.Length == 0 ? rootEntityType : entityTypeByPath[parentPath];
            var parents = parentPath.Length == 0 ? roots.Cast<object>().ToList() : entitiesByPath[parentPath];

            if (parents.Count == 0)
            {
                entitiesByPath[path] = [];
                continue;
            }

            var segment = segments[^1];
            var navigation = parentEntityType.FindNavigation(segment)
                             ?? throw new NotSupportedException(
                                 $"SqlSugar Provider 暂不支持 Include 路径 '{path}'：仅支持普通导航属性（跳过导航/多对多尚未实现）。");

            var foreignKey = navigation.ForeignKey;
            if (foreignKey.Properties.Count != 1 || foreignKey.PrincipalKey.Properties.Count != 1)
            {
                throw new NotSupportedException($"SqlSugar Provider 暂不支持 Include 路径 '{path}'：复合外键尚未实现。");
            }

            // 引用导航（IsOnDependent）的外键在被查询实体自身，集合导航的外键在目标实体；
            // 两者都要归一成“父侧匹配键 / 子侧 IN 键”。
            var parentKey = navigation.IsOnDependent ? foreignKey.Properties[0] : foreignKey.PrincipalKey.Properties[0];
            var childKey = navigation.IsOnDependent ? foreignKey.PrincipalKey.Properties[0] : foreignKey.Properties[0];
            var parentKeyProperty = parentKey.PropertyInfo
                                    ?? throw new NotSupportedException($"Include 路径 '{path}' 的父侧键为影子属性，尚未支持。");

            var keys = parents
                .Select(parent => parentKeyProperty.GetValue(parent))
                .Where(key => key is not null)
                .ToList();

            var includeFilter = plan.IncludeFilters.TryGetValue(path, out var rawFilter)
                ? PrepareIncludeFilter(SqlSugarQueryEngine.RebindContext(rawFilter, context), navigation)
                : null;

            var children = QueryChildren(client, context, navigation.TargetEntityType, childKey, parentKeyProperty.PropertyType, keys, plan, includeFilter);
            SqlSugarValueConversion.ApplyReadConversion(context, children);
            if (SqlSugarQueryEngine.ShouldTrack(context, plan))
            {
                // 先按 Unchanged 跟踪（含标识解析），再挂载：否则挂的是未跟踪副本，
                // DetectChanges 会把子实体判为 Modified，无改动 SaveChanges 也回写。
                for (var i = 0; i < children.Count; i++)
                {
                    children[i] = SqlSugarEntityTracker.Track(context, navigation.TargetEntityType, children[i]);
                }
            }

            Mount(parents, navigation, childKey, parentKey, children);

            entitiesByPath[path] = children;
            entityTypeByPath[path] = navigation.TargetEntityType;
        }
    }

    /// <summary>
    /// 过滤式 Include 谓词预处理：只接受集合导航上的简单标量条件；
    /// 闭包常量折叠、布尔成员改写后交给子查询的 Where。
    /// </summary>
    private static LambdaExpression PrepareIncludeFilter(LambdaExpression predicate, INavigation navigation)
    {
        if (!navigation.IsCollection)
        {
            throw new NotSupportedException(
                $"SqlSugar Provider 暂不支持在引用导航 '{navigation.Name}' 上做过滤式 Include（EF 亦只支持集合导航）。");
        }

        var parameter = predicate.Parameters[0];
        new IncludeFilterValidator(navigation.TargetEntityType, parameter).Visit(predicate.Body);

        var body = EfPropertyRewriter.Rewrite(predicate.Body);
        body = SqlSugarFunctionRewriter.Rewrite(body);
        body = SqlSugarExpressionEvaluator.Evaluate(body, parameter);
        body = SqlSugarBooleanNotRewriter.Rewrite(body);
        return Expression.Lambda(body, parameter);
    }

    /// <summary>简单形状闸门：谓词只允许直接使用被 Include 实体的标量属性。</summary>
    private sealed class IncludeFilterValidator(IEntityType entityType, ParameterExpression parameter) : ExpressionVisitor
    {
        private static readonly HashSet<string> SequenceOperators =
        [
            "Where", "OrderBy", "OrderByDescending", "ThenBy", "ThenByDescending", "Take", "Skip",
            "Select", "SelectMany", "Distinct", "GroupBy", "Union", "Concat", "Intersect", "Except", "Reverse"
        ];

        protected override Expression VisitMember(MemberExpression node)
        {
            if (UnwrapConvert(node.Expression) == parameter)
            {
                if (entityType.FindNavigation(node.Member.Name) is { } navigation)
                {
                    throw new NotSupportedException(
                        $"SqlSugar Provider 暂不支持过滤式 Include 谓词里访问导航属性 '{navigation.Name}'："
                        + "谓词只允许直接使用被 Include 实体的标量属性。");
                }

                if (entityType.FindProperty(node.Member.Name) is { } property
                    && SqlSugarValueConversion.HasConverter(property))
                {
                    throw new NotSupportedException(
                        $"SqlSugar Provider 暂不支持过滤式 Include 谓词里比较带值转换器的属性 '{property.Name}'："
                        + "谓词里的值不会按 provider 类型转换。");
                }
            }

            return base.VisitMember(node);
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node.Method.DeclaringType == typeof(Queryable) || SequenceOperators.Contains(node.Method.Name))
            {
                throw new NotSupportedException(
                    $"SqlSugar Provider 暂不支持过滤式 Include 谓词里的运算符 '{node.Method.Name}'：仅支持单个 Where 谓词。");
            }

            return base.VisitMethodCall(node);
        }

        protected override Expression VisitParameter(ParameterExpression node)
        {
            // 外层参数（如 `Include(x => x.Nav.Where(p => p.Key == x.Key))`）EF 支持，
            // 但重绑后交给 SqlSugar 的是带游离参数的 lambda，无法正确翻译——必须显式拒绝。
            if (node != parameter)
            {
                throw new NotSupportedException(
                    $"SqlSugar Provider 暂不支持过滤式 Include 谓词引用外层参数 '{node.Name}'："
                    + "谓词只允许直接使用被 Include 实体的标量属性。");
            }

            return base.VisitParameter(node);
        }

        private static Expression? UnwrapConvert(Expression? expression)
            => expression is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } unary
                ? UnwrapConvert(unary.Operand)
                : expression;
    }

    private static List<object> QueryChildren(
        SqlSugarClient client,
        DbContext context,
        IEntityType childEntityType,
        IProperty childKey,
        Type keyType,
        List<object?> keys,
        SqlSugarQueryPlan plan,
        LambdaExpression? includeFilter)
    {
        if (keys.Count == 0)
        {
            return [];
        }

        var childClrType = childEntityType.ClrType;
        var childKeyProperty = childKey.PropertyInfo
                               ?? throw new NotSupportedException(
                                   $"SqlSugar Provider 暂不支持影子键 '{childEntityType.ClrType.Name}.{childKey.Name}'（请在模型上显式配置外键属性）。");
        var queryable = QueryableMethod.MakeGenericMethod(childClrType).Invoke(client, null)!;

        // 子实体自身的全局过滤器（与父查询保持一致语义：同样尊重 IgnoreQueryFilters 的选择性关闭）
        foreach (var queryFilter in SqlSugarQueryEngine.GetQueryFilters(childEntityType))
        {
            if (plan.ShouldApplyQueryFilter(queryFilter) && queryFilter.Expression is { } filterExpression)
            {
                queryable = Where(queryable, childClrType, SqlSugarQueryEngine.RebindContext(filterExpression, context));
            }
        }

        // 过滤式 Include 的谓词与全局过滤器叠加，一起下发到 IN 子查询。
        if (includeFilter is not null)
        {
            queryable = Where(queryable, childClrType, includeFilter);
        }

        var typedKeys = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(keyType))!;
        foreach (var key in keys)
        {
            if (key is not null)
            {
                typedKeys.Add(key);
            }
        }

        var parameter = Expression.Parameter(childClrType, "it");
        var foreignKeySelector = Expression.Lambda(
            typeof(Func<,>).MakeGenericType(childClrType, typeof(object)),
            Expression.Convert(Expression.Property(parameter, childKeyProperty), typeof(object)),
            parameter);

        var inMethod = FindInMethod(childClrType).MakeGenericMethod(keyType);
        var filtered = inMethod.Invoke(queryable, [foreignKeySelector, typedKeys])!;
        var toList = filtered.GetType().GetMethod(nameof(Enumerable.ToList), Type.EmptyTypes)
                     ?? throw new NotSupportedException("SqlSugar 查询结果上未找到 ToList()。");

        return ((IEnumerable)toList.Invoke(filtered, null)!).Cast<object>().ToList();
    }

    private static void Mount(
        List<object> parents,
        INavigation navigation,
        IProperty childKey,
        IProperty parentKey,
        List<object> children)
    {
        var navigationProperty = navigation.PropertyInfo
                                 ?? throw new NotSupportedException($"导航属性 {navigation.Name} 为影子属性，尚未支持。");
        var childKeyProperty = childKey.PropertyInfo
                               ?? throw new NotSupportedException($"子侧键 {childKey.Name} 为影子属性，尚未支持。");
        var parentKeyProperty = parentKey.PropertyInfo!;
        var elementType = navigation.TargetEntityType.ClrType;

        var grouped = children
            .Select(child => (Key: childKeyProperty.GetValue(child), Child: child))
            .Where(pair => pair.Key is not null)
            .GroupBy(pair => pair.Key!)
            .ToDictionary(group => group.Key, group => group.Select(pair => pair.Child).ToList());

        foreach (var parent in parents)
        {
            var key = parentKeyProperty.GetValue(parent);
            var matches = key is not null && grouped.TryGetValue(key, out var list) ? list : [];

            if (!navigation.IsCollection)
            {
                navigationProperty.SetValue(parent, matches.Count > 0 ? matches[0] : null);
                continue;
            }

            var collection = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(elementType))!;
            foreach (var child in matches)
            {
                collection.Add(child);
            }

            navigationProperty.SetValue(parent, collection);
        }
    }

    private static object Where(object queryable, Type clrType, LambdaExpression predicate)
    {
        // 复用同一套“布尔谓词”改写（裸布尔成员 → `= true`、`!成员` → `= false`）。
        // 子实体的全局过滤器（如软删除 `!IsDeleted`）在这里下发，未改写时 SQL Server 会报“无布尔类型”。
        var rewrittenBody = SqlSugarBooleanNotRewriter.Rewrite(predicate.Body);
        var rewritten = Expression.Lambda(predicate.Type, rewrittenBody, predicate.Parameters);

        var queryableType = typeof(ISugarQueryable<>).MakeGenericType(clrType);
        var parameterType = typeof(Expression<>).MakeGenericType(predicate.Type);
        var method = queryableType
            .GetMethods()
            .Single(m => m.Name == "Where"
                         && m.GetParameters().Length == 1
                         && m.GetParameters()[0].ParameterType == parameterType);
        return method.Invoke(queryable, [rewritten])!;
    }

    private static MethodInfo FindInMethod(Type childType)
        => typeof(ISugarQueryable<>)
            .MakeGenericType(childType)
            .GetMethods()
            .Single(m => m.Name == "In"
                         && m.IsGenericMethod
                         && m.GetParameters().Length == 2
                         && m.GetParameters()[0].ParameterType == typeof(Expression<>).MakeGenericType(
                             typeof(Func<,>).MakeGenericType(childType, typeof(object)))
                         && m.GetParameters()[1].ParameterType.IsGenericType
                         && m.GetParameters()[1].ParameterType.GetGenericTypeDefinition() == typeof(List<>));
}
