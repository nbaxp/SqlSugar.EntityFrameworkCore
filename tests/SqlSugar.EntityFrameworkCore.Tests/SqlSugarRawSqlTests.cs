using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>原始 SQL 命令：<c>Database.ExecuteSqlRaw</c> / <c>ExecuteSqlInterpolated</c>（含异步）。</summary>
public class SqlSugarRawSqlTests
{
    [Fact]
    public async Task ExecuteSqlRaw_与ExecuteSqlInterpolated_可用()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            var affected = context.Database.ExecuteSqlRaw("UPDATE navi_users SET Name = 'raw' WHERE Id = 1");
            Assert.Equal(1, affected);

            var interpolated = context.Database.ExecuteSqlInterpolated($"UPDATE navi_users SET Name = {"interp"} WHERE Id = {2}");
            Assert.Equal(1, interpolated);

            var names = await context.Users.OrderBy(user => user.Id).Select(user => user.Name).ToListAsync();
            Assert.Equal(["raw", "interp"], names);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task ExecuteSqlRawAsync_可用()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            var affected = await context.Database.ExecuteSqlRawAsync("DELETE FROM navi_users WHERE Id = {0}", 2);
            Assert.Equal(1, affected);

            var remaining = await context.Users.CountAsync();
            Assert.Equal(1, remaining);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    private static (string DatabasePath, DbContextOptions<NaviDbContext> Options) CreateDatabase()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-rawsql-{Guid.NewGuid():N}.db");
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
        client.Ado.ExecuteCommand("INSERT INTO navi_roles (Id, Number) VALUES (1, 'admin')");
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
