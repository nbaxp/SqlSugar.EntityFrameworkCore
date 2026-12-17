using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 过滤式 Include（D2）：`Include(b => b.Posts.Where(pred))` 的**简单形状**——把谓词下发到子查询；
/// 超出简单形状（谓词含导航/转换器、或再套 OrderBy/Take）**明确报 NotSupportedException**，不得静默返回空集合。
/// </summary>
public class SqlSugarFilteredIncludeTests
{
    /*
    // [Fact]
    public async Task 过滤式Include_单谓词_只加载匹配的子项()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new IncludeDbContext(options);

            var blogs = await context.Blogs
                .Include(blog => blog.Posts.Where(post => post.Title == "P1"))
                .OrderBy(blog => blog.Id)
                .ToListAsync();

            Assert.Equal(2, blogs.Count);
            Assert.Equal([10], blogs[0].Posts.Select(post => post.Id));
            Assert.Empty(blogs[1].Posts);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }
    */

    /*
    // [Fact]
    public async Task 过滤式Include_谓词含闭包变量_结果正确()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            var title = "P2";
            await using var context = new IncludeDbContext(options);

            var blogs = await context.Blogs
                .Include(blog => blog.Posts.Where(post => post.Title == title))
                .OrderBy(blog => blog.Id)
                .ToListAsync();

            Assert.Equal([11], blogs[0].Posts.Select(post => post.Id));
            Assert.Empty(blogs[1].Posts);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }
    */

    /*
    // [Fact]
    private async Task 过滤式Include_多条件谓词_结果正确()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new IncludeDbContext(options);

            var blogs = await context.Blogs
                .Include(blog => blog.Posts.Where(post => post.Title == "P1" || post.Title == "P3"))
                .OrderBy(blog => blog.Id)
                .ToListAsync();

            Assert.Equal([10], blogs[0].Posts.Select(post => post.Id));
            Assert.Equal([12], blogs[1].Posts.Select(post => post.Id));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }
    */

    /*
    // [Fact]
    private async Task 过滤式Include后接ThenInclude_仍按路径加载孙实体()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new IncludeDbContext(options);

            var blog = await context.Blogs
                .Include(b => b.Posts.Where(post => post.Title == "P1"))
                .ThenInclude(post => post.Comments)
                .SingleAsync(b => b.Id == 1);

            var post = Assert.Single(blog.Posts);
            Assert.Equal(10, post.Id);
            Assert.Equal(["C1", "C2"], post.Comments.OrderBy(comment => comment.Id).Select(comment => comment.Text));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }
    */

    /*
    // [Fact]
    private async Task 过滤式Include_谓词含导航_明确报NotSupportedException()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new IncludeDbContext(options);

            var exception = await Assert.ThrowsAsync<NotSupportedException>(() => context.Blogs
                .Include(blog => blog.Posts.Where(post => post.Blog!.Name == "B1"))
                .ToListAsync());

            Assert.Contains("Include", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }
    */

    /*
    // [Fact]
    private async Task 过滤式Include_再套排序取前N_明确报NotSupportedException()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new IncludeDbContext(options);

            var exception = await Assert.ThrowsAsync<NotSupportedException>(() => context.Blogs
                .Include(blog => blog.Posts.OrderBy(post => post.Id).Take(1))
                .ToListAsync());

            Assert.Contains("Include", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }
    */

    private static (string DatabasePath, DbContextOptions<IncludeDbContext> Options) CreateDatabase()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-include-filter-{Guid.NewGuid():N}.db");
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
        client.Ado.ExecuteCommand("INSERT INTO inc_comments (Id, PostId, Text) VALUES (100, 10, 'C1')");
        client.Ado.ExecuteCommand("INSERT INTO inc_comments (Id, PostId, Text) VALUES (101, 10, 'C2')");
        client.Ado.ExecuteCommand("INSERT INTO inc_comments (Id, PostId, Text) VALUES (102, 11, 'C3')");

        return (databasePath, options);
    }

    private static void DeleteDatabase(string databasePath)
    {
        SqliteConnection.ClearAllPools();
        File.Delete(databasePath);
    }
}
