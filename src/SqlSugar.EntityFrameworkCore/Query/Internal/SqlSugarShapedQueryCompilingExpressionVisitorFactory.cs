using Microsoft.EntityFrameworkCore.Query;

namespace SqlSugar.EntityFrameworkCore.Query.Internal;

/// <summary>
/// SqlSugar Provider 的查询整形编译访问器工厂占位实现。
/// 本 Provider 在 <c>IQueryCompiler</c> 层接管查询，不会走到 EF Core 的编译管线。
/// </summary>
internal sealed class SqlSugarShapedQueryCompilingExpressionVisitorFactory
    : IShapedQueryCompilingExpressionVisitorFactory
{
    /// <inheritdoc />
    public ShapedQueryCompilingExpressionVisitor Create(QueryCompilationContext queryCompilationContext)
        => throw new NotSupportedException("SqlSugar Provider 由 IQueryCompiler 直接接管查询，不使用 EF Core 查询编译管线。");
}
