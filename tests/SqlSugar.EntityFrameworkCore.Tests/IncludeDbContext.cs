using Microsoft.EntityFrameworkCore;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>Include 测试用 DbContext（Post 带软删全局过滤器）。</summary>
public class IncludeDbContext(DbContextOptions<IncludeDbContext> options) : DbContext(options)
{
    public DbSet<IncludeBlog> Blogs => Set<IncludeBlog>();

    public DbSet<IncludePost> Posts => Set<IncludePost>();

    public DbSet<IncludeComment> Comments => Set<IncludeComment>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<IncludePost>().HasQueryFilter(post => !post.IsDeleted);

        // 显式绑定外键，避免 EF 约定为 IncludePost.Comments 生成影子外键（IncludePostId）
        modelBuilder.Entity<IncludePost>()
            .HasMany(post => post.Comments)
            .WithOne()
            .HasForeignKey(comment => comment.PostId);
    }
}
