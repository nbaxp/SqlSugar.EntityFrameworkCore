using Microsoft.EntityFrameworkCore;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>映射测试用 DbContext：特性映射 + Fluent API 映射。</summary>
public class MappedDbContext(DbContextOptions<MappedDbContext> options) : DbContext(options)
{
    public DbSet<MappedUser> MappedUsers => Set<MappedUser>();

    public DbSet<ConfiguredUser> ConfiguredUsers => Set<ConfiguredUser>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ConfiguredUser>(builder =>
        {
            builder.ToTable("configured_users");
            builder.Property(x => x.Id).HasColumnName("user_id");
            builder.Property(x => x.Name).HasColumnName("user_name");
        });
    }
}
