using System.Linq.Expressions;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace SqlSugar.EntityFrameworkCore.Query.Internal;

/// <summary>
/// 从 EF Core 查询表达式解析出的执行计划：查询根元素类型 + 有序运算符 + 终止运算符。
/// </summary>
internal sealed class SqlSugarQueryPlan
{
    /// <summary>查询根（DbSet）的元素类型。</summary>
    public Type ElementType { get; set; } = null!;

    /// <summary>按声明顺序排列的查询运算符（Where/OrderBy/Select/...）。</summary>
    public List<SqlSugarQueryStep> Steps { get; } = [];

    /// <summary>终止运算符（First/Count/Any/...），普通列表查询为 null。</summary>
    public SqlSugarQueryTerminal? Terminal { get; set; }

    /// <summary>查询链上标记了 AsNoTracking（不注册变更跟踪）。</summary>
    public bool NoTracking { get; set; }

    /// <summary>
    /// 查询链上标记了 <c>IgnoreQueryFilters()</c>（关闭全部全局查询过滤器）。
    /// 与 <c>IgnoreQueryFilters(names)</c>（只关闭具名过滤器）互不影响。
    /// </summary>
    public bool IgnoreAllQueryFilters { get; set; }

    /// <summary>查询链上 <c>IgnoreQueryFilters(names)</c> 指定的过滤器名集合。</summary>
    public HashSet<string> IgnoredQueryFilterKeys { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// 该过滤器是否仍应生效。对齐 EF 语义：<c>IgnoreQueryFilters(names)</c> 只关闭同名的具名过滤器，
    /// <b>匿名过滤器（未命名）不受影响</b>；只有无参的 <c>IgnoreQueryFilters()</c> 才关闭全部。
    /// </summary>
    public bool ShouldApplyQueryFilter(IQueryFilter filter)
        => filter.Expression is not null
           && !IgnoreAllQueryFilters
           && (filter.IsAnonymous || !IgnoredQueryFilterKeys.Contains(filter.Key!));

    /// <summary>根实体类型的全局查询过滤器（如软删/租户），按声明顺序在用户条件之前应用。</summary>
    public List<IQueryFilter> Filters { get; } = [];

    /// <summary>Include / ThenInclude 的导航路径（前缀在前）。</summary>
    public List<string> IncludePaths { get; } = [];

    /// <summary>过滤式 Include 的谓词（键为导航路径，如 <c>Posts</c> / <c>Posts.Comments</c>）。</summary>
    public Dictionary<string, LambdaExpression> IncludeFilters { get; } = new(StringComparer.Ordinal);

    /// <summary>需要客户端求值时：可翻译部分的源子树。</summary>
    public Expression? ClientSideSource { get; set; }

    /// <summary>
    /// 需要客户端求值时：除主源外、同一条链里引用到的其它查询源（如 <c>join ... into ... DefaultIfEmpty()</c> 的内侧）。
    /// 客户端求值前会把它们各自物化成内存集合并替换掉。
    /// </summary>
    public List<Expression> ExtraSources { get; } = [];

    /// <summary>需要客户端求值时：整条查询链（含源子树，将被替换为已物化结果）。</summary>
    public Expression? ClientSideTail { get; set; }

    /// <summary>客户端求值段引用到的导航路径（自动加载，相当于隐式 Include）。</summary>
    public List<string> ImplicitIncludePaths { get; } = [];

    /// <summary>非空时表示该查询已被下推为 SQL JOIN（SelectMany 展开）。</summary>
    public SqlSugarJoinPlan? Join { get; set; }

    /// <summary>非空时表示该查询已被下推为 SQL GROUP BY（GroupBy + 聚合投影）。</summary>
    public SqlSugarGroupByPlan? GroupBy { get; set; }

    /// <summary>作用于 JOIN 后元素的步骤（Where/OrderBy/Select 等）。</summary>
    public List<SqlSugarQueryStep> JoinedSteps { get; } = [];

    /// <summary>作用于 GROUP BY 之后的步骤（当前为聚合投影）。</summary>
    public List<SqlSugarQueryStep> GroupedSteps { get; } = [];

    /// <summary>解析该计划时使用的 DbContext（供子查询重写取模型与过滤器）。</summary>
    internal DbContext? Context { get; set; }

    /// <summary>非空时表示该查询是查询级批量操作（ExecuteDelete / ExecuteUpdate）。</summary>
    public string? BulkOperation { get; set; }

    /// <summary><c>ExecuteUpdate</c> 的赋值表达式（<c>ITuple[]</c>，每项为 <c>Tuple&lt;Delegate, object&gt;</c>）。</summary>
    public Expression? BulkSetters { get; set; }

    /// <summary>非空时表示该查询是集合运算（<c>Union</c>/<c>Concat</c>）：各操作数分别构建后合并。</summary>
    public SqlSugarSetOperationPlan? SetOperation { get; set; }

    /// <summary>非空时表示查询根是 <c>FromSql</c>（原始 SQL）：源从该 SQL 物化，后续步骤客户端求值。</summary>
    public SqlSugarFromSqlPlan? FromSql { get; set; }
}

/// <summary>原始 SQL 查询根（<c>DbSet.FromSqlRaw</c> / <c>FromSqlInterpolated</c>）。</summary>
internal sealed class SqlSugarFromSqlPlan
{
    /// <summary>原始 SQL（可能含 <c>{0}</c>/<c>{1}</c> 位置占位符）。</summary>
    public string Sql { get; init; } = string.Empty;

    /// <summary>参数表达式（取值为位置参数数组）。</summary>
    public Expression Argument { get; init; } = null!;

    /// <summary>求值参数表达式，得到位置参数值。</summary>
    public object?[] EvaluateArguments()
    {
        var value = Expression.Lambda(Argument).Compile().DynamicInvoke();
        return value switch
        {
            null => [],
            object?[] array => array,
            _ => [value],
        };
    }
}

/// <summary>
/// 集合运算计划：<c>Union</c>（→ SqlSugar <c>Union</c>，去重）或 <c>Concat</c>（→ <c>UnionAll</c>，保留重复）。
/// </summary>
internal sealed class SqlSugarSetOperationPlan
{
    /// <summary>运算符名（<c>Union</c> / <c>Concat</c>）。</summary>
    public string Method { get; set; } = "Union";

    /// <summary>各操作数表达式（按出现顺序；每个都经 <c>BuildPlan</c>/<c>BuildQueryable</c> 独立构建）。</summary>
    public List<Expression> Operands { get; } = [];
}
