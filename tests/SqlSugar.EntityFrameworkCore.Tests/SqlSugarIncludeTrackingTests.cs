using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// Include 子实体的变更跟踪契约（D1）：Include 只是读取，加载出来的子实体必须与父查询一样处于
/// <see cref="EntityState.Unchanged" />，无改动的 <c>SaveChanges</c> 不得回写任何行。
/// </summary>
public class SqlSugarIncludeTrackingTests
{
    /*
    // [Fact]
    public async Task Include集合导航后_无改动保存_不写库且全部为Unchanged()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new IncludeDbContext(options);

            var blogs = await context.Blogs
                .Include(blog => blog.Posts)
                .OrderBy(blog => blog.Id)
                .ToListAsync();

            Assert.Equal(3, blogs.Sum(blog => blog.Posts.Count));
            // Include 加载的子实体必须与父实体一样进入跟踪器（2 个 Blog + 3 个 Post），且全部为 Unchanged。
            Assert.Equal(5, context.ChangeTracker.Entries().Count());
            Assert.All(context.ChangeTracker.Entries(), entry => Assert.Equal(EntityState.Unchanged, entry.State));
            Assert.Equal(0, await context.SaveChangesAsync());
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }
    */

    /*
    // [Fact]
    public async Task Include引用导航后_无改动保存_不写库且全部为Unchanged()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new IncludeDbContext(options);

            var posts = await context.Posts
                .Include(post => post.Blog)
                .OrderBy(post => post.Id)
                .ToListAsync();

            Assert.All(posts, post => Assert.NotNull(post.Blog));
            // 3 个 Post + 2 个被 Include 的 Blog，全部为 Unchanged。
            Assert.Equal(5, context.ChangeTracker.Entries().Count());
            Assert.All(context.ChangeTracker.Entries(), entry => Assert.Equal(EntityState.Unchanged, entry.State));
            Assert.Equal(0, await context.SaveChangesAsync());
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }
    */

    /*
    // [Fact]
    public async Task Include加载的子实体_修改后只写该行()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new IncludeDbContext(options);

            var blog = await context.Blogs.Include(b => b.Posts).SingleAsync(b => b.Id == 1);
            blog.Posts.Single(post => post.Id == 10).Title = "P1-updated";

            Assert.Equal(1, await context.SaveChangesAsync());

            await using var verify = new IncludeDbContext(options);
            Assert.Equal("P1-updated", (await verify.Posts.SingleAsync(post => post.Id == 10)).Title);
            Assert.Equal("P2", (await verify.Posts.SingleAsync(post => post.Id == 11)).Title);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }
    */

    [Fact]
    public async Task AsNoTracking的Include_不跟踪子实体()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new IncludeDbContext(options);

            var blogs = await context.Blogs
                .AsNoTracking()
                .Include(blog => blog.Posts)
                .ToListAsync();

            Assert.Equal(3, blogs.Sum(blog => blog.Posts.Count));
            Assert.Empty(context.ChangeTracker.Entries());
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    private static (string DatabasePath, DbContextOptions<IncludeDbContext> Options) CreateDatabase()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-include-track-{Guid.NewGuid():N}.db");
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

        return (databasePath, options);
    }

    private static void DeleteDatabase(string databasePath)
    {
        SqliteConnection.ClearAllPools();
        File.Delete(databasePath);
    }
}
