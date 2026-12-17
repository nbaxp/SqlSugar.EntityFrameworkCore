using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>EF Core 模型映射（表名/列名）在 SqlSugar 侧生效的验证。</summary>
public class SqlSugarModelMappingTests
{
    [Fact]
    public async Task 特性声明的表名与列名生效()
    {
        var databasePath = CreateDatabase(
            "CREATE TABLE mapped_users (user_id INTEGER PRIMARY KEY, user_name TEXT)",
            "INSERT INTO mapped_users (user_id, user_name) VALUES (1, 'Tom')");

        try
        {
            await using var context = CreateContext(databasePath);

            var user = await context.MappedUsers.SingleAsync();

            Assert.Equal(1, user.Id);
            Assert.Equal("Tom", user.Name);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task Fluent_API_声明的表名与列名生效()
    {
        var databasePath = CreateDatabase(
            "CREATE TABLE configured_users (user_id INTEGER PRIMARY KEY, user_name TEXT)",
            "INSERT INTO configured_users (user_id, user_name) VALUES (1, 'Jerry')");

        try
        {
            await using var context = CreateContext(databasePath);

            var user = await context.ConfiguredUsers.SingleAsync();

            Assert.Equal(1, user.Id);
            Assert.Equal("Jerry", user.Name);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task EnsureCreated_按映射后的表名与列名建表()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-mapping-{Guid.NewGuid():N}.db");

        try
        {
            await using (var context = CreateContext(databasePath))
            {
                Assert.True(context.Database.EnsureCreated());
            }

            // 建表若未使用映射名，下面的裸 SQL 会失败
            using (var client = CreateClient(databasePath))
            {
                client.Ado.ExecuteCommand("INSERT INTO mapped_users (user_id, user_name) VALUES (2, 'Ada')");
            }

            await using (var context = CreateContext(databasePath))
            {
                var user = await context.MappedUsers.SingleAsync();
                Assert.Equal("Ada", user.Name);
            }
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    private static MappedDbContext CreateContext(string databasePath)
        => new(new DbContextOptionsBuilder<MappedDbContext>()
            .UseSqlSugar($"Data Source={databasePath}")
            .Options);

    private static SqlSugarClient CreateClient(string databasePath)
        => new(new ConnectionConfig
        {
            ConnectionString = $"Data Source={databasePath}",
            DbType = DbType.Sqlite,
            IsAutoCloseConnection = true
        });

    private static string CreateDatabase(params string[] statements)
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-mapping-{Guid.NewGuid():N}.db");
        using var client = CreateClient(databasePath);
        foreach (var statement in statements)
        {
            client.Ado.ExecuteCommand(statement);
        }

        return databasePath;
    }

    private static void DeleteDatabase(string databasePath)
    {
        SqliteConnection.ClearAllPools();
        File.Delete(databasePath);
    }
}
