using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 影子外键：导航存在但**没有对应的 CLR 外键属性**，EF 按约定生成影子外键（如 <c>ShadowKeyBlogId</c>）。
/// **实测结论（更正）**：<c>SelectMany</c> 遇到影子外键**不是“回退且结果正确”，而是明确抛 <see cref="NotSupportedException"/>**——
/// JOIN 下推闸门不放行的同时，客户端兜底的隐式 Include 仍需按影子键加载子实体（<c>SqlSugarIncludeLoader</c>），故整体报错。
/// </summary>
public class ShadowKeyBlog
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public List<ShadowKeyPost> Posts { get; set; } = [];
}

public class ShadowKeyPost
{
    public int Id { get; set; }

    public string Title { get; set; } = string.Empty;
}

public class ShadowKeyDbContext(DbContextOptions<ShadowKeyDbContext> options) : DbContext(options)
{
    public DbSet<ShadowKeyBlog> Blogs => Set<ShadowKeyBlog>();

    public DbSet<ShadowKeyPost> Posts => Set<ShadowKeyPost>();
}

public class SqlSugarShadowKeyTests
{
    [Fact]
    public async Task 影子外键_SelectMany_明确报NotSupportedException()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-shadow-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<ShadowKeyDbContext>()
            .UseSqlSugar($"Data Source={databasePath}")
            .Options;
        try
        {
            using (var context = new ShadowKeyDbContext(options))
            {
                context.Database.EnsureCreated();
            }

            using (var seed = new ShadowKeyDbContext(options))
            {
                seed.Blogs.Add(new ShadowKeyBlog { Id = 1, Name = "b1" });
                seed.SaveChanges();
            }

            await using var ctx = new ShadowKeyDbContext(options);
            var exception = await Assert.ThrowsAsync<NotSupportedException>(
                () => ctx.Blogs.SelectMany(blog => blog.Posts).ToListAsync());
            Assert.Contains("影子键", exception.Message);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(databasePath);
        }
    }
}
