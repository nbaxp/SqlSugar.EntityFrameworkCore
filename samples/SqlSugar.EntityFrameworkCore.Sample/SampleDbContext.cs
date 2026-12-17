using Microsoft.EntityFrameworkCore;

namespace SqlSugar.EntityFrameworkCore.Sample;

/// <summary>
/// 示例 DbContext：按宿主写法不声明 DbSet 属性，实体在 OnModelCreating 中注册，
/// 访问统一走 context.Set&lt;T&gt;()。
/// </summary>
public class SampleDbContext(DbContextOptions<SampleDbContext> options) : DbContext(options)
{
    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Order>(entity =>
        {
            entity.HasIndex(order => order.Code).IsUnique();
            entity.Property(order => order.Code).HasMaxLength(32).IsRequired();
            entity.Property(order => order.Amount).HasPrecision(18, 2);
            entity.HasOne(order => order.Customer).WithMany(customer => customer.Orders)
                .HasForeignKey(order => order.CustomerId);
        });

        modelBuilder.Entity<Customer>(entity =>
        {
            entity.HasIndex(customer => customer.Name).IsUnique();
        });
    }
}
