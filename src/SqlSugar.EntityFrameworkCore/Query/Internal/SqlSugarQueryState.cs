using System.Linq.Expressions;

namespace SqlSugar.EntityFrameworkCore.Query.Internal;

/// <summary>
/// 查询构建过程中的状态：当前 SqlSugar 查询对象、元素类型与别名参数。
/// 非 JOIN 查询只有 1 个别名；JOIN 后为多个（根 + 各表）；
/// 一旦应用了 <c>Select</c> 投影，别名收敛为单个（元素类型即投影类型）。
/// </summary>
internal sealed class SqlSugarQueryState
{
    public required object Queryable { get; set; }

    public required Type ElementType { get; set; }

    /// <summary>当前查询的 DbContext（供步骤执行前的子查询重写）。</summary>
    internal Microsoft.EntityFrameworkCore.DbContext? Context { get; set; }

    public required List<ParameterExpression> Aliases { get; set; }

    /// <summary>“当前元素”对应的别名下标（JOIN 链下可能不是最后一个别名）。</summary>
    public int ResultAliasIndex { get; set; }

    /// <summary>是否已应用投影（Select）。</summary>
    public bool Projected { get; set; }

    /// <summary>把别名收敛为单个（投影之后调用）。</summary>
    public void CollapseAliases(Type elementType, bool projected)
    {
        ElementType = elementType;
        Aliases = [Expression.Parameter(elementType, "it")];
        ResultAliasIndex = 0;
        Projected = projected;
    }
}
