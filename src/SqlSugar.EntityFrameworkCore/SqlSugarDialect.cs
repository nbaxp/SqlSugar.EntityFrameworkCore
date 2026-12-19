using System.Reflection;
using System.Security.Cryptography;
using System.Text;

using SqlSugar;

namespace SqlSugar.EntityFrameworkCore;

/// <summary>
/// 各数据库的**差异点集中于此**（本库唯一允许出现数据库特定代码的地方）：
/// 标识符引号与长度上限、建库/外键能力、SQLite 的外键强制与整表重建。
/// </summary>
internal static class SqlSugarDialect
{
    /// <summary>取 SqlSugar 的标识符翻译器（内部类型强转集中于此，与建表/DDL 复用同一实例）。</summary>
    public static ISqlBuilder GetSqlBuilder(SqlSugarClient client)
        => ((DbMaintenanceProvider)client.DbMaintenance).SqlBuilder;

    /// <summary>标识符引号（与 SqlSugar 各家 Builder 一致：MySql 反引号，SqlServer 方括号，其余双引号）。</summary>
    public static string QuoteIdentifier(string name, global::SqlSugar.DbType dbType) => dbType switch
    {
        global::SqlSugar.DbType.MySql => $"`{name}`",
        global::SqlSugar.DbType.SqlServer => $"[{name}]",
        _ => $"\"{name}\"",
    };

    private static long _dorisIdentitySeed = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    /// <summary>是否是需要升宽为 bigint 的窄整型（Doris 的 AUTO_INCREMENT 列必须是 BIGINT，int/short/byte 等不满足）。</summary>
    public static bool IsNarrowInteger(Type clrType) => clrType is not null && (
        clrType == typeof(int) || clrType == typeof(short) || clrType == typeof(byte)
        || clrType == typeof(sbyte) || clrType == typeof(uint) || clrType == typeof(ushort));

    /// <summary>Doris 既不支持 LAST_INSERT_ID，MySqlConnector 也读不到 OK 包里的 insert id，需由客户端生成主键。</summary>
    public static bool NeedsClientGeneratedIdentity(global::SqlSugar.DbType dbType)
        => dbType == global::SqlSugar.DbType.Doris;

    /// <summary>
    /// Doris 的 MySqlConnector 驱动事务 API 不会真正回滚显式 WRITE；需固定连接并直接执行 BEGIN/COMMIT/ROLLBACK。
    /// </summary>
    public static bool RequiresSqlTransactionStatements(global::SqlSugar.DbType dbType)
        => dbType == global::SqlSugar.DbType.Doris;

    /// <summary>
    /// 生成 Doris 整型主键：以秒级时间戳起步，进程内递增。Doris 会原样保留用户提供的非 null 自增列值。
    /// 多进程同时写同一张表时仍需由业务保证主键空间不冲突。
    /// </summary>
    public static object NextDorisIdentity(Type clrType)
    {
        var value = Interlocked.Increment(ref _dorisIdentitySeed);
        if (clrType == typeof(long))
        {
            return value;
        }

        if (clrType == typeof(int))
        {
            return unchecked((int)value);
        }

        if (clrType == typeof(short))
        {
            return unchecked((short)value);
        }

        if (clrType == typeof(byte))
        {
            return unchecked((byte)value);
        }

        if (clrType == typeof(sbyte))
        {
            return unchecked((sbyte)value);
        }

        if (clrType == typeof(uint))
        {
            return unchecked((uint)value);
        }

        if (clrType == typeof(ushort))
        {
            return unchecked((ushort)value);
        }

        throw new NotSupportedException($"Doris 不支持类型 {clrType.Name} 的客户端主键生成。");
    }

    /// <summary>标识符名上限 63（MySQL 64 / PostgreSQL 63 / SqlServer 128 的安全上界）；超长则截断 + 短哈希保证唯一。</summary>
    public static string LimitIdentifier(string name, int maxLength = 63)
    {
        if (name.Length <= maxLength)
        {
            return name;
        }

        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(name)))[..8];
        return string.Concat(name.AsSpan(0, maxLength - 9), "_", hash);
    }

    /// <summary>
    /// 库不存在时是否需要显式建库（SQLite 连接即建文件 → 否；服务型库如 MySQL → 是）。
    /// 达梦、Oracle 不支持运行时 CREATE DATABASE（只支持 CREATE SCHEMA/CREATE USER），库必须预先存在 → 否。
    /// </summary>
    public static bool RequiresExplicitDatabaseCreation(global::SqlSugar.DbType dbType)
        => dbType is not global::SqlSugar.DbType.Sqlite
           and not global::SqlSugar.DbType.Dm
           and not global::SqlSugar.DbType.Oracle;

    /// <summary>从 SQLite 连接串取 DataSource（兼容 <c>DataSource=</c> / <c>Data Source=</c>，忽略大小写与空白）。</summary>
    public static string? TryGetSqliteDataSource(string? connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return null;
        }

        foreach (var segment in connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = segment.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            var key = segment[..eq].Trim();
            if (key.Equals("DataSource", StringComparison.OrdinalIgnoreCase)
                || key.Equals("Data Source", StringComparison.OrdinalIgnoreCase))
            {
                return segment[(eq + 1)..].Trim();
            }
        }

        return null;
    }

    /// <summary>是否支持 <c>ALTER TABLE ... ADD CONSTRAINT</c> 补外键（SQLite 不支持 → 需重建表）。</summary>
    public static bool SupportsAlterTableAddForeignKey(global::SqlSugar.DbType dbType)
        => dbType != global::SqlSugar.DbType.Sqlite;

    /// <summary>是否需要为连接开启外键强制（仅 SQLite 默认关闭）。</summary>
    public static bool RequiresForeignKeyEnforcement(global::SqlSugar.DbType dbType)
        => dbType == global::SqlSugar.DbType.Sqlite;

    /// <summary>SQLite 连接级开启外键强制的 pragma。</summary>
    public const string SqliteForeignKeyPragma = "PRAGMA foreign_keys = ON";

    /// <summary>SQLite 连接串中开启外键的键名（Microsoft.Data.Sqlite 每次打开时应用）。</summary>
    public const string SqliteForeignKeysToken = "Foreign Keys";

    /// <summary>
    /// 服务型库的建库 SQL（MySQL 用）。SqlSugar 的 MySQL 建库模板硬编码 <c>utf8 COLLATE utf8_general_ci</c>，
    /// 而 **OceanBase 等不认 <c>utf8_general_ci</c>（会挂住）**；这里改用 utf8mb4（对真 MySQL 也是更好的默认）。
    /// </summary>
    public static string? CreateDatabaseSql(global::SqlSugar.DbType dbType, string quotedDatabaseName) => dbType switch
    {
        // MySQL 的“真 utf8” = utf8mb4 + utf8mb4_unicode_ci（MySQL 8 自带的 utf8mb4_0900_ai_ci 行为有差异）。
        global::SqlSugar.DbType.MySql => $"CREATE DATABASE {quotedDatabaseName} CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci",
        _ => null,
    };

    /// <summary>从连接串里去掉库名（<c>Database=</c>/<c>Initial Catalog=</c>）——建库前需先连到“服务器”而非“库”。</summary>
    public static string StripDatabase(string connectionString)
        => System.Text.RegularExpressions.Regex.Replace(connectionString, "(?i)\\b(Database|Initial Catalog)\\s*=\\s*[^;]*;?", string.Empty);

    /// <summary>
    /// “不限长字符串”的列类型。**SQL Server 的 <c>text</c> 已弃用且不能用 <c>=</c> 比较**（“text and nvarchar are incompatible”），须用 <c>nvarchar(max)</c>。
    /// </summary>
    public static string UnlimitedStringType(global::SqlSugar.DbType dbType) => dbType switch
    {
        global::SqlSugar.DbType.SqlServer => "nvarchar(max)",
        global::SqlSugar.DbType.MySql => "longtext",
        global::SqlSugar.DbType.Oracle or global::SqlSugar.DbType.Dm => "clob",
        _ => "text",
    };

    /// <summary>
    /// 字符串列类型。**SQL Server 默认的 <c>string</c> 列是 <c>varchar</c>（非 Unicode）→ 中文乱码**，
    /// 故这里显式用 <c>nvarchar</c>（有长度用 <c>nvarchar(N)</c>，无长度用 <c>nvarchar(max)</c>）。其余库沿用原有行为。
    /// </summary>
    public static string StringColumnType(global::SqlSugar.DbType dbType, int? maxLength)
    {
        var bounded = maxLength is { } length && length > 0;
        return dbType switch
        {
            global::SqlSugar.DbType.SqlServer => bounded ? $"nvarchar({maxLength})" : "nvarchar(max)",
            // Oracle 没有 text/nvarchar(max)：有长度用 varchar2(N)，不限长用 clob（AL32UTF8 库下 varchar2 即 Unicode）。
            global::SqlSugar.DbType.Oracle => bounded ? $"varchar2({maxLength})" : "clob",
            global::SqlSugar.DbType.Dm => bounded ? $"varchar({maxLength})" : "clob",
            _ => bounded ? $"varchar({maxLength})" : UnlimitedStringType(dbType),
        };
    }

    /// <summary>库里是否已有**任意**表（EF <c>HasTables</c> 语义：与当前模型无关）。</summary>
    public static bool HasAnyTable(SqlSugarClient client)
        => client.CurrentConnectionConfig.DbType == global::SqlSugar.DbType.Sqlite
            ? client.Ado.GetInt(SqliteHasAnyTableSql) > 0
            : client.DbMaintenance.GetTableInfoList(false).Count > 0;

    /// <summary>SQLite 判断“是否已有任意表”的查询（排除 sqlite 内部表）。</summary>
    private const string SqliteHasAnyTableSql = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'";

    private static readonly MethodInfo? EntityColumnToDbColumnMethod =
        typeof(CodeFirstProvider).GetMethod("EntityColumnToDbColumn", BindingFlags.NonPublic | BindingFlags.Instance);

    private static readonly MethodInfo? GetCreateTableSqlMethod =
        typeof(DbMaintenanceProvider).GetMethod("GetCreateTableSql", BindingFlags.NonPublic | BindingFlags.Instance);

    /// <summary>
    /// 复刻 SqlSugar 的建表 SQL，并在 <c>$PrimaryKey</c> 槽位（表级约束尾巴）追加额外表级约束（如 FK）。
    /// 按数据库方言分发 <c>$PrimaryKey</c> 规则：SQLite（剥列内联 PK + 拼表级 <c>Primary key</c>）/ 其余（MySql 式：有主键则拼 <c>, Primary key(...)</c>）。
    /// 依赖 SqlSugar 的 protected API（版本耦合）——已有特征化护栏。
    /// </summary>
    public static string BuildCreateTableSql(
        SqlSugarClient client,
        Type clrType,
        IReadOnlyList<string> extraTableConstraints,
        IReadOnlyDictionary<string, string> columnDefaults)
        => client.CurrentConnectionConfig.DbType == global::SqlSugar.DbType.Sqlite
            ? BuildSqliteCreateTableSql(client, clrType, extraTableConstraints, columnDefaults)
            : BuildPrimaryKeyClauseCreateTableSql(client, clrType, extraTableConstraints, columnDefaults);

    /// <summary>
    /// 【SQLite】复刻 SqlSugar 的建表 SQL，并在 <c>$PrimaryKey</c> 槽位（表级约束尾巴）追加额外表级约束（如 FK）。
    /// 复刻规则：过滤 <c>IsIgnore==false</c> 的列、主键优先、复合主键拼 <c>Primary key(...)</c>。
    /// </summary>
    public static string BuildSqliteCreateTableSql(
        SqlSugarClient client,
        Type clrType,
        IReadOnlyList<string> extraTableConstraints,
        IReadOnlyDictionary<string, string> columnDefaults)
    {
        var entityColumnToDbColumn = EntityColumnToDbColumnMethod
            ?? throw new NotSupportedException("SqlSugar 内部方法 CodeFirstProvider.EntityColumnToDbColumn 未找到（版本不兼容），无法生成建表 SQL。");
        var getCreateTableSql = GetCreateTableSqlMethod
            ?? throw new NotSupportedException("SqlSugar 内部方法 DbMaintenanceProvider.GetCreateTableSql 未找到（版本不兼容），无法生成建表 SQL。");

        var codeFirst = (CodeFirstProvider)client.CodeFirst;
        var dbMaintenance = (DbMaintenanceProvider)client.DbMaintenance;
        var entityInfo = client.EntityMaintenance.GetEntityInfo(clrType);
        var tableName = client.EntityMaintenance.GetTableName(clrType);
        var columns = entityInfo.Columns
            .Where(column => !column.IsIgnore)
            .OrderBy(column => column.IsPrimarykey ? 0 : 1)
            .Select(column => InvokeReflected<DbColumnInfo>(entityColumnToDbColumn, codeFirst, [entityInfo, tableName, column]))
            .ToList();
        var sql = InvokeReflected<string>(getCreateTableSql, dbMaintenance, [tableName, columns]);

        // 复刻 SqliteDbMaintenance.CreateTable 的 $PrimaryKey 规则：>1 主键时剥除列内联 PRIMARY KEY，改拼表级 Primary key(...)
        string? primaryKeyInfo = null;
        if (columns.Count(column => column.IsPrimarykey) > 1)
        {
            sql = sql.Replace("PRIMARY KEY AUTOINCREMENT", "").Replace("PRIMARY KEY", "");
            primaryKeyInfo = string.Format(
                ",\r\n Primary key({0})",
                string.Join(",", columns.Where(column => column.IsPrimarykey).Select(column => dbMaintenance.SqlBuilder.GetTranslationColumnName(column.DbColumnName)))).Replace("`", "\"");
        }

        var constraints = primaryKeyInfo + string.Concat(extraTableConstraints.Select(clause => ", " + clause));
        sql = sql.Replace("$PrimaryKey", constraints);
        return AppendColumnDefaults(sql, columns, columnDefaults);
    }

    /// <summary>非 SQLite（MySql 式）：有主键则拼 <c>, Primary key(...)</c>（与 MySqlDbMaintenance.CreateTable 一致，不剥列内联 PK）。</summary>
    private static string BuildPrimaryKeyClauseCreateTableSql(
        SqlSugarClient client,
        Type clrType,
        IReadOnlyList<string> extraTableConstraints,
        IReadOnlyDictionary<string, string> columnDefaults)
    {
        var entityColumnToDbColumn = EntityColumnToDbColumnMethod
            ?? throw new NotSupportedException("SqlSugar 内部方法 CodeFirstProvider.EntityColumnToDbColumn 未找到（版本不兼容），无法生成建表 SQL。");
        var getCreateTableSql = GetCreateTableSqlMethod
            ?? throw new NotSupportedException("SqlSugar 内部方法 DbMaintenanceProvider.GetCreateTableSql 未找到（版本不兼容），无法生成建表 SQL。");

        var codeFirst = (CodeFirstProvider)client.CodeFirst;
        var dbMaintenance = (DbMaintenanceProvider)client.DbMaintenance;
        var entityInfo = client.EntityMaintenance.GetEntityInfo(clrType);
        var tableName = client.EntityMaintenance.GetTableName(clrType);
        var columns = entityInfo.Columns
            .Where(column => !column.IsIgnore)
            .OrderBy(column => column.IsPrimarykey ? 0 : 1)
            .Select(column => InvokeReflected<DbColumnInfo>(entityColumnToDbColumn, codeFirst, [entityInfo, tableName, column]))
            .ToList();
        var sql = InvokeReflected<string>(getCreateTableSql, dbMaintenance, [tableName, columns]);

        string? primaryKeyInfo = null;
        if (columns.Any(column => column.IsPrimarykey))
        {
            primaryKeyInfo = string.Format(
                ", Primary key({0})",
                string.Join(",", columns.Where(column => column.IsPrimarykey).Select(column => dbMaintenance.SqlBuilder.GetTranslationColumnName(column.DbColumnName))));
        }

        var constraints = primaryKeyInfo + string.Concat(extraTableConstraints.Select(clause => ", " + clause));
        sql = sql.Replace("$PrimaryKey", constraints);
        return AppendColumnDefaults(sql, columns, columnDefaults);
    }

    /// <summary>
    /// 在列定义行就地追加 <c>DEFAULT &lt;字面量&gt;</c>。SqlSugar 5.1.4 的 DDL 模板不渲染 DefaultValue，
    /// 故按列名精确锚定到该列的定义行插入——不使用正则扫描整段 SQL。列名经 SqlBuilder 翻译，与建表一致。
    /// </summary>
    private static string AppendColumnDefaults(
        string sql,
        IReadOnlyList<DbColumnInfo> columns,
        IReadOnlyDictionary<string, string> columnDefaults)
    {
        if (columnDefaults.Count == 0)
        {
            return sql;
        }

        var rendered = sql;
        foreach (var column in columns)
        {
            if (column.DbColumnName is not { } columnName
                || !columnDefaults.TryGetValue(columnName, out var literal))
            {
                continue;
            }

            rendered = AppendDefaultToColumnLine(rendered, columnName, literal);
        }

        return rendered;
    }

    private static string AppendDefaultToColumnLine(string sql, string columnName, string literal)
    {
        var lines = sql.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.TrimStart();
            // 列定义行以带引号的列名开头（"Qty" / `Qty` / [Qty]）——剥掉引号后用物理列名精确锚定，
            // 不依赖 SqlBuilder 的引号风格（SQLite 建表模板会把反引号换成双引号）。
            var nameStart = trimmed.IndexOf(columnName, StringComparison.OrdinalIgnoreCase);
            if (nameStart < 0 || !IsQuotedColumnStart(trimmed, nameStart, columnName.Length))
            {
                continue;
            }

            // 列定义行形如 `"Qty" integer NOT NULL  ,` 或 `"Amount" numeric(18,2) NOT NULL  ,`；
            // 列定义截止到 depth==0 的逗号（其后是表级约束，如 `, CONSTRAINT ... FOREIGN KEY`）
            // 或 depth==0 的右括号（末列）。类型自身的括号/逗号（numeric(18,2)/varchar(50)）必须跳过。
            var trimmedEnd = trimmed.TrimEnd(); // 去掉行尾 \r
            var cut = FindColumnDefinitionEnd(trimmedEnd);
            var body = trimmedEnd[..cut].TrimEnd();
            var rest = trimmedEnd[cut..];
            var clause = $"{body} DEFAULT {literal}{rest}";
            var prefixLength = line.Length - trimmed.Length;
            var trailing = line[(prefixLength + trimmedEnd.Length)..]; // 行尾空白 / \r
            lines[i] = line[..prefixLength] + clause + trailing;
            return string.Join('\n', lines);
        }

        return sql;
    }

    /// <summary>列定义结尾：depth==0 的逗号或右括号处；跳过类型自带的括号（numeric(18,2) / varchar(50)）。</summary>
    private static int FindColumnDefinitionEnd(string line)
    {
        var depth = 0;
        for (var i = 0; i < line.Length; i++)
        {
            switch (line[i])
            {
                case '(':
                case '[':
                    depth++;
                    break;
                case ')':
                case ']':
                    if (depth == 0)
                    {
                        return i;
                    }
                    depth--;
                    break;
                case ',' when depth == 0:
                    return i;
            }
        }

        return line.Length;
    }

    private static bool IsQuotedColumnStart(string line, int nameStart, int nameLength)
    {
        if (nameStart == 0)
        {
            return true;
        }

        var before = line[nameStart - 1];
        if (before is not ('"' or '`' or '['))
        {
            return false;
        }

        var afterIndex = nameStart + nameLength;
        var expectedClose = before == '[' ? ']' : before;
        return afterIndex < line.Length && line[afterIndex] == expectedClose;
    }

    /// <summary>反射调用并将 <see cref="TargetInvocationException"/> 解包（保留内部原始异常消息，如 SqlSugar 的建表失败原因）。</summary>
    private static T InvokeReflected<T>(MethodInfo method, object target, object?[] args)
    {
        try
        {
            return (T)method.Invoke(target, args)!;
        }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
            throw;
        }
    }
}
