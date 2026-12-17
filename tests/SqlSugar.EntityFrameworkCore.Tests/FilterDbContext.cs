using Microsoft.EntityFrameworkCore;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>全局查询过滤器测试用 DbContext：软删 + 租户，租户取自上下文属性。</summary>
public class FilterDbContext(DbContextOptions<FilterDbContext> options) : DbContext(options)
{
    public int CurrentTenantId { get; set; } = 1;

    public DbSet<FilteredUser> FilteredUsers => Set<FilteredUser>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
        => modelBuilder.Entity<FilteredUser>()
            .HasQueryFilter(user => !user.IsDeleted && user.TenantId == CurrentTenantId);
}
