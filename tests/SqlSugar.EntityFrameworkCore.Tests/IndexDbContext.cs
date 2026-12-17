using Microsoft.EntityFrameworkCore;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>索引与必填映射测试用 DbContext。</summary>
public class IndexDbContext(DbContextOptions<IndexDbContext> options) : DbContext(options)
{
    public DbSet<IndexedUser> Users => Set<IndexedUser>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
        => modelBuilder.Entity<IndexedUser>()
            .HasIndex(user => new { user.TenantId, user.Code })
            .IsUnique();
}
