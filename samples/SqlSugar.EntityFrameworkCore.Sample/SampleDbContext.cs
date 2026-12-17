using Microsoft.EntityFrameworkCore;

namespace SqlSugar.EntityFrameworkCore.Sample;

/// <summary>示例 DbContext：演示唯一索引、最大长度与精度映射。</summary>
public class SampleDbContext(DbContextOptions<SampleDbContext> options) : DbContext(options)
{
    /// <summary>订单集合。</summary>
    public DbSet<Order> Orders => Set<Order>();

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Order>(entity =>
        {
            entity.HasIndex(order => order.Code).IsUnique();
            entity.Property(order => order.Code).HasMaxLength(32).IsRequired();
            entity.Property(order => order.Amount).HasPrecision(18, 2);
        });
    }
}
