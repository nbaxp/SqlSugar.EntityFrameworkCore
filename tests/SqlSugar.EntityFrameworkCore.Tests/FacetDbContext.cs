using Microsoft.EntityFrameworkCore;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>列属性映射测试用 DbContext。</summary>
public class FacetDbContext(DbContextOptions<FacetDbContext> options) : DbContext(options)
{
    public DbSet<FacetUser> FacetUsers => Set<FacetUser>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        // 显式不限长：长度 -1（约定/默认不覆盖）
        modelBuilder.Entity<FacetUser>().Property(u => u.Bio).HasMaxLength(-1);
    }
}
