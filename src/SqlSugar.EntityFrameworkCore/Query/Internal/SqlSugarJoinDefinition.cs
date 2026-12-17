namespace SqlSugar.EntityFrameworkCore.Query.Internal;

/// <summary>JOIN 种类。</summary>
internal enum SqlSugarJoinKind
{
    /// <summary>INNER JOIN（SelectMany 展开）。</summary>
    Inner,

    /// <summary>LEFT JOIN（<c>join … into … DefaultIfEmpty()</c>）。</summary>
    Left,
}

/// <summary>单个 JOIN 的定义（表类型 + 父/子键属性名），ON 条件在执行时用别名参数构建。</summary>
/// <param name="JoinType">被 JOIN 的表 CLR 类型。</param>
/// <param name="ParentKeyProperty">父表（上一个别名）上的键属性名。</param>
/// <param name="ChildKeyProperty">被 JOIN 的表上的外键属性名。</param>
/// <param name="Kind">JOIN 种类（默认 INNER）。</param>
internal sealed record SqlSugarJoinDefinition(
    Type JoinType,
    string ParentKeyProperty,
    string ChildKeyProperty,
    SqlSugarJoinKind Kind = SqlSugarJoinKind.Inner)
{
    /// <summary>并入 JOIN ON 的内侧谓词（内侧源 Where / 内侧全局过滤器）。</summary>
    public IReadOnlyList<System.Linq.Expressions.LambdaExpression> InnerPredicates { get; init; } = [];

    /// <summary>
    /// **多列（复合）键**的键对。非空时优先于单个 <see cref="ParentKeyProperty" /> / <see cref="ChildKeyProperty" />。
    /// </summary>
    public IReadOnlyList<SqlSugarJoinKeyPair>? KeyPairs { get; init; }

    /// <summary>父表别名下标（链式 Join 可能引用更早的别名）；&lt; 0 表示上一个别名。</summary>
    public int ParentAliasIndex { get; init; } = -1;
}

/// <summary>JOIN 的一个键对：父侧实体与属性名、子侧实体与属性名（执行时映射为别名 + 列）。</summary>
internal sealed record SqlSugarJoinKeyPair(
    Type ParentEntity,
    string ParentProperty,
    Type ChildEntity,
    string ChildProperty);
