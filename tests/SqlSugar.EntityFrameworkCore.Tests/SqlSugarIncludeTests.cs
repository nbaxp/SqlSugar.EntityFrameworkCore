using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>Include / ThenInclude 的加载验证（集合、引用、链式、子实体过滤器）。</summary>
public class SqlSugarIncludeTests
{
    [Fact]
    public async Task Include_集合导航按外键分组挂载()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new IncludeDbContext(options);

            var blogs = await context.Blogs
                .Include(blog => blog.Posts)
                .OrderBy(blog => blog.Id)
                .ToListAsync();

            Assert.Equal(2, blogs.Count);
            Assert.Equal(2, blogs[0].Posts.Count);
            Assert.All(blogs[0].Posts, post => Assert.Equal(1, post.BlogId));
            Assert.Single(blogs[1].Posts);
            Assert.Equal(12, blogs[1].Posts.Single().Id);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task ThenInclude_链式加载孙实体()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new IncludeDbContext(options);

            var blog = await context.Blogs
                .Include(b => b.Posts)
                .ThenInclude(p => p.Comments)
                .SingleAsync(b => b.Id == 1);

            Assert.Equal(2, blog.Posts.Count);
            Assert.Equal(2, blog.Posts.Single(p => p.Id == 10).Comments.Count);
            Assert.Equal("C1", blog.Posts.Single(p => p.Id == 10).Comments.OrderBy(c => c.Id).First().Text);
            Assert.Single(blog.Posts.Single(p => p.Id == 11).Comments);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task Include_引用导航()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new IncludeDbContext(options);

            var posts = await context.Posts
                .Include(post => post.Blog)
                .OrderBy(post => post.Id)
                .ToListAsync();

            Assert.Equal(3, posts.Count);
            Assert.All(posts, post => Assert.NotNull(post.Blog));
            Assert.Equal("B1", posts[0].Blog!.Name);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task Include_遵循子实体全局过滤器_可关闭()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new IncludeDbContext(options);

            // 默认：软删的 Post 13 不进入集合
            var blog = await context.Blogs.Include(b => b.Posts).SingleAsync(b => b.Id == 2);
            Assert.Equal([12], blog.Posts.Select(p => p.Id));

            // IgnoreQueryFilters：父查询与子查询一并关闭过滤器
            var all = await context.Blogs
                .IgnoreQueryFilters()
                .Include(b => b.Posts)
                .SingleAsync(b => b.Id == 2);
            Assert.Equal([12, 13], all.Posts.Select(p => p.Id).OrderBy(id => id));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task Include_字符串导航名_集合与多级路径()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new IncludeDbContext(options);

            // backend 的 IncludeReferences 以 navProp.Name 字符串调用 Include
            var blogs = await context.Blogs
                .Include("Posts")
                .OrderBy(blog => blog.Id)
                .ToListAsync();

            Assert.Equal(2, blogs.Count);
            Assert.Equal(2, blogs[0].Posts.Count);
            Assert.Single(blogs[1].Posts);

            var withComments = await context.Blogs
                .Include("Posts.Comments")
                .SingleAsync(blog => blog.Id == 1);

            Assert.Equal(2, withComments.Posts.Single(p => p.Id == 10).Comments.Count);
            Assert.Single(withComments.Posts.Single(p => p.Id == 11).Comments);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task Include_字符串导航名_遵循全局过滤器且与AsNoTracking组合()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new IncludeDbContext(options);

            var tracked = await context.Blogs
                .AsNoTracking()
                .Include("Posts")
                .SingleAsync(blog => blog.Id == 2);
            Assert.Equal([12], tracked.Posts.Select(post => post.Id));
            Assert.All(tracked.Posts, post => Assert.Equal(EntityState.Detached, context.Entry(post).State));

            var all = await context.Blogs
                .IgnoreQueryFilters()
                .Include("Posts")
                .SingleAsync(blog => blog.Id == 2);
            Assert.Equal([12, 13], all.Posts.Select(post => post.Id).OrderBy(id => id));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    private static (string DatabasePath, DbContextOptions<IncludeDbContext> Options) CreateDatabase()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-include-{Guid.NewGuid():N}.db");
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
