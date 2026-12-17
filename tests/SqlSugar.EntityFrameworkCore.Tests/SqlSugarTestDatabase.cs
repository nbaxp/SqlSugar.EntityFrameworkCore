using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>每个测试用例独占一个 SQLite 库文件，建表与种子数据由 SqlSugar 完成。</summary>
public sealed class SqlSugarTestDatabase : IDisposable
{
    public SqlSugarTestDatabase()
    {
        DatabasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-tests-{Guid.NewGuid():N}.db");
        ConnectionString = $"Data Source={DatabasePath}";

        using var client = CreateClient();
        client.CodeFirst.InitTables<TestUser>();
        client.Insertable(new List<TestUser>
        {
            new() { Id = 1, Name = "Tom", Age = 20 },
            new() { Id = 2, Name = "Jerry", Age = 22 },
            new() { Id = 3, Name = "Tom", Age = 30 }
        }).ExecuteCommand();
    }

    public string DatabasePath { get; }

    public string ConnectionString { get; }

    public SqlSugarClient CreateClient() => new(new ConnectionConfig
    {
        ConnectionString = ConnectionString,
        DbType = DbType.Sqlite,
        IsAutoCloseConnection = true
    });

    public TestDbContext CreateContext()
        => new(new DbContextOptionsBuilder<TestDbContext>().UseSqlSugar(ConnectionString).Options);

    public DbContextOptions<TestDbContext> CreateOptions()
        => new DbContextOptionsBuilder<TestDbContext>().UseSqlSugar(ConnectionString).Options;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(DatabasePath);
    }
}
