using System.Linq.Expressions;

namespace SqlSugar.EntityFrameworkCore.Query.Internal;

/// <summary>
/// <c>GroupBy</c> 下推计划：SQL 的 <c>GROUP BY</c> + 聚合投影。
/// 只接受可用 SQL 表达的形状（<c>g.Key</c> 与 <c>g.Count/LongCount/Sum/Min/Max/Average</c>）；
/// 分组本身被消费（如 <c>GroupBy(...).ToList()</c>）时与 EF 一致地回退为内存分组。
/// </summary>
internal sealed class SqlSugarGroupByPlan
{
    /// <summary>GROUP BY 的键选择器（单参 lambda，参数为源元素）。</summary>
    public required LambdaExpression KeySelector { get; init; }

    /// <summary>HAVING 谓词（已改写为聚合表达式，如 <c>COUNT(主键) &gt; 1</c>）。</summary>
    public required List<LambdaExpression> Havings { get; init; }

    /// <summary>聚合投影（已改写为 SqlSugar 形态的单参 lambda，参数为源元素）。</summary>
    public required LambdaExpression Projection { get; init; }

    /// <summary>投影之前的排序（已改写回实体表达式，作用于 GROUP BY 之后）。</summary>
    public required List<SqlSugarQueryStep> Sorts { get; init; }

    /// <summary>投影之后的步骤（Skip/Take/Distinct，作用于分组结果）。</summary>
    public required List<SqlSugarQueryStep> TailSteps { get; init; }
}
