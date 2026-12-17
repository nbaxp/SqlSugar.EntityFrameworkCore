using System.Linq.Expressions;
using System.Reflection;

namespace SqlSugar.EntityFrameworkCore.Query.Internal;

/// <summary>
/// 把 <c>source.Select(投影).Where(谓词)</c> / <c>...OrderBy(键)</c> **安全地交换**为
/// <c>source.Where(谓词∘投影).OrderBy(键∘投影).Select(投影)</c>，从而下推为单条 SQL。
/// </summary>
/// <remarks>
/// 背景：SqlSugar 在**投影之后再过滤/排序**会生成坏 SQL（列引用丢失，实测 <c>SELECT Name FROM T WHERE ( 'x' )</c>），
/// 故此前整链回退客户端求值。这里把过滤/排序移到投影之前（语义等价，因为投影是纯表达式）。
/// <para>
/// **安全闸门**：投影体与后置算子（Where/OrderBy/…）的 lambda 里**只允许** SqlSugar 可翻译的节点
/// （参数/常量/成员访问/转换/二元运算/取反，以及字符串与 Math 的白名单方法）；出现其它调用（本地方法、LINQ 方法等）即**不改写**，
/// 保持原有回退（结果仍正确）。这样交换后产生的谓词与“普通 Where”同形，不会引入新的翻译失败。
/// </para>
/// </remarks>
internal static class SqlSugarProjectionCommuter
{
    private static readonly HashSet<string> SupportedStringMethods = new(StringComparer.Ordinal)
    {
        "StartsWith", "EndsWith", "Contains", "Replace", "Substring",
        "ToLower", "ToUpper", "Trim", "TrimStart", "TrimEnd", "Equals",
    };

    private static readonly HashSet<string> SupportedMathMethods = new(StringComparer.Ordinal)
    {
        "Abs", "Round", "Floor", "Ceiling", "Truncate",
    };

    /// <summary>尝试交换：成功时 <paramref name="rewritten"/> 为等价但无“投影后再过滤/排序”的表达式。</summary>
    public static bool TryCommute(Expression expression, out Expression rewritten)
    {
        rewritten = expression;

        // 收集 Select 之上的算子（只能是 Where/OrderBy 系列）。
        var above = new List<MethodCallExpression>();
        var current = Unwrap(expression);
        while (current is MethodCallExpression call && call.Method.Name != "Select")
        {
            if (call.Method.Name is not ("Where" or "OrderBy" or "OrderByDescending" or "ThenBy" or "ThenByDescending")
                || call.Arguments.Count < 2)
            {
                return false;
            }

            above.Add(call);
            current = Unwrap(call.Arguments[0]);
        }

        if (current is not MethodCallExpression { Method.Name: "Select" } select
            || above.Count == 0
            || UnwrapLambda(select.Arguments[1]) is not { } projection)
        {
            return false;
        }

        above.Reverse();   // 执行顺序：紧贴 Select 的算子在先

        var sourceType = SourceElementType(select.Arguments[0]);
        if (sourceType is null)
        {
            return false;
        }

        var resultType = projection.ReturnType;
        Expression rebuilt = select.Arguments[0];
        foreach (var op in above)
        {
            var original = UnwrapLambda(op.Arguments[1])!;
            var body = SqlSugarExpressionRewriters.Substitute(original.Body, original.Parameters[0], projection.Body);
            // 内联后可能产生“匿名类型/成员初始化访问”（如 new { u.Name }.Name）→ 折叠回底层表达式。
            body = SqlSugarExpressionRewriters.FoldAnonymousMembers(body);
            if (!IsTranslatableSubset(body, allowSourceParameter: true))
            {
                return false;
            }

            var lambda = Expression.Lambda(body, projection.Parameters.ToArray());
            rebuilt = op.Method.Name == "Where"
                ? Expression.Call(FindQueryable("Where", 1, 2).MakeGenericMethod(sourceType), rebuilt, Expression.Quote(lambda))
                : Expression.Call(FindQueryable(op.Method.Name, 2, 2).MakeGenericMethod(sourceType, body.Type), rebuilt, Expression.Quote(lambda));
        }

        // 末尾补回投影（复用原 Select 的 lambda，参数类型一致）。
        rebuilt = Expression.Call(
            FindQueryable("Select", 2, 2).MakeGenericMethod(sourceType, resultType),
            rebuilt,
            select.Arguments[1]);

        // 若交换后仍残留“投影后再过滤/排序”（嵌套形态），不做无意义的改写。
        if (SqlSugarQueryEngine.HasProjectionThenFilterOrSort(rebuilt))
        {
            return false;
        }

        rewritten = rebuilt;
        return true;
    }

    /// <summary>表达式是否只由 SqlSugar 可翻译的节点构成（白名单方法之外一律拒绝）。</summary>
    private static bool IsTranslatableSubset(Expression? expression, bool allowSourceParameter)
    {
        switch (expression)
        {
            case null:
                return true;
            case ConstantExpression or ParameterExpression:
                return true;
            case MemberExpression member:
                return IsTranslatableSubset(member.Expression, allowSourceParameter);
            case UnaryExpression unary:
                return unary.NodeType is ExpressionType.Convert or ExpressionType.ConvertChecked
                           or ExpressionType.Not or ExpressionType.Negate or ExpressionType.NegateChecked
                       && IsTranslatableSubset(unary.Operand, allowSourceParameter);
            case BinaryExpression binary:
                return IsTranslatableSubset(binary.Left, allowSourceParameter)
                       && IsTranslatableSubset(binary.Right, allowSourceParameter);
            case ConditionalExpression conditional when allowSourceParameter:
                return IsTranslatableSubset(conditional.Test, allowSourceParameter)
                       && IsTranslatableSubset(conditional.IfTrue, allowSourceParameter)
                       && IsTranslatableSubset(conditional.IfFalse, allowSourceParameter);
            case MethodCallExpression call:
                return IsSupportedMethod(call) && call.Arguments.All(argument => IsTranslatableSubset(argument, allowSourceParameter));
            default:
                return false;
        }
    }

    private static bool IsSupportedMethod(MethodCallExpression call)
    {
        var declaring = call.Method.DeclaringType;
        return declaring == typeof(string) && SupportedStringMethods.Contains(call.Method.Name)
               || declaring == typeof(Math) && SupportedMathMethods.Contains(call.Method.Name);
    }

    private static Type? SourceElementType(Expression source)
        => source.Type.IsGenericType && source.Type.GetGenericArguments() is [var element] ? element : null;

    /// <summary>定位 <c>Queryable</c> 上泛型参数个数为 <paramref name="genericArgCount"/>、参数个数为 <paramref name="parameterCount"/> 的方法。</summary>
    private static MethodInfo FindQueryable(string name, int genericArgCount, int parameterCount)
        => typeof(Queryable).GetMethods()
               .First(method => method.Name == name
                                && method.IsGenericMethodDefinition
                                && method.GetGenericArguments().Length == genericArgCount
                                && method.GetParameters().Length == parameterCount
                                && method.GetParameters()[^1].ParameterType.IsGenericType
                                && method.GetParameters()[^1].ParameterType.GetGenericTypeDefinition() == typeof(Expression<>));

    private static LambdaExpression? UnwrapLambda(Expression expression)
        => Unwrap(expression) as LambdaExpression;

    private static Expression Unwrap(Expression expression)
        => expression is UnaryExpression { NodeType: ExpressionType.Quote } quote ? Unwrap(quote.Operand) : expression;
}
