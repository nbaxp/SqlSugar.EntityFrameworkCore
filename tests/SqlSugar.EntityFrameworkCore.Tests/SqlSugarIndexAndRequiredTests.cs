using System.Text.RegularExpressions;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>EF 模型的索引（HasIndex）与必填（IsRequired/[Required]）是否落到 SqlSugar 建表。</summary>
public class SqlSugarIndexAndRequiredTests
{
    [Fact]
    public void 唯一索引按模型创建并生效()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            var indexNames = QueryScalar(
                databasePath,
                "SELECT group_concat(name) FROM sqlite_master WHERE type = 'index' AND tbl_name = 'indexed_users'");

            Assert.NotNull(indexNames);
            Assert.Contains("IX_indexed_users_TenantId_Code", indexNames);

            // 唯一性真实生效：同 (TenantId, Code) 的第二条写入被拒绝
            Execute(databasePath, "INSERT INTO indexed_users (Id, TenantId, Code, Nickname) VALUES (1, 1, 'A', 'n1')");
            var exception = Assert.Throws<SqliteException>(() =>
                Execute(databasePath, "INSERT INTO indexed_users (Id, TenantId, Code, Nickname) VALUES (2, 1, 'A', 'n2')"));
            Assert.Contains("UNIQUE", exception.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public void 必填属性映射为_NOT_NULL()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            var ddl = QueryScalar(databasePath, "SELECT sql FROM sqlite_master WHERE name = 'indexed_users'");
            Assert.NotNull(ddl);

            // [Required] + MaxLength(20)：非空且带长度
            var nickname = Regex.Match(ddl!, "\"Nickname\"[^,]*").Value;
            Assert.Contains("NOT NULL", nickname);
            Assert.Contains("varchar(20)", nickname);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    private static (string DatabasePath, DbContextOptions<IndexDbContext> Options) CreateDatabase()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-index-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<IndexDbContext>()
            .UseSqlSugar($"Data Source={databasePath}")
            .Options;

        using var context = new IndexDbContext(options);
        context.Database.EnsureCreated();

        return (databasePath, options);
    }

    private static string? QueryScalar(string databasePath, string sql)
    {
        using var client = CreateClient(databasePath);
        return client.Ado.GetString(sql);
    }

    private static void Execute(string databasePath, string sql)
    {
        using var client = CreateClient(databasePath);
        client.Ado.ExecuteCommand(sql);
    }

    private static SqlSugarClient CreateClient(string databasePath)
        => new(new ConnectionConfig
        {
            ConnectionString = $"Data Source={databasePath}",
            DbType = DbType.Sqlite,
            IsAutoCloseConnection = true
        });

    private static void DeleteDatabase(string databasePath)
    {
        SqliteConnection.ClearAllPools();
        File.Delete(databasePath);
    }
}
