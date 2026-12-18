using System.Data.Common;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using MySqlConnector;

using Npgsql;

using SqlSugar;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 真连 SQLite / MySQL / PostgreSQL 的一次性测试库：建库、建表、读写原始连接与清理都按 DbType 分派。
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

            default:
                throw new NotSupportedException($"测试矩阵不支持 {dbType}。");
        }
    }

    public DbConnection CreateConnection() => DbType switch
    {
        DbType.Sqlite => new SqliteConnection(ConnectionString),
        DbType.MySql => new MySqlConnection(ConnectionString),
        DbType.PostgreSQL => new NpgsqlConnection(ConnectionString),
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
            var admin = DbType == DbType.MySql ? MySqlAdminConnection : PostgresAdminConnection;

            if (DbType == DbType.PostgreSQL)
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

    private static string PostgresAdminConnection
        => Environment.GetEnvironmentVariable("WTA_TEST_POSTGRES")
           ?? "Host=127.0.0.1;Port=55432;Username=postgres;Password=postgres;Database=dev;";

    private static string QuoteIdentifier(DbType dbType, string name)
        => dbType == DbType.MySql ? $"`{name}`" : $"\"{name}\"";

    private static async Task ExecuteAdminAsync(DbType dbType, string connectionString, string sql)
    {
        await using DbConnection connection = dbType switch
        {
            DbType.MySql => new MySqlConnection(connectionString),
            DbType.PostgreSQL => new NpgsqlConnection(connectionString),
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
