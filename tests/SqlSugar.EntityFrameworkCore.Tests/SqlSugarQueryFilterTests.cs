using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>全局查询过滤器（HasQueryFilter / IgnoreQueryFilters）在 SqlSugar 侧生效的验证。</summary>
public class SqlSugarQueryFilterTests
{
    [Fact]
    public async Task 默认应用过滤器_软删与租户均生效()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new FilterDbContext(options);

            var users = await context.FilteredUsers.OrderBy(x => x.Id).ToListAsync();

            var user = Assert.Single(users);
            Assert.Equal(1, user.Id);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task IgnoreQueryFilters_可关闭过滤器()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new FilterDbContext(options);

            var users = await context.FilteredUsers.IgnoreQueryFilters().OrderBy(x => x.Id).ToListAsync();

            Assert.Equal(3, users.Count);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 过滤器随上下文属性变化_切换租户()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new FilterDbContext(options);
            context.CurrentTenantId = 2;

            var users = await context.FilteredUsers.ToListAsync();

            var user = Assert.Single(users);
            Assert.Equal(3, user.Id);
            Assert.Equal(2, user.TenantId);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    private static (string DatabasePath, DbContextOptions<FilterDbContext> Options) CreateDatabase()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-filter-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<FilterDbContext>()
            .UseSqlSugar($"Data Source={databasePath}")
            .Options;

        using (var context = new FilterDbContext(options))
        {
            context.Database.EnsureCreated();
        }

        using var client = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = $"Data Source={databasePath}",
            DbType = DbType.Sqlite,
            IsAutoCloseConnection = true
        });
        client.Ado.ExecuteCommand("INSERT INTO filtered_users (Id, Name, IsDeleted, TenantId) VALUES (1, 'A', 0, 1)");
        client.Ado.ExecuteCommand("INSERT INTO filtered_users (Id, Name, IsDeleted, TenantId) VALUES (2, 'B', 1, 1)");
        client.Ado.ExecuteCommand("INSERT INTO filtered_users (Id, Name, IsDeleted, TenantId) VALUES (3, 'C', 0, 2)");

        return (databasePath, options);
    }

    private static void DeleteDatabase(string databasePath)
    {
        SqliteConnection.ClearAllPools();
        File.Delete(databasePath);
    }
}
