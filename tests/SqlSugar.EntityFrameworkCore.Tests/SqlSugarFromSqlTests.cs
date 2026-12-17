using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary><c>DbSet.FromSqlRaw</c> / <c>FromSqlInterpolated</c>：从原始 SQL 物化源，后续 LINQ 客户端求值。</summary>
public class SqlSugarFromSqlTests
{
    [Fact]
    public async Task FromSqlRaw_与FromSqlInterpolated_及后续组合_可用()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            var raw = await context.Users
                .FromSqlRaw("SELECT * FROM navi_users WHERE Id = {0}", 1)
                .ToListAsync();
            Assert.Equal("u1", Assert.Single(raw).Name);

            var interpolated = await context.Users
                .FromSqlInterpolated($"SELECT * FROM navi_users WHERE Id = {2}")
                .ToListAsync();
            Assert.Equal("u2", Assert.Single(interpolated).Name);

            // 后续 LINQ 组合（排序 + 投影）必须正确
            var composed = await context.Users
                .FromSqlRaw("SELECT * FROM navi_users")
                .OrderBy(user => user.Id)
                .Select(user => user.Name)
                .ToListAsync();
            Assert.Equal(["u1", "u2"], composed);

            // 后续过滤
            var filtered = await context.Users
                .FromSqlRaw("SELECT * FROM navi_users")
                .Where(user => user.Name == "u2")
                .SingleAsync();
            Assert.Equal(2, filtered.Id);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    private static (string DatabasePath, DbContextOptions<NaviDbContext> Options) CreateDatabase()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-fromsql-{Guid.NewGuid():N}.db");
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
