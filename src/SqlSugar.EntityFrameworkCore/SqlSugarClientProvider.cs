using System.Text.RegularExpressions;

using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;

using SqlSugar;

namespace SqlSugar.EntityFrameworkCore;

/// <summary>
/// 每个 DbContext 作用域内共享的 <see cref="SqlSugarClient"/> 提供者。
/// 延迟创建，使未真正发起查询的 DbContext 不产生数据库连接。
/// </summary>
public sealed class SqlSugarClientProvider : IDisposable
{
    private readonly ICurrentDbContext _currentDbContext;
    private SqlSugarClient? _client;
    private bool _usesExternalConnection;

    public SqlSugarClientProvider(ICurrentDbContext currentDbContext) => _currentDbContext = currentDbContext;

    /// <summary>当前作用域的 SqlSugar 客户端。</summary>
    public SqlSugarClient Client => _client ??= CreateClient();

    /// <summary>用户配置的原始数据库类型（SqlSugar 会把 Doris 等内部改写为 MySql，写入路径需要原始值）。</summary>
    public global::SqlSugar.DbType DbType { get; private set; } = global::SqlSugar.DbType.Sqlite;

    /// <inheritdoc />
    public void Dispose()
    {
        var client = _client;
        _client = null;

        if (client is null)
        {
            return;
        }

        // 采用外部连接时：连接由调用方持有（可能还有外部事务），**不能** dispose 客户端，
        // 否则会关闭调用方的连接、提前结束其事务。
        if (_usesExternalConnection)
        {
            return;
        }

        try
        {
            client.Dispose();
        }
        catch (Exception)
        {
            // SqlSugar 在连接已自动关闭时释放会抛异常（AdoProvider 内部空引用），
            // 此处忽略：自动关闭模式下连接已回收，不影响正确性。
        }
    }

    /// <summary>探针：SQL 日志钩子被调用次数（诊断用）。</summary>
    internal static int SqlLogHookInvocations;

    private SqlSugarClient CreateClient()
    {
        var options = _currentDbContext.Context.GetService<IDbContextOptions>();
        var extension = options.FindExtension<SqlSugarOptionsExtension>()
                        ?? throw new InvalidOperationException("DbContext 尚未配置 SqlSugar Provider，请先调用 UseSqlSugar(connectionString)。");
        DbType = extension.DbType;

        // 把 EF Core 模型的表名/列名映射应用到 SqlSugar
        var externalServices = new ConfigureExternalServices();
        SqlSugarModelMapping.Create(_currentDbContext.Context.Model, extension.DbType).Apply(externalServices);

        var client = new SqlSugarClient(new ConnectionConfig
        {
            // ConfigId 进 SqlSugar 全局 EntityInfo 缓存 key：按 DbContext 类型 + 数据库类型分区，
            // 同一 CLR 实体类型在不同上下文或不同数据库（列类型/方言不同）不再互相覆盖。
            ConfigId = $"{_currentDbContext.Context.GetType().Name}_{extension.DbType}",
            ConnectionString = EnsureForeignKeyEnforcement(extension),
            DbType = extension.DbType,
            IsAutoCloseConnection = extension.Connection is null
                                    && extension.IsAutoCloseConnection
                                    && !SqlSugarDialect.RequiresSqlTransactionStatements(extension.DbType),
            ConfigureExternalServices = externalServices,
            // 模型里**所有**枚举都走字符串值转换时，让 SqlSugar 自己按字符串写入/读取/绑定参数：
            // 否则它按属性类型把枚举强转成数字，插入就必须“先写原值、再补一条 UPDATE 写字符串”（且严格库会因类型不符报错）。
            // 见 SqlSugarUpdateExecutor：只有 DateTime→UTC 这类 SqlSugar 不认的转换才需事后补写。
            MoreSettings = new ConnMoreSettings
            {
                TableEnumIsString = SqlSugarValueConversion.AllEnumsMapToString(_currentDbContext.Context.Model)
            }
        });

        // 达梦/人大金仓默认把表名自动转大写，与 EF 模型里的 quoted 小写表名不一致 → 只针对这两家关闭自动大写。
        if (extension.DbType is global::SqlSugar.DbType.Dm or global::SqlSugar.DbType.Kdbndp)
        {
            client.CurrentConnectionConfig.MoreSettings!.IsAutoToUpper = false;
        }

        // 人大金仓官方建议 R6 Oracle 模式；SqlSugar 需显式匹配，否则系统表/DDL 会错配。
        if (extension.DbType == global::SqlSugar.DbType.Kdbndp)
        {
            client.CurrentConnectionConfig.MoreSettings!.DatabaseModel = global::SqlSugar.DbType.Oracle;
        }

        // GaussDB/openGauss 用 Npgsql 连接时，SqlSugar 默认发出的 nvarchar 类型服务端不认，需禁用。
        if (extension.DbType is global::SqlSugar.DbType.GaussDB or global::SqlSugar.DbType.OpenGauss)
        {
            client.CurrentConnectionConfig.MoreSettings!.DisableNvarchar = true;
        }

        // Doris 不认 nvarchar 类型，需禁用。
        if (extension.DbType == global::SqlSugar.DbType.Doris)
        {
            client.CurrentConnectionConfig.MoreSettings!.DisableNvarchar = true;
        }

        // 采用外部连接（与 ADO.NET 共用）：连接由调用方持有/开关，Provider 不自动关闭。
        _usesExternalConnection = extension.Connection is not null;
        if (extension.Connection is { } externalConnection)
        {
            client.Ado.Connection = externalConnection;
        }

        WireSqlLogging(client, options);

        // Oracle 的绑定变量名有硬限制（≤30 字符、不能是保留字、不能以数字开头），
        // 而 SqlSugar 用“列名”当参数名（如 `:Key` 撞保留字）→ ORA-01745。执行前统一改名为 `:p0/:p1/…` 并同步改写 SQL。
        if (extension.DbType == global::SqlSugar.DbType.Oracle)
        {
            client.Aop.OnExecutingChangeSql = (sql, parameters) =>
            {
                if (parameters is null || parameters.Length == 0)
                {
                    return new KeyValuePair<string, SugarParameter[]>(sql, parameters!);
                }

                for (var index = 0; index < parameters.Length; index++)
                {
                    var original = parameters[index].ParameterName;
                    if (string.IsNullOrEmpty(original))
                    {
                        continue;
                    }

                    // 按参数**自身的前缀**（可能是 : 或 @）改名，并确认 SQL 里确实存在这个名字（否则不动，避免名字与 SQL 失配）。
                    var prefix = char.IsLetterOrDigit(original[0]) ? string.Empty : original[..1];
                    var safeName = $"{prefix}p{index}";
                    var pattern = $@"(?<![\w]){Regex.Escape(original)}(?![\w])";
                    if (original == safeName || !Regex.IsMatch(sql, pattern))
                    {
                        continue;
                    }

                    parameters[index].ParameterName = safeName;
                    sql = Regex.Replace(sql, pattern, safeName);
                }

                return new KeyValuePair<string, SugarParameter[]>(sql, parameters);
            };
        }

        return client;
    }

    /// <summary>SQLite 默认**不强制**外键（需每个连接开 <c>foreign_keys</c>）：外部连接直接下 pragma；自建连接在连接串加 <c>Foreign Keys=True</c>（Microsoft.Data.Sqlite 在每次打开时应用）。</summary>
    private static string EnsureForeignKeyEnforcement(SqlSugarOptionsExtension extension)
    {
        var connectionString = extension.ConnectionString ?? string.Empty;

        if (!SqlSugarDialect.RequiresForeignKeyEnforcement(extension.DbType))
        {
            return connectionString;
        }

        if (extension.Connection is Microsoft.Data.Sqlite.SqliteConnection sqlite)
        {
            using var command = sqlite.CreateCommand();
            command.CommandText = SqlSugarDialect.SqliteForeignKeyPragma;
            command.ExecuteNonQuery();
            return connectionString;
        }

        return connectionString.Contains(SqlSugarDialect.SqliteForeignKeysToken, StringComparison.OrdinalIgnoreCase)
            ? connectionString
            : connectionString.TrimEnd(';') + $";{SqlSugarDialect.SqliteForeignKeysToken}=True";
    }

    /// <summary>
    /// 把 SqlSugar 生成的 SQL 接到宿主的日志管线（Serilog 等）。
    /// </summary>
    /// <remarks>
    /// 说明：这是 **SqlSugar 侧** 的 SQL 日志（AOP），不是 EF 官方的
    /// <c>Executing/Executed DbCommand</c> 事件（后者需接入 EFCore.Relational，见 README 已知限制 #15），
    /// 但足以在排障时看到底层 SQL。参数值只在开启敏感数据日志时输出。
    /// </remarks>
    private void WireSqlLogging(SqlSugarClient client, IDbContextOptions options)
    {
        var logger = _currentDbContext.Context.GetService<ILoggerFactory>()
            .CreateLogger("SqlSugar.EntityFrameworkCore.Database.Command");
        var sensitive = options.FindExtension<CoreOptionsExtension>()?.IsSensitiveDataLoggingEnabled == true;

        client.Aop.OnLogExecuting = (sql, parameters) =>
        {
            Interlocked.Increment(ref SqlLogHookInvocations);

            // 用 Information 级记录：对齐 EFCore 的 Database.Command 默认级别；否则宿主默认配置（Information）下看不到。
            if (!logger.IsEnabled(LogLevel.Information))
            {
                return;
            }

            if (sensitive && parameters is { Length: > 0 })
            {
                var text = string.Join(", ", parameters.Select(parameter => $"{parameter.ParameterName}='{parameter.Value}'"));
                logger.LogInformation("Executing SqlSugar command: {Sql} [Parameters={Parameters}]", sql, text);
                return;
            }

            logger.LogInformation("Executing SqlSugar command: {Sql}", sql);
        };

        // SqlSugar 侧执行失败（连接/SQL 语法/映射等）也落到宿主日志，否则排障时看不到异常。
        client.Aop.OnError = exception =>
            logger.LogError(exception, "SqlSugar \u547d\u4ee4\u6267\u884c\u5931\u8d25\uff1a{Message}", exception.Message);
    }
}
