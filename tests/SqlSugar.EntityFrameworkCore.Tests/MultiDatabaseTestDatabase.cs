using System.Data.Common;

using Dm;

using Kdbndp;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using MySqlConnector;

using Npgsql;

using SqlSugar;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 真连 SQLite / MySQL / PostgreSQL / 达梦 / 人大金仓 / openGauss / Doris 的一次性测试库：建库（达梦为建 schema）、建表、读写原始连接与清理都按 DbType 分派。
/// 连不上数据库时直接抛异常，不跳过。
/// </summary>
internal sealed class MultiDatabaseTestDatabase : IAsyncDisposable
{
    private readonly string? _databaseName;
    private readonly string? _sqlitePath;

    private MultiDatabaseTestDatabase(DbType dbType, string connectionString, string? databaseName, string? sqlitePath)
    {
        DbType = dbType;
        ConnectionString = connectionString;
        _databaseName = databaseName;
        _sqlitePath = sqlitePath;
    }

    public DbType DbType { get; }

    public string ConnectionString { get; }

    public DbContextOptions<TaggedDbContext> TaggedOptions
        => new DbContextOptionsBuilder<TaggedDbContext>().UseSqlSugar(ConnectionString, DbType).Options;

    public static async Task<MultiDatabaseTestDatabase> CreateAsync(DbType dbType)
    {
        switch (dbType)
        {
            case DbType.Sqlite:
                {
                    var path = Path.Combine(Path.GetTempPath(), $"wta-sugar-multi-{Guid.NewGuid():N}.db");
                    var database = new MultiDatabaseTestDatabase(dbType, $"Data Source={path}", null, path);
                    await database.EnsureCreatedAsync().ConfigureAwait(false);
                    return database;
                }

            case DbType.MySql:
                {
                    var name = $"wta_ef_{Guid.NewGuid():N}";
                    var admin = MySqlAdminConnection;
                    await ExecuteAdminAsync(dbType, admin, $"CREATE DATABASE {QuoteIdentifier(dbType, name)}").ConfigureAwait(false);
                    var connection = new MySqlConnectionStringBuilder(admin) { Database = name }.ConnectionString;
                    var database = new MultiDatabaseTestDatabase(dbType, connection, name, null);
                    await database.EnsureCreatedAsync().ConfigureAwait(false);
                    return database;
                }

            case DbType.Doris:
                {
                    // Doris 走 MySqlConnector，沿用 MySQL 的随机库隔离；连接串带 Pooling=false（特殊网络下报 Unsupported command）。
                    var name = $"wta_ef_{Guid.NewGuid():N}";
                    var admin = DorisAdminConnection;
                    await ExecuteAdminAsync(dbType, admin, $"CREATE DATABASE {QuoteIdentifier(dbType, name)}").ConfigureAwait(false);
                    var connection = new MySqlConnectionStringBuilder(admin) { Database = name }.ConnectionString;
                    var database = new MultiDatabaseTestDatabase(dbType, connection, name, null);
                    await database.EnsureCreatedAsync().ConfigureAwait(false);
                    return database;
                }

            case DbType.PostgreSQL:
                {
                    var name = $"wta_ef_{Guid.NewGuid():N}";
                    var admin = PostgresAdminConnection;
                    await ExecuteAdminAsync(dbType, admin, $"CREATE DATABASE {QuoteIdentifier(dbType, name)}").ConfigureAwait(false);
                    var connection = new NpgsqlConnectionStringBuilder(admin) { Database = name }.ConnectionString;
                    var database = new MultiDatabaseTestDatabase(dbType, connection, name, null);
                    await database.EnsureCreatedAsync().ConfigureAwait(false);
                    return database;
                }

            case DbType.Dm:
                {
                    // 达梦不支持 CREATE DATABASE：数据库实例必须先存在，用随机 schema 隔离每个用例。
                    var schema = $"WTA_EF_{Guid.NewGuid():N}";
                    var admin = DmAdminConnection;
                    await ExecuteAdminAsync(dbType, admin, $"CREATE SCHEMA {QuoteIdentifier(dbType, schema)}").ConfigureAwait(false);
                    var connection = new DmConnectionStringBuilder(admin) { Schema = schema }.ConnectionString;
                    var database = new MultiDatabaseTestDatabase(dbType, connection, schema, null);
                    await database.EnsureCreatedAsync().ConfigureAwait(false);
                    return database;
                }

            case DbType.Kdbndp:
                {
                    // 人大金仓 Oracle 模式可 CREATE DATABASE：沿用 PostgreSQL 的随机库隔离。
                    var name = $"wta_ef_{Guid.NewGuid():N}";
                    var admin = KingbaseAdminConnection;
                    await ExecuteAdminAsync(dbType, admin, $"CREATE DATABASE {QuoteIdentifier(dbType, name)}").ConfigureAwait(false);
                    var connection = new KdbndpConnectionStringBuilder(admin) { Database = name }.ConnectionString;
                    var database = new MultiDatabaseTestDatabase(dbType, connection, name, null);
                    await database.EnsureCreatedAsync().ConfigureAwait(false);
                    return database;
                }

            case DbType.OpenGauss:
                {
                    // openGauss 用 Npgsql 连接，沿用 PostgreSQL 的随机库隔离；连接串带 No Reset On Close（服务端不支持 PG 的 DISCARD/UNLISTEN）。
                    var name = $"wta_ef_{Guid.NewGuid():N}";
                    var admin = OpenGaussAdminConnection;
                    await ExecuteAdminAsync(dbType, admin, $"CREATE DATABASE {QuoteIdentifier(dbType, name)}").ConfigureAwait(false);
                    var connection = new NpgsqlConnectionStringBuilder(admin) { Database = name }.ConnectionString;
                    var database = new MultiDatabaseTestDatabase(dbType, connection, name, null);
                    await database.EnsureCreatedAsync().ConfigureAwait(false);
                    return database;
                }

            default:
                throw new NotSupportedException($"测试矩阵不支持 {dbType}。");
        }
    }

    public DbConnection CreateConnection() => DbType switch
    {
        DbType.Sqlite => new SqliteConnection(ConnectionString),
        DbType.MySql => new MySqlConnection(ConnectionString),
        DbType.Doris => new MySqlConnection(ConnectionString),
        DbType.PostgreSQL => new NpgsqlConnection(ConnectionString),
        DbType.Dm => new DmConnection(ConnectionString),
        DbType.Kdbndp => new KdbndpConnection(ConnectionString),
        DbType.OpenGauss => new NpgsqlConnection(ConnectionString),
        _ => throw new NotSupportedException($"测试矩阵不支持 {DbType}。")
    };

    public async Task<string?> ScalarAsync(string sql)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var value = await command.ExecuteScalarAsync().ConfigureAwait(false);
        return value is null or DBNull ? null : Convert.ToString(value);
    }

    public async ValueTask DisposeAsync()
    {
        if (_sqlitePath is not null)
        {
            SqliteConnection.ClearAllPools();
            File.Delete(_sqlitePath);
            return;
        }

        if (_databaseName is not null)
        {
            var admin = DbType switch
            {
                DbType.MySql => MySqlAdminConnection,
                DbType.Doris => DorisAdminConnection,
                DbType.PostgreSQL => PostgresAdminConnection,
                DbType.Dm => DmAdminConnection,
                DbType.Kdbndp => KingbaseAdminConnection,
                DbType.OpenGauss => OpenGaussAdminConnection,
                _ => throw new NotSupportedException($"测试矩阵不支持 {DbType}。")
            };

            if (DbType == DbType.Dm)
            {
                // 达梦只建/删 schema；先清池，避免池化连接挡住 DROP SCHEMA。
                await using (var connection = new DmConnection(admin))
                {
                    await connection.OpenAsync().ConfigureAwait(false);
                    connection.ClearAllPools(true);
                }

                await ExecuteAdminAsync(
                        DbType,
                        admin,
                        $"DROP SCHEMA IF EXISTS {QuoteIdentifier(DbType, _databaseName)} CASCADE")
                    .ConfigureAwait(false);
                return;
            }

            if (DbType == DbType.Kdbndp)
            {
                // 池化连接不会随 DbContext 释放立即断开；清池后再删库。
                KdbndpConnection.ClearAllPools();
            }
            else if (DbType is DbType.PostgreSQL or DbType.OpenGauss)
            {
                // 池化连接不会随 DbContext 释放立即断开；先清池并终止该库连接，DROP 才不会被 55006 挡住。
                NpgsqlConnection.ClearAllPools();
                await ExecuteAdminAsync(
                        DbType,
                        admin,
                        $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity " +
                        $"WHERE datname = '{_databaseName}' AND pid <> pg_backend_pid()")
                    .ConfigureAwait(false);
            }
            else
            {
                MySqlConnection.ClearAllPools();
            }

            await ExecuteAdminAsync(
                    DbType,
                    admin,
                    $"DROP DATABASE IF EXISTS {QuoteIdentifier(DbType, _databaseName)}")
                .ConfigureAwait(false);
        }
    }

    private static string MySqlAdminConnection
        => Environment.GetEnvironmentVariable("WTA_TEST_MYSQL")
           ?? "Server=127.0.0.1;Port=53306;Database=dev;Uid=root;Pwd=root;";

    private static string DorisAdminConnection
        => Environment.GetEnvironmentVariable("WTA_TEST_DORIS_CONNECTION")
           ?? "Server=127.0.0.1;Port=59030;Uid=root;Pwd=;Pooling=false;";

    private static string PostgresAdminConnection
        => Environment.GetEnvironmentVariable("WTA_TEST_POSTGRES")
           ?? "Host=127.0.0.1;Port=55432;Username=postgres;Password=postgres;Database=dev;";

    private static string DmAdminConnection
        => Environment.GetEnvironmentVariable("WTA_TEST_DM_CONNECTION")
           ?? "Server=127.0.0.1;Port=55236;User Id=SYSDBA;PWD=Sysdba001;DATABASE=DAMENG;";

    private static string KingbaseAdminConnection
        => Environment.GetEnvironmentVariable("WTA_TEST_KINGBASE_CONNECTION")
           ?? "Server=127.0.0.1;Port=55421;User Id=system;Password=12345678ab;Database=kingbase;";

    private static string OpenGaussAdminConnection
        => Environment.GetEnvironmentVariable("WTA_TEST_OPENGAUSS_CONNECTION")
           ?? "Host=127.0.0.1;Port=55433;Username=gaussdb;Password=OpenGauss@123;Database=postgres;No Reset On Close=true;";

    private static string QuoteIdentifier(DbType dbType, string name)
        => dbType is DbType.MySql or DbType.Doris ? $"`{name}`" : $"\"{name}\"";

    private static async Task ExecuteAdminAsync(DbType dbType, string connectionString, string sql)
    {
        await using DbConnection connection = dbType switch
        {
            DbType.MySql => new MySqlConnection(connectionString),
            DbType.Doris => new MySqlConnection(connectionString),
            DbType.PostgreSQL => new NpgsqlConnection(connectionString),
            DbType.Dm => new DmConnection(connectionString),
            DbType.Kdbndp => new KdbndpConnection(connectionString),
            DbType.OpenGauss => new NpgsqlConnection(connectionString),
            _ => throw new NotSupportedException($"测试矩阵不支持 {dbType}。")
        };

        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private async Task EnsureCreatedAsync()
    {
        await using var context = new TaggedDbContext(TaggedOptions);
        await context.Database.EnsureCreatedAsync().ConfigureAwait(false);
    }
}
