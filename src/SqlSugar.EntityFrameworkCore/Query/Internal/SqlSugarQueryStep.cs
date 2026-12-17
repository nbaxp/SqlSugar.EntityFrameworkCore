using System.Linq.Expressions;

namespace SqlSugar.EntityFrameworkCore.Query.Internal;

/// <summary>
/// 单个查询运算符（Where/OrderBy/Select/Skip/Take）。
/// </summary>
/// <param name="Method">运算符名称，与 <see cref="System.Linq.Queryable"/> 方法名一致。</param>
/// <param name="Lambda">运算符的 lambda 参数（OrderBy 的键选择器、Where 的谓词等）。</param>
/// <param name="Value">运算符的常量参数（Skip/Take 的行数）。</param>
internal sealed record SqlSugarQueryStep(string Method, LambdaExpression? Lambda, object? Value)
{
    /// <summary>
    /// lambda 中“用户参数”应绑定的别名下标（JOIN 链下有效；非 JOIN 恒为 0）。
    /// 例如第 k 个 JOIN 内部的过滤谓词绑定到第 k 个别名，JOIN 之后的步骤绑定到最后一个别名。
    /// </summary>
    public int AliasIndex { get; init; }

    /// <summary>
    /// 引用导航属性名 → 承载它的别名下标（形如 <c>ur.Role.Number</c> 中 <c>Role</c> 对应的 JOIN 别名）。
    /// 执行时把 <c>参数.Role</c> 替换为该别名参数，从而把引用导航下推为 JOIN 而不是回退客户端求值。
    /// </summary>
    public IReadOnlyDictionary<string, int>? ReferenceAliases { get; init; }

    /// <summary>
    /// 投影“捕获”的外层参数 → 别名下标
    /// （形如 <c>SelectMany(x =&gt; x.Nav.Select(r =&gt; new { r.A, x.B }))</c> 中的 <c>x</c>）。
    /// 执行时把这些参数替换为对应别名参数，使“内层 + 外层”混合投影能下推。
    /// </summary>
    public IReadOnlyDictionary<ParameterExpression, int>? CapturedAliases { get; init; }

    /// <summary>按**类型**映射的别名（LEFT JOIN 透明标识符用）。</summary>
    public IReadOnlyDictionary<Type, int>? EntityAliases { get; init; }
}
