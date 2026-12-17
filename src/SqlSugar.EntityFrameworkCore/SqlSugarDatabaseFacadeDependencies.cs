using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Storage.Internal;

namespace SqlSugar.EntityFrameworkCore;

/// <summary>
/// <see cref="IRelationalDatabaseFacadeDependencies" /> 的实现：在 EF 默认的非关系型
/// <see cref="DatabaseFacadeDependencies" /> 之上补齐关系型三件套（连接 / 原始 SQL 命令构建器 / 命令日志），
/// 使 <c>Database.GetConnectionString()</c> / <c>Database.GetDbConnection()</c> 等关系型 Facade API 可用。
/// </summary>
internal sealed record SqlSugarDatabaseFacadeDependencies : DatabaseFacadeDependencies, IRelationalDatabaseFacadeDependencies
{
    /// <summary>构造。</summary>
    public SqlSugarDatabaseFacadeDependencies(
        IDbContextTransactionManager transactionManager,
        IDatabaseCreator databaseCreator,
        IExecutionStrategy executionStrategy,
        IExecutionStrategyFactory executionStrategyFactory,
        IEnumerable<IDatabaseProvider> databaseProviders,
        IRelationalCommandDiagnosticsLogger commandLogger,
        IConcurrencyDetector concurrencyDetector,
        ICoreSingletonOptions coreOptions,
        IAsyncQueryProvider queryProvider,
        IAdHocMapper adHocMapper,
        ITypeMappingSource typeMappingSource,
        IRelationalConnection relationalConnection,
        IRawSqlCommandBuilder rawSqlCommandBuilder)
        : base(
            transactionManager,
            databaseCreator,
            executionStrategy,
            executionStrategyFactory,
            databaseProviders,
            commandLogger,
            concurrencyDetector,
            coreOptions,
            queryProvider,
            adHocMapper,
            typeMappingSource)
    {
        RelationalConnection = relationalConnection;
        RawSqlCommandBuilder = rawSqlCommandBuilder;
    }

    /// <inheritdoc />
    public IRelationalConnection RelationalConnection { get; }

    /// <inheritdoc />
    public IRawSqlCommandBuilder RawSqlCommandBuilder { get; }

    IRelationalCommandDiagnosticsLogger IRelationalDatabaseFacadeDependencies.CommandLogger
        => (IRelationalCommandDiagnosticsLogger)base.CommandLogger;
}
