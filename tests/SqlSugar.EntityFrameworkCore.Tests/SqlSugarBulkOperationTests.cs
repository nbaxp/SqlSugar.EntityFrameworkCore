using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>查询级批量写入（ExecuteDelete）验证——backend 的批量删除场景。</summary>
public class SqlSugarBulkOperationTests
{
    [Fact]
    public async Task ExecuteDelete_按过滤条件删除并遵循全局过滤器()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new IncludeDbContext(options);

            // Post 13 是软删数据（全局过滤器默认不可见），这里只删可见且 BlogId=1 的行
            var affected = await context.Posts
                .Where(post => post.BlogId == 1)
                .ExecuteDeleteAsync();

            Assert.Equal(2, affected);
            Assert.Equal("2", QueryScalar(databasePath, "SELECT COUNT(*) FROM inc_posts"));
            Assert.Equal("12,13", QueryScalar(databasePath, "SELECT group_concat(Id) FROM inc_posts"));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task ExecuteDelete_可用_IgnoreQueryFilters_包含软删行()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new IncludeDbContext(options);

            var affected = await context.Posts
                .IgnoreQueryFilters()
                .Where(post => post.IsDeleted)
                .ExecuteDeleteAsync();

            Assert.Equal(1, affected);
            Assert.Equal("3", QueryScalar(databasePath, "SELECT COUNT(*) FROM inc_posts"));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task ExecuteDelete_同步版本()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            using var context = new IncludeDbContext(options);

            var affected = context.Posts.Where(post => post.Title == "P1").ExecuteDelete();

            Assert.Equal(1, affected);
            Assert.Equal("3", QueryScalar(databasePath, "SELECT COUNT(*) FROM inc_posts"));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    private static (string DatabasePath, DbContextOptions<IncludeDbContext> Options) CreateDatabase()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-bulk-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<IncludeDbContext>()
            .UseSqlSugar($"Data Source={databasePath}")
            .Options;

        using (var context = new IncludeDbContext(options))
        {
            context.Database.EnsureCreated();
        }

        using var client = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = $"Data Source={databasePath}",
            DbType = DbType.Sqlite,
            IsAutoCloseConnection = true
        });
        client.Ado.ExecuteCommand("INSERT INTO inc_blogs (Id, Name) VALUES (1, 'B1')");
        client.Ado.ExecuteCommand("INSERT INTO inc_blogs (Id, Name) VALUES (2, 'B2')");
        client.Ado.ExecuteCommand("INSERT INTO inc_posts (Id, BlogId, Title, IsDeleted) VALUES (10, 1, 'P1', 0)");
        client.Ado.ExecuteCommand("INSERT INTO inc_posts (Id, BlogId, Title, IsDeleted) VALUES (11, 1, 'P2', 0)");
        client.Ado.ExecuteCommand("INSERT INTO inc_posts (Id, BlogId, Title, IsDeleted) VALUES (12, 2, 'P3', 0)");
        client.Ado.ExecuteCommand("INSERT INTO inc_posts (Id, BlogId, Title, IsDeleted) VALUES (13, 2, 'P4', 1)");

        return (databasePath, options);
    }

    private static string? QueryScalar(string databasePath, string sql)
    {
        using var client = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = $"Data Source={databasePath}",
            DbType = DbType.Sqlite,
            IsAutoCloseConnection = true
        });
        return client.Ado.GetString(sql);
    }

    private static void DeleteDatabase(string databasePath)
    {
        SqliteConnection.ClearAllPools();
        File.Delete(databasePath);
    }
}
