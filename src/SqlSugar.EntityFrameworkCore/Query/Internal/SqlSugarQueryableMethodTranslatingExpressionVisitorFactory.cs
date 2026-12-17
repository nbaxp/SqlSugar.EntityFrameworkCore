using Microsoft.EntityFrameworkCore.Query;

namespace SqlSugar.EntityFrameworkCore.Query.Internal;

/// <summary>
/// SqlSugar Provider 的查询翻译访问器工厂占位实现。
/// 本 Provider 在 <c>IQueryCompiler</c> 层接管查询，不会走到 EF Core 的翻译管线。
/// </summary>
internal sealed class SqlSugarQueryableMethodTranslatingExpressionVisitorFactory
    : IQueryableMethodTranslatingExpressionVisitorFactory
{
    /// <inheritdoc />
    public QueryableMethodTranslatingExpressionVisitor Create(QueryCompilationContext queryCompilationContext)
        => throw new NotSupportedException("SqlSugar Provider 由 IQueryCompiler 直接接管查询，不使用 EF Core 查询翻译管线。");
}
