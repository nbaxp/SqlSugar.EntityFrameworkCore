using Microsoft.EntityFrameworkCore;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>写入/事务测试用 DbContext。</summary>
public class SaveChangesDbContext(DbContextOptions<SaveChangesDbContext> options) : DbContext(options)
{
    public DbSet<TrackedUser> TrackedUsers => Set<TrackedUser>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<TrackedUser>(builder => builder.Property(x => x.Version).IsConcurrencyToken());
    }
}
