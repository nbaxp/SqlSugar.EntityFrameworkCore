using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;
using SqlSugar.EntityFrameworkCore.Query.Internal;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>GroupBy 聚合投影下推为 SQL GROUP BY 的验证（另含"返回分组本身"回退内存分组的对照）。</summary>
public class SqlSugarGroupByPushdownTests
{
    [Fact]
    public async Task GroupBy_聚合投影下推为SQL_GROUP_BY()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new IncludeDbContext(options);

            var rows = await context.Posts
                .GroupBy(post => post.BlogId)
                .Select(group => new { group.Key, Count = group.Count(), MaxId = group.Max(post => post.Id) })
                .OrderBy(row => row.Key)
                .ToListAsync();

            Assert.Equal(2, rows.Count);
            Assert.Equal(1, rows[0].Key);
            Assert.Equal(2, rows[0].Count);
            Assert.Equal(11, rows[0].MaxId);
            Assert.Equal(2, rows[1].Key);
            Assert.Equal(1, rows[1].Count);

            // 判断依据：下推时聚合在 SQL 里完成，源实体不会被物化；内存分组则会物化源行
            Assert.Empty(context.ChangeTracker.Entries<IncludePost>());
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task GroupBy_聚合应遵循全局过滤器()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new IncludeDbContext(options);

            // Post 13 是软删数据：应不计入 blog 2 的分组计数
            var rows = await context.Posts
                .GroupBy(post => post.BlogId)
                .Select(group => new { group.Key, Count = group.Count() })
                .OrderBy(row => row.Key)
                .ToListAsync();

            Assert.Equal(1, rows.Single(row => row.Key == 2).Count);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task GroupBy_Any下推为条件聚合()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new IncludeDbContext(options);

            var rows = await context.Posts
                .GroupBy(post => post.BlogId)
                .Select(group => new
                {
                    group.Key,
                    Any = group.Any(),
                    AnyBig = group.Any(post => post.Id > 11)
                })
                .OrderBy(row => row.Key)
                .ToListAsync();

            Assert.Equal(2, rows.Count);
            // blog1: id 10,11；blog2: id 12（13 为软删，已被全局过滤器排除）
            Assert.True(rows[0].Any);
            Assert.False(rows[0].AnyBig);
            Assert.True(rows[1].Any);
            Assert.True(rows[1].AnyBig);

            // 下推成立：聚合在 SQL 里完成，源实体未被物化
            Assert.Empty(context.ChangeTracker.Entries<IncludePost>());
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task GroupBy_Where聚合_下推为HAVING()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new IncludeDbContext(options);

            // blog1 有 2 条（10,11），blog2 仅 1 条（12；13 为软删被过滤器排除）
            var rows = await context.Posts
                .GroupBy(post => post.BlogId)
                .Where(group => group.Count() > 1)
                .Select(group => new { group.Key, Count = group.Count() })
                .ToListAsync();

            var row = Assert.Single(rows);
            Assert.Equal(1, row.Key);
            Assert.Equal(2, row.Count);

            // 下推成立：聚合与 HAVING 都在 SQL 里完成，源实体未被物化
            Assert.Empty(context.ChangeTracker.Entries<IncludePost>());
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task GroupBy_Where含非聚合_回退内存分组且结果正确()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new IncludeDbContext(options);

            // 谓词含非聚合（ElementAt）→ 无法表达为 HAVING → 必须回退内存分组，结果仍正确
            var rows = context.Posts
                .GroupBy(post => post.BlogId)
                .Where(group => group.ElementAt(0).Title == "P1")
                .Select(group => new { group.Key, Count = group.Count() })
                .ToList();

            var row = Assert.Single(rows);
            Assert.Equal(1, row.Key);

            // 回退路径会物化源实体
            Assert.NotEmpty(context.ChangeTracker.Entries<IncludePost>());
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task GroupBy_返回分组本身时与EF一致地走内存分组()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new IncludeDbContext(options);

            var map = context.Posts
                .GroupBy(post => post.BlogId)
                .ToDictionary(group => group.Key, group => group.Count());

            Assert.Equal(2, map[1]);
            Assert.Equal(1, map[2]);

            // 对照：返回分组本身时（EF 同样不下推）会物化源实体并按内存分组
            Assert.NotEmpty(context.ChangeTracker.Entries<IncludePost>());
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    private static (string DatabasePath, DbContextOptions<IncludeDbContext> Options) CreateDatabase()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-groupby-{Guid.NewGuid():N}.db");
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

    private static void DeleteDatabase(string databasePath)
    {
        SqliteConnection.ClearAllPools();
        File.Delete(databasePath);
    }
}
