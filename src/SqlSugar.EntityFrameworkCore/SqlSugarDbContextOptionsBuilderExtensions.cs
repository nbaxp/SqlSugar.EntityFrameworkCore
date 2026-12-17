using System.Data.Common;

using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

using SugarDbType = SqlSugar.DbType;

namespace SqlSugar.EntityFrameworkCore;

/// <summary>
/// <c>UseSqlSugar()</c>：把 SqlSugar 注册为 EF Core 的底层数据库实现。
/// </summary>
public static class SqlSugarDbContextOptionsBuilderExtensions
{
    /// <summary>
    /// 使用 SqlSugar 作为数据库实现。
    /// </summary>
    /// <param name="optionsBuilder">EF Core 选项构建器。</param>
    /// <param name="connectionString">连接字符串。</param>
    /// <param name="dbType">SqlSugar 数据库类型。</param>
    /// <param name="isAutoCloseConnection">是否自动开关连接（默认开启）。</param>
    public static DbContextOptionsBuilder UseSqlSugar(
        this DbContextOptionsBuilder optionsBuilder,
        string connectionString,
        SugarDbType dbType = SugarDbType.Sqlite,
        bool isAutoCloseConnection = true)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        var extension = optionsBuilder.Options.FindExtension<SqlSugarOptionsExtension>() ?? new SqlSugarOptionsExtension();
        ((IDbContextOptionsBuilderInfrastructure)optionsBuilder)
            .AddOrUpdateExtension(extension.With(connectionString, dbType, isAutoCloseConnection));

        return optionsBuilder;
    }

    /// <summary>
    /// 使用 SqlSugar 作为数据库实现（强类型选项构建器重载）。
    /// </summary>
    public static DbContextOptionsBuilder<TContext> UseSqlSugar<TContext>(
        this DbContextOptionsBuilder<TContext> optionsBuilder,
        string connectionString,
        SugarDbType dbType = SugarDbType.Sqlite,
        bool isAutoCloseConnection = true)
        where TContext : DbContext
    {
        UseSqlSugar((DbContextOptionsBuilder)optionsBuilder, connectionString, dbType, isAutoCloseConnection);
        return optionsBuilder;
    }

    /// <summary>
    /// 使用 SqlSugar 作为数据库实现，并采用**外部 <see cref="DbConnection" />**
    /// （与 ADO.NET 共用同一连接/事务；连接由调用方持有，Provider 不自动关闭）。
    /// </summary>
    public static DbContextOptionsBuilder UseSqlSugar(
        this DbContextOptionsBuilder optionsBuilder,
        DbConnection connection,
        SugarDbType dbType = SugarDbType.Sqlite)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);
        ArgumentNullException.ThrowIfNull(connection);

        var extension = optionsBuilder.Options.FindExtension<SqlSugarOptionsExtension>() ?? new SqlSugarOptionsExtension();
        ((IDbContextOptionsBuilderInfrastructure)optionsBuilder)
            .AddOrUpdateExtension(extension.With(connection, dbType));

        return optionsBuilder;
    }

    /// <summary>使用外部 <see cref="DbConnection" />（强类型选项构建器重载）。</summary>
    public static DbContextOptionsBuilder<TContext> UseSqlSugar<TContext>(
        this DbContextOptionsBuilder<TContext> optionsBuilder,
        DbConnection connection,
        SugarDbType dbType = SugarDbType.Sqlite)
        where TContext : DbContext
    {
        UseSqlSugar((DbContextOptionsBuilder)optionsBuilder, connection, dbType);
        return optionsBuilder;
    }
}
