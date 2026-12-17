using Microsoft.EntityFrameworkCore.Query;

namespace SqlSugar.EntityFrameworkCore.Query.Internal;

/// <summary>
/// 最小 <see cref="IQueryContextFactory"/>：让 <c>EF.CompileQuery/CompileAsyncQuery</c> 能创建 <see cref="QueryContext"/>。
/// 本 Provider 在 <c>IQueryCompiler</c> 处接管查询（见 <c>SqlSugarQueryCompiler.CreateCompiledQuery</c>），
/// 因此编译查询并不走 EF 的翻译/编译管线；这里只需提供 EF 期望的上下文工厂，避免出现
/// “Unable to resolve service for type 'IQueryContextFactory'”这类误导性错误。
/// </summary>
internal sealed class SqlSugarQueryContextFactory(QueryContextDependencies dependencies) : IQueryContextFactory
{
    public QueryContext Create() => new SqlSugarQueryContext(dependencies);
}

/// <summary>平凡的 <see cref="QueryContext"/> 子类（抽象类但无抽象成员；本 Provider 不经过 EF 的查询管线）。</summary>
internal sealed class SqlSugarQueryContext(QueryContextDependencies dependencies) : QueryContext(dependencies);
