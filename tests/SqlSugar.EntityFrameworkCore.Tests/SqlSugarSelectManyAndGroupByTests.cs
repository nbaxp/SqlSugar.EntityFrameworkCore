using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// SelectMany / GroupBy 支持验证（镜像 backend 的权限链路与分组写法）。
/// 当前策略：可翻译部分下推数据库，剩余部分客户端求值（导航自动加载）。
/// </summary>
public class SqlSugarSelectManyAndGroupByTests
{
    [Fact]
    public async Task SelectMany_集合导航展开()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new IncludeDbContext(options);

            var titles = await context.Blogs
                .Where(blog => blog.Name == "B1")
                .SelectMany(blog => blog.Posts)
                .OrderBy(post => post.Id)
                .Select(post => post.Title)
                .ToListAsync();

            Assert.Equal(["P1", "P2"], titles);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task SelectMany_多级下钻_镜像权限链路()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new IncludeDbContext(options);

            var texts = await context.Posts
                .Where(post => post.Title == "P1")
                .SelectMany(post => post.Comments)
                .Select(comment => comment.Text)
                .ToListAsync();

            Assert.Equal(["C1", "C2"], texts.OrderBy(text => text));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task SelectMany_后接_Any_与集合判断()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new IncludeDbContext(options);
            var texts = new List<string> { "P1" };

            var exists = await context.Blogs
                .SelectMany(blog => blog.Posts)
                .AnyAsync(post => texts.Contains(post.Title));

            Assert.True(exists);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task SelectMany_投影引用外层实体()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new IncludeDbContext(options);

            var rows = await context.Blogs
                .Where(blog => blog.Name == "B1")
                .SelectMany(blog => blog.Posts.Select(post => new { blog.Name, post.Title }))
                .ToListAsync();

            Assert.Equal(2, rows.Count);
            Assert.All(rows, row => Assert.Equal("B1", row.Name));
            Assert.Equal(["P1", "P2"], rows.Select(row => row.Title).OrderBy(title => title));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task GroupBy_按键分组并可客户端构造字典()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new IncludeDbContext(options);

            var counts = context.Posts
                .GroupBy(post => post.BlogId)
                .ToDictionary(group => group.Key, group => group.Count());

            Assert.Equal(2, counts.Count);
            Assert.Equal(2, counts[1]);
            Assert.Equal(1, counts[2]);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task SelectMany_走服务端JOIN下推_元素被跟踪而根未被物化()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new IncludeDbContext(options);

            var posts = await context.Blogs
                .Where(blog => blog.Name == "B1")
                .SelectMany(blog => blog.Posts)
                .ToListAsync();

            Assert.Equal(2, posts.Count);

            // 判断依据：JOIN 下推时结果（Post）为被跟踪实体，而根实体（Blog）根本未被物化；
            // 客户端求值兜底则相反（根被物化、结果不被跟踪）。
            Assert.Equal(2, context.ChangeTracker.Entries<IncludePost>().Count());
            Assert.Empty(context.ChangeTracker.Entries<IncludeBlog>());
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    private static (string DatabasePath, DbContextOptions<IncludeDbContext> Options) CreateDatabase()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-selectmany-{Guid.NewGuid():N}.db");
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
