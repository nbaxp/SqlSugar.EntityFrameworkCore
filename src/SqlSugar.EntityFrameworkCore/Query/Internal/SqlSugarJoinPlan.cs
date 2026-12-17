namespace SqlSugar.EntityFrameworkCore.Query.Internal;

/// <summary>
/// <c>SelectMany</c> 展开为 SQL JOIN 的下推计划。
/// 根实体 + 依次 JOIN 的表构成一组别名参数；ON 条件在执行时按别名参数构建。
/// </summary>
internal sealed class SqlSugarJoinPlan
{
    /// <summary>依次 JOIN 的表（不含根）。</summary>
    public List<SqlSugarJoinDefinition> Joins { get; } = [];

    /// <summary>
    /// JOIN 完成后“当前元素”对应的别名下标。
    /// 普通 <c>SelectMany</c> 展开时等于 <see cref="Joins"/> 的个数（最后一个别名）；
    /// 为将来支持 <b>LEFT JOIN</b>（元素仍是外层别名）预留显式设置位。
    /// </summary>
    public int ElementAliasIndex { get; set; }
}
