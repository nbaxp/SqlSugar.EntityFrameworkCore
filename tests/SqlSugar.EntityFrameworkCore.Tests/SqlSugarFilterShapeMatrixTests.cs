using System.ComponentModel.DataAnnotations.Schema;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>过滤器 + 导航组合模型：博客（租户 + 软删具名过滤器）→ 文章（软删具名过滤器）。</summary>
[Table("fnav_blogs")]
public class FilteredBlog
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public bool IsDeleted { get; set; }

    public Guid TenantId { get; set; }

    public ICollection<FilteredPost> Posts { get; set; } = [];
}

[Table("fnav_posts")]
public class FilteredPost
{
    public int Id { get; set; }

    public int BlogId { get; set; }

    public string Title { get; set; } = string.Empty;

    public bool IsDeleted { get; set; }
}

public class FilterNavDbContext(DbContextOptions<FilterNavDbContext> options) : DbContext(options)
{
    public Guid CurrentTenantId { get; set; } = Guid.Parse("11111111-1111-1111-1111-111111111111");

    public DbSet<FilteredBlog> Blogs => Set<FilteredBlog>();

    public DbSet<FilteredPost> Posts => Set<FilteredPost>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<FilteredBlog>()
            .HasQueryFilter(nameof(FilteredBlog.IsDeleted), blog => !blog.IsDeleted)
            .HasQueryFilter(nameof(FilteredBlog.TenantId), blog => blog.TenantId == CurrentTenantId);

        modelBuilder.Entity<FilteredPost>()
            .HasQueryFilter(nameof(FilteredPost.IsDeleted), post => !post.IsDeleted);

        modelBuilder.Entity<FilteredBlog>()
            .HasMany(blog => blog.Posts)
            .WithOne()
            .HasForeignKey(post => post.BlogId);
    }
}

/// <summary>
/// 矩阵：**全局过滤器 × 兜底形状（导航访问 / 左连接）**。
/// 兜底路径会“两侧各自物化再内存求值”，因此必须确认过滤器在两侧、以及 IgnoreQueryFilters 的选择性关闭都仍然生效。
/// </summary>
public class SqlSugarFilterShapeMatrixTests
{
    [Fact]
    public async Task 导航访问_默认过滤器在根与子实体都生效()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new FilterNavDbContext(options);

            // 租户 1 + 未软删的博客中，存在未软删文章标题为 p1 的
            var blogs = await context.Blogs
                .Where(blog => blog.Posts.Any(post => post.Title == "p1"))
                .ToListAsync();

            var blog = Assert.Single(blogs);
            Assert.Equal("b1", blog.Name);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 导航访问_具名忽略软删_租户过滤仍生效且作用于两侧()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new FilterNavDbContext(options);

            // 忽略软删（同名的具名过滤器对**两个实体类型**都放开）→ 租户 1 的博客（含软删）都应命中
            var blogs = await context.Blogs
                .IgnoreQueryFilters([nameof(FilteredBlog.IsDeleted)])
                .Where(blog => blog.Posts.Any(post => !post.IsDeleted))
                .OrderBy(blog => blog.Id)
                .ToListAsync();

            Assert.Equal(["b1", "b2"], blogs.Select(blog => blog.Name));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 导航访问_全部忽略过滤器()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new FilterNavDbContext(options);

            var blogs = await context.Blogs
                .IgnoreQueryFilters()
                .Where(blog => blog.Posts.Any(post => post.Title == "p3"))
                .ToListAsync();

            // 关闭全部过滤器后，软删的 b2 也能通过其未软删的 p3 命中
            var blog = Assert.Single(blogs);
            Assert.Equal("b2", blog.Name);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 左连接_两侧过滤器都生效()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new FilterNavDbContext(options);

            var rows = (from blog in context.Blogs
                        join post in context.Posts on blog.Id equals post.BlogId into group_
                        from post in group_.DefaultIfEmpty()
                        orderby blog.Id, post == null ? 0 : post.Id
                        select new { blog.Name, PostTitle = post == null ? null : post.Title })
                .ToList();

            // 外侧：租户 1 且未软删 → b1；内侧：未软删文章 → p1
            Assert.Equal([("b1", "p1")], rows.Select(row => (row.Name, row.PostTitle)).ToArray());
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 左连接_具名忽略软删_只放开同名过滤器()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new FilterNavDbContext(options);

            var rows = (from blog in context.Blogs.IgnoreQueryFilters([nameof(FilteredBlog.IsDeleted)])
                        join post in context.Posts.IgnoreQueryFilters([nameof(FilteredPost.IsDeleted)]) on blog.Id equals post.BlogId into group_
                        from post in group_.DefaultIfEmpty()
                        where post != null
                        orderby blog.Id, post.Id
                        select new { blog.Name, PostTitle = post.Title })
                .ToList();

            // 两侧都放开软删、租户过滤仍生效（b1/b2 都属租户 1）→ b1: p1+p2，b2: p3
            Assert.Equal(3, rows.Count);
            Assert.Equal(["b1", "b1", "b2"], rows.Select(row => row.Name));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    private static (string DatabasePath, DbContextOptions<FilterNavDbContext> Options) CreateDatabase()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-filternav-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<FilterNavDbContext>()
            .UseSqlSugar($"Data Source={databasePath}")
            .Options;

        using (var context = new FilterNavDbContext(options))
        {
            context.Database.EnsureCreated();
        }

        using var client = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = $"Data Source={databasePath}",
            DbType = global::SqlSugar.DbType.Sqlite,
            IsAutoCloseConnection = true
        });

        const string tenant1 = "11111111-1111-1111-1111-111111111111";
        const string tenant2 = "22222222-2222-2222-2222-222222222222";

        // 博客：b1(租户1,未删) b2(租户1,软删) b3(租户2,未删)
        client.Ado.ExecuteCommand($"INSERT INTO fnav_blogs (Id, Name, IsDeleted, TenantId) VALUES (1, 'b1', 0, '{tenant1}')");
        client.Ado.ExecuteCommand($"INSERT INTO fnav_blogs (Id, Name, IsDeleted, TenantId) VALUES (2, 'b2', 1, '{tenant1}')");
        client.Ado.ExecuteCommand($"INSERT INTO fnav_blogs (Id, Name, IsDeleted, TenantId) VALUES (3, 'b3', 0, '{tenant2}')");

        // 文章：p1(未删) p2(软删) 属 b1；p3(未删) 属 b2
        client.Ado.ExecuteCommand("INSERT INTO fnav_posts (Id, BlogId, Title, IsDeleted) VALUES (1, 1, 'p1', 0)");
        client.Ado.ExecuteCommand("INSERT INTO fnav_posts (Id, BlogId, Title, IsDeleted) VALUES (2, 1, 'p2', 1)");
        client.Ado.ExecuteCommand("INSERT INTO fnav_posts (Id, BlogId, Title, IsDeleted) VALUES (3, 2, 'p3', 0)");

        return (databasePath, options);
    }

    private static void DeleteDatabase(string databasePath)
    {
        SqliteConnection.ClearAllPools();
        File.Delete(databasePath);
    }
}
