using System.Data.Common;

using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

using SugarDbType = SqlSugar.DbType;

namespace SqlSugar.EntityFrameworkCore;

/// <summary>
/// SqlSugar Provider 的 <see cref="RelationalOptionsExtension"/> 实现，负责保存连接配置并注册服务。
/// 支持两种配置：连接字符串（Provider 自建连接）或**外部 <see cref="DbConnection" />**（如与 ADO.NET 共用连接/事务）。
/// <para>
/// 继承 <see cref="RelationalOptionsExtension"/>（而非仅 <c>IDbContextOptionsExtension</c>）：
/// 使 <c>Database.IsRelational()</c> 为 true，从而让宿主级关系型约定（string 默认长度、枚举→字符串、
/// DateTime→UTC、BaseEntity 主键非生成等）与表名前缀约定同样作用到 SqlSugar 上下文，行为与其它关系型 Provider 对齐。
/// 服务注册仍只用 SqlSugar 自有实现（<see cref="SqlSugarServiceCollectionExtensions.AddEntityFrameworkSqlSugar"/>），
/// 不引入 EF 关系型默认服务栈。
/// </para>
/// </summary>
public sealed class SqlSugarOptionsExtension : RelationalOptionsExtension
{
    private DbContextOptionsExtensionInfo? _info;
    private readonly string _connectionString = string.Empty;
    private readonly DbConnection? _connection;

    /// <summary>构造。</summary>
    public SqlSugarOptionsExtension()
    {
    }

    private SqlSugarOptionsExtension(SqlSugarOptionsExtension copyFrom)
        : base(copyFrom)
    {
        _connectionString = copyFrom._connectionString;
        _connection = copyFrom._connection;
        DatabaseType = copyFrom.DatabaseType;
        IsAutoCloseConnection = copyFrom.IsAutoCloseConnection;
    }

    private SqlSugarOptionsExtension(
        SqlSugarOptionsExtension copyFrom,
        string? connectionString,
        DbConnection? connection,
        SugarDbType databaseType,
        bool isAutoCloseConnection)
        : this(copyFrom)
    {
        _connectionString = connectionString ?? string.Empty;
        _connection = connection;
        DatabaseType = databaseType;
        IsAutoCloseConnection = isAutoCloseConnection;
    }

    /// <inheritdoc />
    public override DbContextOptionsExtensionInfo Info => _info ??= new ExtensionInfo(this);

    /// <summary>连接字符串。</summary>
    public override string? ConnectionString => _connectionString;

    /// <summary>外部连接（非空时 Provider 采用它，且不自动关闭）。</summary>
    public override DbConnection? Connection => _connection;

    /// <summary>数据库类型（SqlSugar 的 <c>DbType</c>，新增方言无需改本库）。</summary>
    public SugarDbType DatabaseType { get; private set; } = SugarDbType.Sqlite;

    /// <summary>SqlSugar 数据库类型（库内使用的别名）。</summary>
    internal SugarDbType DbType => DatabaseType;

    /// <summary>是否自动开关连接。</summary>
    public bool IsAutoCloseConnection { get; private set; } = true;

    /// <inheritdoc />
    protected override RelationalOptionsExtension Clone() => new SqlSugarOptionsExtension(this);

    /// <summary>用连接字符串配置复制当前扩展。</summary>
    public SqlSugarOptionsExtension With(string connectionString, SugarDbType databaseType, bool isAutoCloseConnection)
        => new(this, connectionString, connection: null, databaseType, isAutoCloseConnection);

    /// <summary>用**外部连接**配置复制当前扩展（不自动关闭连接，连接由调用方持有）。</summary>
    public SqlSugarOptionsExtension With(DbConnection connection, SugarDbType databaseType)
        => new(this, connection.ConnectionString, connection, databaseType, isAutoCloseConnection: false);

    /// <inheritdoc />
    public override void ApplyServices(IServiceCollection services) => services.AddEntityFrameworkSqlSugar();

    /// <inheritdoc />
    public override void Validate(IDbContextOptions options)
    {
        if (Connection is null && string.IsNullOrWhiteSpace(ConnectionString))
        {
            throw new InvalidOperationException("未配置 SqlSugar 连接字符串，请先调用 UseSqlSugar(connectionString)。");
        }
    }

    private sealed class ExtensionInfo : DbContextOptionsExtensionInfo
    {
        public ExtensionInfo(SqlSugarOptionsExtension extension)
            : base(extension)
        {
        }

        private new SqlSugarOptionsExtension Extension => (SqlSugarOptionsExtension)base.Extension;

        public override bool IsDatabaseProvider => true;

        public override string LogFragment => $"using SqlSugar ({Extension.DbType}) ";

        public override int GetServiceProviderHashCode()
            => HashCode.Combine(Extension.DbType, Extension.IsAutoCloseConnection, Extension.Connection is not null);

        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other)
            => other is ExtensionInfo info
               && info.Extension.DbType == Extension.DbType
               && info.Extension.IsAutoCloseConnection == Extension.IsAutoCloseConnection
               && (info.Extension.Connection is not null) == (Extension.Connection is not null);

        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo)
        {
            ArgumentNullException.ThrowIfNull(debugInfo);
            debugInfo["SqlSugar:DbType"] = Extension.DbType.ToString();
            debugInfo["SqlSugar:IsAutoCloseConnection"] = Extension.IsAutoCloseConnection.ToString();
        }
    }
}
