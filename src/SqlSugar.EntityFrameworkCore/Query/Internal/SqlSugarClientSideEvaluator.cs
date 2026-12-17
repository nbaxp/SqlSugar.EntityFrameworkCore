using System.Collections;
using System.Linq.Expressions;
using System.Reflection;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace SqlSugar.EntityFrameworkCore.Query.Internal;

/// <summary>
/// 客户端求值兜底：当查询链上出现 SqlSugar 无法翻译的运算符（<c>SelectMany</c> / <c>GroupBy</c>）时，
/// 先按可翻译部分取回数据行，自动加载这些运算符引用到的导航属性，再把源子树替换为已物化结果，
/// 由 LINQ-to-Objects 求值剩余部分。
/// 语义与 EF 一致（结果正确），代价是这部分不经数据库聚合/连接下推——后续应改为 JOIN / GROUP BY 下推。
/// </summary>
internal static class SqlSugarClientSideEvaluator
{
    /// <summary>目前走客户端求值的运算符。</summary>
    private static readonly HashSet<string> ClientSideOperators = ["SelectMany", "GroupBy"];

    private static readonly MethodInfo AsQueryableMethod = typeof(Queryable)
        .GetMethods()
        .First(m => m.Name == nameof(Queryable.AsQueryable)
                    && m.GetParameters().Length == 1
                    && m.GetParameters()[0].ParameterType.IsGenericType);

    /// <summary>沿查询源链找到最外层需要客户端求值的节点（参数 0 为可翻译部分）。</summary>
    public static MethodCallExpression? FindSplitNode(Expression expression)
        => expression is MethodCallExpression call && call.Arguments.Count > 0
            ? ClientSideOperators.Contains(call.Method.Name)
                ? call
                : FindSplitNode(call.Arguments[0])
            : null;

    /// <summary>
    /// 收集客户端求值段引用到的导航路径（相对根实体），用于自动加载（等价于隐式 Include）。
    /// 递归处理嵌套 lambda（如 <c>u.UserRoles.Any(ur =&gt; ur.Role.Number == ...)</c>），
    /// 内层导航一律拼上前缀（<c>UserRoles.Role</c>）。
    /// </summary>
    public static List<string> CollectImplicitIncludes(Expression tail, DbContext context)
    {
        var paths = new List<string>();
        CollectNavigations(tail, string.Empty, BuildExpansionPrefixes(tail, context), context, paths);
        return [.. paths.Distinct().OrderBy(path => path.Length)];
    }

    /// <summary>
    /// 沿查询链找出 <c>SelectMany(nav)</c> 展开后的元素类型对应的前缀，
    /// 使外层 lambda（如 <c>.Select(ur =&gt; ur.Role.Number)</c>）的导航能拼上正确前缀（<c>UserRoles.Role</c>）。
    /// </summary>
    private static Dictionary<Type, string> BuildExpansionPrefixes(Expression tail, DbContext context)
    {
        var prefixes = new Dictionary<Type, string>();
        Expression? current = tail;
        while (current is MethodCallExpression call)
        {
            if (call.Method.Name == "SelectMany"
                && call.Arguments.Count > 0
                && GetLambda(call) is { } selector
                && NavigationChain(selector.Body, context) is { } chain)
            {
                var outerPrefix = prefixes.TryGetValue(selector.Parameters[0].Type, out var value) ? value : string.Empty;
                prefixes[chain.TargetType] = Combine(outerPrefix, string.Join('.', chain.Names));
            }

            current = call.Arguments.Count > 0 ? call.Arguments[0] : null;
        }

        return prefixes;
    }

    private static void CollectNavigations(
        Expression expression,
        string prefix,
        IReadOnlyDictionary<Type, string> expansions,
        DbContext context,
        List<string> paths)
    {
        switch (expression)
        {
            case MethodCallExpression call:
                {
                    var lambda = GetLambda(call);
                    if (lambda is not null)
                    {
                        // 参数类型已由 SelectMany 展开 → 用展开前缀；否则沿用外层前缀
                        var innerPrefix = expansions.TryGetValue(lambda.Parameters[0].Type, out var byType) ? byType : prefix;

                        // 源本身是导航链（如 u.UserRoles.Any(...)）时，内层导航需再接一级前缀
                        if (call.Arguments.Count > 0 && NavigationChain(call.Arguments[0], context) is { } sourceChain)
                        {
                            AddPrefixes(paths, prefix, sourceChain.Names);
                            innerPrefix = Combine(prefix, string.Join('.', sourceChain.Names));
                        }

                        CollectNavigations(lambda.Body, innerPrefix, expansions, context, paths);
                    }

                    foreach (var argument in call.Arguments)
                    {
                        switch (argument)
                        {
                            // 上面已按正确前缀处理过该 lambda，此处不得再以“外层前缀”重复访问
                            case LambdaExpression nested when !ReferenceEquals(nested, lambda):
                                CollectNavigations(nested.Body, prefix, expansions, context, paths);
                                break;
                            case LambdaExpression:
                                break;
                            case UnaryExpression { NodeType: ExpressionType.Quote } quote when !ReferenceEquals(quote.Operand, lambda):
                                CollectNavigations(quote.Operand, prefix, expansions, context, paths);
                                break;
                            case UnaryExpression { NodeType: ExpressionType.Quote }:
                                break;
                            case ConstantExpression:
                                break;
                            default:
                                CollectNavigations(argument, prefix, expansions, context, paths);
                                break;
                        }
                    }

                    break;
                }

            case MemberExpression:
                if (NavigationChain(expression, context) is { } chain)
                {
                    AddPrefixes(paths, prefix, chain.Names);
                }

                break;

            case BinaryExpression binary:
                CollectNavigations(binary.Left, prefix, expansions, context, paths);
                CollectNavigations(binary.Right, prefix, expansions, context, paths);
                break;

            case UnaryExpression unary:
                CollectNavigations(unary.Operand, prefix, expansions, context, paths);
                break;

            case LambdaExpression bare:
                CollectNavigations(bare.Body, prefix, expansions, context, paths);
                break;

            // 以下节点类型原先漏收集（导致“结果里表达式含这些节点时，其中的导航不被加载”）：
            case ConditionalExpression conditional:
                CollectNavigations(conditional.Test, prefix, expansions, context, paths);
                CollectNavigations(conditional.IfTrue, prefix, expansions, context, paths);
                CollectNavigations(conditional.IfFalse, prefix, expansions, context, paths);
                break;

            case TypeBinaryExpression typeBinary:
                CollectNavigations(typeBinary.Expression, prefix, expansions, context, paths);
                break;

            case NewExpression newExpression:
                foreach (var argument in newExpression.Arguments)
                {
                    CollectNavigations(argument, prefix, expansions, context, paths);
                }

                break;

            case NewArrayExpression newArray:
                foreach (var item in newArray.Expressions)
                {
                    CollectNavigations(item, prefix, expansions, context, paths);
                }

                break;

            case MemberInitExpression memberInit:
                CollectNavigations(memberInit.NewExpression, prefix, expansions, context, paths);
                foreach (var binding in memberInit.Bindings.OfType<MemberAssignment>())
                {
                    CollectNavigations(binding.Expression, prefix, expansions, context, paths);
                }

                break;

            case InvocationExpression invocation:
                foreach (var argument in invocation.Arguments)
                {
                    CollectNavigations(argument, prefix, expansions, context, paths);
                }

                break;
        }
    }

    private static void AddPrefixes(List<string> paths, string prefix, List<string> chain)
    {
        for (var index = 1; index <= chain.Count; index++)
        {
            var path = Combine(prefix, string.Join('.', chain.Take(index)));
            if (!paths.Contains(path))
            {
                paths.Add(path);
            }
        }
    }

    private static string Combine(string prefix, string chain)
        => prefix.Length == 0 || chain.Length == 0 ? chain.Length == 0 ? prefix : chain : $"{prefix}.{chain}";

    /// <summary>以 lambda 参数为根、逐段均为导航属性的链（遇标量成员即截断；无导航时返回 null）。</summary>
    private static (List<string> Names, Type TargetType)? NavigationChain(Expression expression, DbContext context)
    {
        var names = new List<string>();
        Expression? current = expression;
        while (current is MemberExpression member)
        {
            names.Insert(0, member.Member.Name);
            current = member.Expression;
        }

        if (current is not ParameterExpression parameter || names.Count == 0)
        {
            return null;
        }

        var entityType = context.Model.FindEntityType(parameter.Type);
        if (entityType is null)
        {
            return null;
        }

        var chain = new List<string>();
        foreach (var name in names)
        {
            var navigation = entityType.FindNavigation(name);
            if (navigation is null)
            {
                break;
            }

            chain.Add(name);
            entityType = navigation.TargetEntityType;
        }

        return chain.Count > 0 ? (chain, entityType.ClrType) : null;
    }

    /// <summary>把全部源子树替换为已物化结果，客户端求值整条链（支持多源，如 left join）。</summary>
    public static object? Evaluate(Expression tail, IReadOnlyList<(Expression Source, Type ElementType, IEnumerable Rows)> sources)
    {
        var replacements = new Dictionary<Expression, Expression>(ReferenceEqualityComparer.Instance);
        foreach (var (source, elementType, rows) in sources)
        {
            replacements[source] = Expression.Constant(
                AsQueryableMethod.MakeGenericMethod(elementType).Invoke(null, [rows])!,
                source.Type);
        }

        var substituted = new MultiSourceSubstitutingVisitor(replacements).Visit(tail)!;
        return Expression.Lambda(substituted).Compile().DynamicInvoke();
    }

    private sealed class MultiSourceSubstitutingVisitor(IReadOnlyDictionary<Expression, Expression> replacements) : ExpressionVisitor
    {
        protected override Expression VisitExtension(Expression node) => node;

        public override Expression Visit(Expression? node)
            => node is not null && replacements.TryGetValue(node, out var replacement)
                ? replacement
                : base.Visit(node)!;
    }

    private static IEnumerable<MethodCallExpression> FindSelectManyCalls(Expression expression)
    {
        var found = new List<MethodCallExpression>();
        new SelectManyCollector(found).Visit(expression);
        return found;
    }

    private static LambdaExpression? GetLambda(MethodCallExpression call)
    {
        var argument = call.Arguments.Count > 1 ? call.Arguments[1] : null;
        if (argument is UnaryExpression { NodeType: ExpressionType.Quote } quote)
        {
            argument = quote.Operand;
        }

        return argument as LambdaExpression;
    }

    /// <summary>lambda 体内以参数为根的导航链（含各级前缀，按深度升序）。</summary>
    private static List<string> NavigationChains(DbContext context, LambdaExpression lambda)
    {
        var parameter = lambda.Parameters[0];
        var chains = new List<string>();

        var collector = new MemberCollector(parameter);
        collector.Visit(lambda.Body);

        foreach (var member in collector.Members)
        {
            var names = new List<string>();
            Expression? current = member;
            while (current is MemberExpression memberExpression)
            {
                names.Insert(0, memberExpression.Member.Name);
                current = memberExpression.Expression;
            }

            if (current != parameter || names.Count == 0)
            {
                continue;
            }

            // 逐级校验：每一段都必须是导航属性（否则是标量成员，忽略）
            var entityType = context.Model.FindEntityType(parameter.Type);
            var valid = entityType is not null;
            var prefix = new List<string>();
            foreach (var name in names)
            {
                var navigation = entityType?.FindNavigation(name);
                if (navigation is null)
                {
                    valid = false;
                    break;
                }

                prefix.Add(name);
                entityType = navigation.TargetEntityType;
                var path = string.Join('.', prefix);
                if (!chains.Contains(path))
                {
                    chains.Add(path);
                }
            }

            if (!valid)
            {
                continue;
            }
        }

        return chains.OrderBy(chain => chain.Split('.').Length).ToList();
    }

    private sealed class MemberCollector(ParameterExpression parameter) : ExpressionVisitor
    {
        public List<MemberExpression> Members { get; } = [];

        protected override Expression VisitMember(MemberExpression node)
        {
            if (RootsAt(node, parameter))
            {
                Members.Add(node);
            }

            return base.VisitMember(node);
        }

        private static bool RootsAt(MemberExpression node, ParameterExpression parameter)
        {
            Expression? current = node.Expression;
            while (current is MemberExpression member)
            {
                current = member.Expression;
            }

            return current == parameter;
        }
    }

    private sealed class SelectManyCollector(List<MethodCallExpression> found) : ExpressionVisitor
    {
        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node.Method.Name == "SelectMany")
            {
                found.Add(node);
            }

            return base.VisitMethodCall(node);
        }
    }

    private sealed class SourceSubstitutingVisitor(Expression source, object replacement) : ExpressionVisitor
    {
        protected override Expression VisitExtension(Expression node) => node;

        public override Expression Visit(Expression? node)
            => node == source ? Expression.Constant(replacement, source.Type) : base.Visit(node)!;
    }
}
