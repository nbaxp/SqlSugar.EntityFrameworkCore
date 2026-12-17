using System.Linq.Expressions;
using System.Reflection;

using SqlSugar;

namespace SqlSugar.EntityFrameworkCore.Query.Internal;

/// <summary>
/// 把 SqlSugar 表达式解析器不认识的 CLR 调用改写为等价的 <c>SqlFunc.*</c>：
/// <c>Math.Abs(x)</c> → <c>SqlFunc.Abs(x)</c>；<c>string.Trim()</c> → <c>SqlFunc.Trim(x)</c>；
/// <c>string.Length</c> → <c>SqlFunc.Length(x)</c>。这三者在 EF 侧都有翻译（<c>trim()/length()/abs()</c>），
/// 属“EF 支持而我们抛错”的功能缺口（见 README《表达式兼容矩阵》）。
/// </summary>
internal sealed class SqlSugarFunctionRewriter : ExpressionVisitor
{
    private static readonly MethodInfo AbsMethod = typeof(SqlFunc).GetMethods()
        .Single(method => method.Name == nameof(SqlFunc.Abs) && method.IsGenericMethodDefinition && method.GetParameters().Length == 1);

    private static readonly MethodInfo LengthMethod = typeof(SqlFunc).GetMethods()
        .Single(method => method.Name == nameof(SqlFunc.Length) && !method.IsGenericMethodDefinition && method.GetParameters().Length == 1);

    private static readonly MethodInfo TrimMethod = typeof(SqlFunc).GetMethods()
        .Single(method => method.Name == nameof(SqlFunc.Trim) && !method.IsGenericMethodDefinition && method.GetParameters().Length == 1);

    private static readonly MethodInfo CharIndexMethod = typeof(SqlFunc).GetMethods()
        .Single(method => method.Name == nameof(SqlFunc.CharIndexNew) && method.GetParameters().Length == 2);

    public static Expression Rewrite(Expression expression) => new SqlSugarFunctionRewriter().Visit(expression)!;

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        // Math.Abs(x) → SqlFunc.Abs(x)
        if (node.Object is null
            && node.Method.DeclaringType == typeof(Math)
            && node.Method.Name == nameof(Math.Abs)
            && node.Arguments.Count == 1)
        {
            var argument = Visit(node.Arguments[0])!;
            return Expression.Call(AbsMethod.MakeGenericMethod(argument.Type), argument);
        }

        // string.Trim() → SqlFunc.Trim(x)
        if (node.Object is { Type: var objectType } && objectType == typeof(string)
            && node.Arguments.Count == 0 && node.Method.Name == nameof(string.Trim))
        {
            return Expression.Call(TrimMethod, Visit(node.Object)!);
        }

        // string.IndexOf(子串) → SqlFunc.CharIndexNew(x, 子串) - 1。
        // SqlSugar 原生把 IndexOf 翻成 INSTR（1-based）但**漏减 1** → 结果差一位；这里显式减 1 对齐 CLR 的 0-based。
        if (node.Object is { Type: var stringType } instance && stringType == typeof(string)
            && node.Method.Name == nameof(string.IndexOf)
            && node.Arguments.Count == 1 && node.Arguments[0].Type == typeof(string))
        {
            var charIndex = Expression.Call(CharIndexMethod, Visit(instance)!, Visit(node.Arguments[0])!);
            return Expression.Subtract(charIndex, Expression.Constant(1));
        }

        return base.VisitMethodCall(node);
    }

    protected override Expression VisitMember(MemberExpression node)
    {
        // string.Length → SqlFunc.Length(x)
        if (node.Member.Name == nameof(string.Length)
            && node.Type == typeof(int)
            && node.Expression is { Type: var sourceType } && sourceType == typeof(string))
        {
            return Expression.Call(LengthMethod, Visit(node.Expression)!);
        }

        return base.VisitMember(node);
    }
}
