using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// <c>Reverse</c>：反转已有排序（翻转 <c>OrderBy</c>/<c>ThenBy</c> 方向）。
/// 无排序时抛明确异常（与 EF 一致：EF 报 <c>MissingOrderingInSelectExpression</c>）。
/// </summary>
public class SqlSugarReverseTests
{
    [Fact]
    public async Task Reverse_有序_结果倒序()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            var names = await context.Users
                .OrderBy(user => user.Id)
                .Reverse()
                .Select(user => user.Name)
                .ToListAsync();

            Assert.Equal(["u2", "u1"], names);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task Reverse_多级排序_逐级翻转()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            var names = await context.Users
                .OrderBy(user => user.Id)
                .ThenBy(user => user.Name)
                .Reverse()
                .Select(user => user.Name)
                .ToListAsync();

            Assert.Equal(["u2", "u1"], names);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    private static (string DatabasePath, DbContextOptions<NaviDbContext> Options) CreateDatabase()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-reverse-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<NaviDbContext>()
            .UseSqlSugar($"Data Source={databasePath}")
            .Options;

        using (var context = new NaviDbContext(options))
        {
            context.Database.EnsureCreated();
        }

        using var client = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = $"Data Source={databasePath}",
            DbType = global::SqlSugar.DbType.Sqlite,
            IsAutoCloseConnection = true
        });
        client.Ado.ExecuteCommand("INSERT INTO navi_users (Id, Name) VALUES (1, 'u1')");
        client.Ado.ExecuteCommand("INSERT INTO navi_users (Id, Name) VALUES (2, 'u2')");

        return (databasePath, options);
    }

    private static void DeleteDatabase(string databasePath)
    {
        SqliteConnection.ClearAllPools();
        File.Delete(databasePath);
    }
}
