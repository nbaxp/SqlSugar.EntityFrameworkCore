using System.Diagnostics;

using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Diagnostics.Internal;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.Internal;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.ValueGeneration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

using SqlSugar.EntityFrameworkCore.Query.Internal;

namespace SqlSugar.EntityFrameworkCore;

/// <summary>
/// SqlSugar Provider 的 EF Core 服务注册。
/// </summary>
public static class SqlSugarServiceCollectionExtensions
{
    /// <summary>
    /// 注册 SqlSugar Provider 所需的 EF Core 服务。
    /// </summary>
    public static IServiceCollection AddEntityFrameworkSqlSugar(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        new EntityFrameworkServicesBuilder(services).TryAddCoreServices();

        // 用 SqlSugar 版本的查询编译器覆盖 EF Core 默认实现（后注册者优先）。
        services.AddScoped<IQueryCompiler, SqlSugarQueryCompiler>();

        // 整型“存储生成”主键需要临时值生成器（关系型 Provider 由 Relational 实现提供，非关系型需自备）。
        services.AddScoped<IValueGeneratorSelector, SqlSugarValueGeneratorSelector>();

        // Provider 必须提供的非关系型服务。
        services.TryAddSingleton<IDatabaseProvider, SqlSugarDatabaseProvider>();
        services.TryAddSingleton<LoggingDefinitions, SqlSugarLoggingDefinitions>();
        services.TryAddScoped<IDatabase, SqlSugarDatabase>();
        services.TryAddScoped<SqlSugarDatabaseCreator>();
        services.TryAddScoped<IDatabaseCreator>(serviceProvider => serviceProvider.GetRequiredService<SqlSugarDatabaseCreator>());
        services.TryAddScoped<SqlSugarTransactionManager>();
        services.TryAddScoped<IDbContextTransactionManager>(serviceProvider => serviceProvider.GetRequiredService<SqlSugarTransactionManager>());
        services.TryAddSingleton<ITypeMappingSource, SqlSugarTypeMappingSource>();
        services.TryAddScoped<SqlSugarClientProvider>();
        // 让 EF.CompileQuery/CompileAsyncQuery 能创建 QueryContext（否则报“无法解析 IQueryContextFactory”的误导性错误）
        services.TryAddScoped<IQueryContextFactory, SqlSugarQueryContextFactory>();
        services.TryAddScoped<IQueryableMethodTranslatingExpressionVisitorFactory, SqlSugarQueryableMethodTranslatingExpressionVisitorFactory>();
        services.TryAddScoped<IShapedQueryCompilingExpressionVisitorFactory, SqlSugarShapedQueryCompilingExpressionVisitorFactory>();

        // 把 SqlSugar 连接暴露为 EF 的关系型 Facade 服务：
        // 使 Database.GetConnectionString() / GetDbConnection() 等关系型 API 可用（而非报“非关系型 Provider”）。
        services.TryAddScoped<IRelationalConnection, SqlSugarRelationalConnection>();
        services.TryAddScoped<IRelationalDatabaseCreator, SqlSugarRelationalDatabaseCreator>();
        services.TryAddScoped<IRawSqlCommandBuilder, SqlSugarRawSqlCommandBuilder>();
        services.TryAddScoped<IRelationalCommandDiagnosticsLogger>(serviceProvider => new RelationalCommandDiagnosticsLogger(
            serviceProvider.GetRequiredService<ILoggerFactory>(),
            serviceProvider.GetRequiredService<ILoggingOptions>(),
            serviceProvider.GetRequiredService<DiagnosticSource>(),
            serviceProvider.GetRequiredService<LoggingDefinitions>(),
            serviceProvider.GetRequiredService<IDbContextLogger>(),
            serviceProvider.GetRequiredService<IDbContextOptions>(),
            serviceProvider.GetService<IInterceptors>()));

        // 覆盖 EF 默认的非关系型 IDatabaseFacadeDependencies（后注册者优先）。
        services.AddScoped<IDatabaseFacadeDependencies, SqlSugarDatabaseFacadeDependencies>();

        return services;
    }
}
