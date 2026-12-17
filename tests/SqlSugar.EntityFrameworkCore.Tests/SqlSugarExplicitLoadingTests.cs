using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 显式加载 <c>Entry(e).Collection/Reference(...).Load()</c>：EF 的 <c>Load</c> 走查询管线，
/// 而查询由本 Provider 接管 → **可直接使用**（实测与 EFCore.Sqlite 一致）。
/// </summary>
public class SqlSugarExplicitLoadingTests
{
    [Fact]
    public async Task 显式加载_集合导航_可用()
    {
        var databasePath = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(Options(databasePath));

            var user = await context.Users.SingleAsync(item => item.Id == 1);
            Assert.Empty(user.UserRoles);

            await context.Entry(user).Collection(item => item.UserRoles).LoadAsync();
            Assert.Single(user.UserRoles);
        }
        finally
        {
            Cleanup(databasePath);
        }
    }

    [Fact]
    public async Task 显式加载_引用导航_可用()
    {
        var databasePath = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(Options(databasePath));

            var userRole = await context.UserRoles.SingleAsync(item => item.Id == 1);
            Assert.Null(userRole.Role);

            await context.Entry(userRole).Reference(item => item.Role!).LoadAsync();
            Assert.Equal("admin", userRole.Role!.Number);
        }
        finally
        {
            Cleanup(databasePath);
        }
    }

    private static DbContextOptions<NaviDbContext> Options(string databasePath)
        => new DbContextOptionsBuilder<NaviDbContext>().UseSqlSugar($"Data Source={databasePath}").Options;

    private static string CreateDatabase()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-load-{Guid.NewGuid():N}.db");
        using (var context = new NaviDbContext(Options(databasePath)))
        {
            context.Database.EnsureCreated();
        }

        using var client = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = $"Data Source={databasePath}",
            DbType = global::SqlSugar.DbType.Sqlite,
            IsAutoCloseConnection = true
        });
        client.Ado.ExecuteCommand("INSERT INTO navi_roles (Id, Number) VALUES (1, 'admin')");
        client.Ado.ExecuteCommand("INSERT INTO navi_users (Id, Name) VALUES (1, 'u1')");
        client.Ado.ExecuteCommand("INSERT INTO navi_user_roles (Id, UserId, RoleId) VALUES (1, 1, 1)");

        return databasePath;
    }

    private static void Cleanup(string databasePath)
    {
        SqliteConnection.ClearAllPools();
        File.Delete(databasePath);
    }
}
